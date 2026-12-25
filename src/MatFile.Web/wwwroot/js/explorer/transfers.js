// Übertragungen: Uploads in Teilstücken und laufende Jobs mit Fortschritt, unten rechts in einer Karte.
import { api, errorText } from './api.js';
import { t, el, icon, iconButton, flash, openDialog } from '../ui.js';
import { rootOf } from './state.js';

const CHUNK = 8 * 1024 * 1024;

const list = el('ul', { class: 'mf-transfers__list' });
const panel = el('section', { class: 'mf-transfers', 'aria-label': t('Transfers'), hidden: true },
    el('header', { class: 'mf-transfers__head' },
        icon('upload'),
        el('h2', { text: t('Transfers') }),
        iconButton('x', t('Close'), () => {
            [...items].filter(([, item]) => !isActive(item)).forEach(([id]) => items.delete(id));
            render();
        }, { class: 'mat-btn--sm' })),
    list);

document.body.append(panel);

/** id -> { label, detail, percent, state, cancel } */
const items = new Map();
let onFinished = () => { };

const isActive = item => item.state === 'running' || item.state === 'pending';

function render() {
    list.replaceChildren(...[...items.values()].map(item => el('li', { class: 'mf-transfer' },
        el('div', { class: 'mf-transfer__text' },
            el('span', { class: 'mf-transfer__name', text: item.label }),
            el('span', {
                class: 'mf-transfer__info' + (item.state === 'failed' ? ' is-failed' : ''),
                text: item.detail || (isActive(item) ? `${item.percent} %` : t('State' + item.state[0].toUpperCase() + item.state.slice(1)))
            })),
        item.cancel && isActive(item)
            ? iconButton('x', t('Cancel'), item.cancel, { class: 'mat-btn--sm' })
            : null,
        el('div', {
            class: 'mat-meter mat-meter--sm', role: 'progressbar', 'aria-label': item.label,
            'aria-valuemin': 0, 'aria-valuemax': 100, 'aria-valuenow': item.percent
        }, el('div', {
            class: 'mat-meter__fill',
            'data-tone': item.state === 'failed' ? 'error' : item.state === 'completed' ? 'ok' : null,
            style: `--mat-meter: ${item.percent}%`
        })))));

    panel.hidden = items.size === 0;
}

function set(id, values) {
    items.set(id, { label: '', detail: '', percent: 0, state: 'pending', cancel: null, ...items.get(id), ...values });
    render();
}

/** Nimmt einen fertigen Eintrag nach einer Weile weg. */
function removeLater(id, delay) {
    setTimeout(() => {
        items.delete(id);
        render();
    }, delay);
}

// Solange noch hochgeladen wird, fragt der Browser vor dem Verlassen der Seite nach.
window.addEventListener('beforeunload', event => {
    if (uploading > 0) {
        event.preventDefault();
    }
});

// ---------------------------------------------------------------- Uploads

let uploading = 0;
let uploadNumber = 0;

/** Fragt, was mit einer vorhandenen Datei geschehen soll; ohne das Recht, sie zu ändern, bleibt nur das Überspringen. Liefert { overwrite, all }. */
async function askOverwrite(name, more, canReplace) {
    const all = el('input', { type: 'checkbox' });

    const answer = await openDialog({
        title: t(canReplace ? 'Overwrite' : 'Upload'),
        icon: 'copy',
        body: el('div', { class: 'mat-form' },
            el('p', { text: t(canReplace ? 'OverwriteQuestion' : 'OverwriteDenied', name) }),
            more ? el('label', { class: 'mat-check' }, all, el('span', { text: t('OverwriteAll') })) : null),
        buttons: [
            ...(canReplace ? [{ label: t('Overwrite'), value: 'overwrite', kind: 'primary' }] : []),
            { label: t('Skip'), value: null }
        ]
    });

    return { overwrite: answer === 'overwrite', all: all.checked };
}

/**
 * Lädt Dateien nacheinander hoch; `files` ist eine Liste aus { file, folder } mit dem Unterordner unter `path`.
 * `folders` sind Ordner, die es dafür geben muss, die äußeren zuerst.
 */
export async function uploadFiles(files, folders, rootId, path) {
    if (files.length === 0 && folders.length === 0) {
        return;
    }

    const id = `upload-${++uploadNumber}`;
    const total = files.reduce((sum, { file }) => sum + file.size, 0);
    const many = files.length !== 1;
    // So nennt der Server einen neuen Ordner; mit den Namen eines Macs (zerlegte Umlaute) lägen die Dateien sonst daneben.
    const clean = folder => folder.split('/').map(name => name.trim()).join('/').normalize('NFC');
    const target = folder => [path, clean(folder)].filter(Boolean).join('/');

    let sent = 0;
    let cancelled = false;
    let changed = false;
    let failed = 0;
    let rule = null;

    set(id, {
        label: many ? t('UploadMany', files.length) : files[0].file.name,
        state: 'running',
        cancel: () => { cancelled = true; }
    });

    uploading++;

    try {
        for (const folder of folders) {
            const slash = folder.lastIndexOf('/');

            try {
                await api.createFolder(rootId, target(folder.slice(0, Math.max(0, slash))), folder.slice(slash + 1));
                changed = true;
            } catch (error) {
                // Den Ordner gibt es schon - dann kommen die Dateien dort hinein.
                if (error.status !== 409) {
                    throw error;
                }
            }
        }

        for (const [index, { file, folder }] of files.entries()) {
            if (cancelled) {
                break;
            }

            const progress = received => set(id, {
                percent: Math.round((sent + received) * 100 / Math.max(1, total)),
                detail: many ? t('UploadProgress', index + 1, files.length) : ''
            });

            progress(0);

            try {
                const done = await uploadFile(file, rootId, target(folder), {
                    progress,
                    isCancelled: () => cancelled,
                    conflict: async () => {
                        if (rule === null) {
                            const answer = await askOverwrite(file.name, index < files.length - 1, rootOf(rootId)?.permissions.canWrite);
                            rule = answer.all ? answer.overwrite : null;
                            return answer.overwrite;
                        }

                        return rule;
                    }
                });

                changed ||= done;
            } catch (error) {
                failed++;
                flash(errorText(error.code === 'error' ? null : error.code, t('UploadFailed', file.name)), true);
            }

            sent += file.size;
        }

        set(id, {
            percent: 100,
            detail: '',
            state: cancelled ? 'cancelled' : failed > 0 ? 'failed' : 'completed'
        });
    } catch (error) {
        set(id, { state: 'failed', detail: '' });
        flash(errorText(error.code), true);
    } finally {
        uploading--;
        removeLater(id, failed > 0 ? 6000 : 2500);
    }

    if (changed) {
        onFinished();
    }
}

/** Eine Datei in Teilstücken. Liefert false, wenn sie übersprungen oder abgebrochen wurde. */
async function uploadFile(file, rootId, path, { progress, isCancelled, conflict }) {
    let session;

    try {
        session = await api.uploadBegin(rootId, path, file.name, file.size, false);
    } catch (error) {
        if (error.status !== 409) {
            throw error;
        }

        if (!await conflict()) {
            return false;
        }

        session = await api.uploadBegin(rootId, path, file.name, file.size, true);
    }

    try {
        let offset = session.received || 0;

        while (offset < file.size) {
            if (isCancelled()) {
                await api.uploadAbort(session.uploadId).catch(() => { });
                return false;
            }

            const result = await api.uploadChunk(session.uploadId, offset, file.slice(offset, offset + CHUNK));
            offset = result.received;
            progress(offset);
        }

        await api.uploadFinish(session.uploadId);
        return true;
    } catch (error) {
        await api.uploadAbort(session.uploadId).catch(() => { });
        throw error;
    }
}

/** Dateien aus einer Dateiauswahl; bei einem Ordner steckt der Weg in webkitRelativePath. */
export function fromInput(fileList) {
    const files = [...fileList].map(file => ({
        file,
        folder: (file.webkitRelativePath || '').split('/').slice(0, -1).join('/')
    }));

    return { files, folders: foldersOf(files.map(item => item.folder)) };
}

/** Alle Ordner samt ihren Eltern, die äußeren zuerst. */
function foldersOf(paths) {
    const folders = new Set();

    paths.filter(Boolean).forEach(path => path.split('/')
        .forEach((segment, index, segments) => folders.add(segments.slice(0, index + 1).join('/'))));

    return [...folders].sort((a, b) => a.split('/').length - b.split('/').length);
}

/**
 * Dateien und Ordner aus einem Ablegen (Drag & Drop). Muss sofort im Ereignis aufgerufen werden.
 * `failed` zählt, was der Browser nicht lesen konnte.
 */
export async function fromDrop(dataTransfer) {
    const entries = [...dataTransfer.items].map(item => item.webkitGetAsEntry?.()).filter(Boolean);

    if (entries.length === 0) {
        return { files: [...dataTransfer.files].map(file => ({ file, folder: '' })), folders: [], failed: 0 };
    }

    const files = [];
    const folders = [];
    let failed = 0;

    // Fehlt ein Recht oder ist ein Pfad zu lang, kommt der Rest trotzdem an.
    const walk = (entry, folder) => read(entry, folder).catch(() => { failed++; });

    const read = async (entry, folder) => {
        if (entry.isFile) {
            files.push({ file: await new Promise((resolve, reject) => entry.file(resolve, reject)), folder });
            return;
        }

        const own = [folder, entry.name].filter(Boolean).join('/');
        folders.push(own);
        const reader = entry.createReader();

        // Der Browser liefert höchstens 100 Einträge auf einmal.
        for (; ;) {
            const batch = await new Promise((resolve, reject) => reader.readEntries(resolve, reject));

            if (batch.length === 0) {
                return;
            }

            for (const child of batch) {
                await walk(child, own);
            }
        }
    };

    for (const entry of entries) {
        await walk(entry, '');
    }

    return { files, folders, failed };
}

// ---------------------------------------------------------------- Jobs

let pollTimer = null;

/** Nimmt einen frisch angelegten Job in die Anzeige auf und startet die Abfrage; `done` läuft, wenn er zu Ende ist. */
export function trackJob(job, done) {
    set(`job-${job.token}`, {
        label: t('Job' + job.jobType),
        percent: job.progress || 0,
        cancel: () => api.cancelJob(job.token).catch(() => { }),
        done
    });

    pollTimer ??= setInterval(poll, 1000);
}

async function poll() {
    let jobs;

    try {
        jobs = await api.jobs();
    } catch {
        return;
    }

    let finished = false;

    jobs.forEach(job => {
        const id = `job-${job.token}`;
        const item = items.get(id);

        if (!item || !isActive(item)) {
            return;
        }

        const status = job.status.toLowerCase();

        if (status === 'pending' || status === 'running') {
            set(id, { percent: job.progress, state: status });
            return;
        }

        set(id, { percent: 100, state: status });
        removeLater(id, status === 'completed' ? 1500 : 6000);
        finished = true;
        item.done?.();

        if (status === 'failed') {
            flash(t('JobFailed', errorText(job.error, job.error || '')), true);
        }
    });

    // Nicht die Antwort entscheidet: ein Job, der eben erst dazukam, fehlt darin.
    if (![...items].some(([id, item]) => id.startsWith('job-') && isActive(item))) {
        clearInterval(pollTimer);
        pollTimer = null;
    }

    if (finished) {
        onFinished();
    }
}

/** Wird aufgerufen, sobald sich am Speicherort etwas geändert hat. */
export function onTransfersFinished(callback) {
    onFinished = callback;
}
