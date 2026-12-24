// Vorschau über die ganze Seite: Bild, Video, Audio, PDF und Text.
// Textdateien lassen sich hier auch bearbeiten - mit Syntaxhervorhebung.
import { api, formatSize, errorText } from './api.js';
import { t, el, icon, iconButton, flash, askConfirm } from '../ui.js';
import { fileIcon } from './files.js';
import { createEditor } from './editor.js';
import { downloadFile } from './download.js';

let context = null;
let origin = null;

/** Zustand der geöffneten Textdatei. `loaded` ist der Text im Eingabefeld, `raw` derselbe mit den Zeilenenden der Datei. */
const text = { editor: null, loaded: '', raw: '', lineEnd: '\n', modified: null, editable: false, editing: false, dirty: false };

// Auf kleinen Schirmen steht nur das Icon da; der Name kommt dann aus dem Attribut.
const labelButton = (name, label, kind, onclick) => el('button', {
    type: 'button', class: `mat-btn mat-btn--${kind} mat-btn--sm`, 'aria-label': label, title: label, onclick
}, icon(name), el('span', { text: label }));

const symbol = el('span', { class: 'mf-preview__icon' });
const title = el('h2', { class: 'mf-preview__title', id: 'mf-preview-title' });
const counter = el('span', { class: 'mf-preview__counter' });
const saveButton = labelButton('save', t('Save'), 'primary', () => save());
const revertButton = labelButton('undo', t('Revert'), 'ghost', () => revert());
const editButton = labelButton('edit', t('Edit'), 'ghost', () => startEditing());

const downloadButton = iconButton('download', t('Download'), () => downloadFile(context.rootId, current().path), { 'data-tip-align': 'end' });

const closeButton = iconButton('x', t('Close'), () => close(), { 'data-tip-align': 'end' });
const stage = el('div', { class: 'mf-preview__stage' });
const previous = iconButton('chevron-left', t('PreviousFile'), () => step(-1), { class: 'mf-preview__nav mf-preview__nav--prev' });
const next = iconButton('chevron-right', t('NextFile'), () => step(1), { class: 'mf-preview__nav mf-preview__nav--next', 'data-tip-align': 'end' });

const overlay = el('div', { class: 'mf-preview', role: 'dialog', 'aria-modal': 'true', 'aria-labelledby': 'mf-preview-title', hidden: true },
    el('header', { class: 'mf-preview__bar' }, symbol, title, counter, saveButton, revertButton, editButton, downloadButton, closeButton),
    stage, previous, next);

document.body.append(overlay);

stage.addEventListener('click', event => {
    if (event.target === stage && !text.editing) {
        close();
    }
});

const current = () => context.entries[context.index];

/** Ungespeicherte Änderungen nicht stillschweigend wegwerfen. */
/** Das gerade laufende Speichern. */
let saving = null;

async function mayLeave() {
    // Läuft das Speichern noch, entscheidet erst sein Ergebnis, ob etwas offen ist.
    await saving;
    return !text.dirty || askConfirm(t('UnsavedTitle'), t('UnsavedQuestion'), t('Discard'), true);
}

window.addEventListener('beforeunload', event => {
    if (text.dirty) {
        event.preventDefault();
    }
});

async function close() {
    if (!await mayLeave()) {
        return;
    }

    stage.replaceChildren();
    overlay.hidden = true;
    document.querySelector('.mat-app').inert = false;
    context = null;
    resetText();
    origin?.focus?.({ preventScroll: true });
}

function resetText() {
    Object.assign(text, { loaded: '', raw: '', lineEnd: '\n', modified: null, editable: false, editing: false, dirty: false });
}

async function step(direction) {
    if (!context || context.entries.length < 2 || !await mayLeave()) {
        return;
    }

    resetText();
    context.index = (context.index + direction + context.entries.length) % context.entries.length;
    render();
}

const message = (iconName, content) => el('div', { class: 'mf-preview__message' }, icon(iconName), el('p', { text: content }));

function updateBar() {
    const entry = current();
    const single = context.entries.length < 2;

    symbol.replaceChildren(fileIcon(entry));
    title.textContent = entry.name + (text.dirty ? ' •' : '');
    counter.textContent = [formatSize(entry.size), single ? '' : `${context.index + 1} / ${context.entries.length}`].filter(Boolean).join(' · ');

    downloadButton.hidden = !context.canDownload;
    previous.hidden = next.hidden = single || text.editing;
    editButton.hidden = !text.editable || text.editing;
    saveButton.hidden = revertButton.hidden = !text.editing;
}

async function render() {
    const entry = current();
    const url = api.previewUrl(context.rootId, entry.path);

    updateBar();
    stage.dataset.kind = entry.preview;

    if (entry.preview === 'image') {
        const image = el('img', { class: 'mf-preview__image', src: url, alt: entry.name });
        image.addEventListener('error', () => image.replaceWith(message('file-image', t('NotPreviewable'))));
        stage.replaceChildren(image);
    } else if (entry.preview === 'video' || entry.preview === 'audio') {
        stage.replaceChildren(el(entry.preview, { class: 'mf-preview__media', src: url, controls: true, autoplay: true }));
    } else if (entry.preview === 'pdf') {
        stage.replaceChildren(el('iframe', { class: 'mf-preview__frame', src: url, title: entry.name }));
    } else if (entry.preview === 'text') {
        await renderText(entry);
    } else {
        stage.replaceChildren(message('file', t('NotPreviewable')));
    }
}

/** Das häufigste Zeilenende eines Textes. */
function lineEndOf(content) {
    const counts = { '\n': 0, '\r\n': 0, '\r': 0 };

    for (const [end] of content.matchAll(/\r\n|\r|\n/g)) {
        counts[end]++;
    }

    return Object.keys(counts).reduce((best, end) => counts[end] > counts[best] ? end : best);
}

async function renderText(entry) {
    stage.replaceChildren(message('clock', t('Loading')));

    let result;

    try {
        result = await api.text(context.rootId, entry.path);
    } catch (error) {
        if (context && current() === entry) {
            stage.replaceChildren(message('alert', errorText(error.code)));
        }

        return;
    }

    // Inzwischen weitergeblättert oder geschlossen.
    if (!context || current() !== entry) {
        return;
    }

    text.raw = result.content;
    text.lineEnd = lineEndOf(result.content);
    text.modified = result.modified;
    text.editable = !!result.editable && context.canWrite;

    text.editor ??= createEditor({
        onChange: () => {
            const dirty = text.editor.getValue() !== text.loaded;

            if (dirty !== text.dirty) {
                text.dirty = dirty;
                updateBar();
            }
        },
        onSave: () => save()
    });

    text.editor.setValue(result.content, entry.name);
    // Das Eingabefeld macht aus jedem Zeilenende \n; verglichen wird mit dem, was darin steht.
    text.loaded = text.editor.getValue();
    text.editor.setReadOnly(true);
    text.editor.input.setAttribute('aria-label', entry.name);

    const note = content => el('p', { class: 'mf-preview__note', text: content });

    // Auf breiten Schirmen bleibt der Text in lesbarer Breite stehen.
    stage.replaceChildren(el('div', { class: 'mf-preview__sheet' },
        text.editor.element,
        result.truncated ? note(`${t('Truncated')} · ${formatSize(result.size)}`) : null,
        result.encoding === 'other' ? note(t('EncodingReadOnly')) : null));

    updateBar();

    if (context.startInEdit) {
        context.startInEdit = false;
        startEditing();
    }
}

// ---------------------------------------------------------------- Bearbeiten

function startEditing() {
    if (!text.editable) {
        return;
    }

    text.editing = true;
    text.editor.setReadOnly(false);
    text.editor.focus();
    updateBar();
}

function save() {
    if (text.editing && context && !saving) {
        saving = store().finally(() => { saving = null; });
    }
}

async function store() {
    const entry = current();
    const content = text.editor.getValue();
    // Unverändert geht die Datei genau so zurück, wie sie kam; sonst bekommt jede Zeile wieder das Ende, das die Datei hatte.
    const raw = content === text.loaded ? text.raw : content.replaceAll('\n', text.lineEnd);
    saveButton.disabled = true;

    try {
        const result = await api.saveText(context.rootId, entry.path, raw, text.modified);

        text.loaded = content;
        text.raw = raw;
        text.modified = result.modified;
        text.dirty = text.editor.getValue() !== content;
        entry.size = result.size;
        entry.modified = result.modified;

        flash(t('Saved'));
        updateBar();
        context.onSaved?.();
    } catch (error) {
        flash(errorText(error.code), true);
    } finally {
        saveButton.disabled = false;
    }
}

/** Zurück auf den zuletzt geladenen Stand - ohne die Datei erneut zu holen. */
async function revert() {
    if (!await mayLeave()) {
        return;
    }

    text.editor.setValue(text.loaded, current().name);
    text.editor.setReadOnly(true);
    text.editing = false;
    text.dirty = false;
    updateBar();
}

/**
 * Öffnet die Vorschau für einen Eintrag; durch die übrigen Dateien lässt sich blättern.
 * @param options {{canDownload, canWrite, edit, onSaved}}
 */
export function openPreview(rootId, entries, startPath, { canDownload, canWrite, edit, onSaved } = {}) {
    const list = entries.filter(entry => !entry.isDirectory && entry.preview && entry.preview !== 'none');

    if (list.length === 0) {
        return;
    }

    resetText();

    context = {
        rootId,
        entries: list,
        index: Math.max(0, list.findIndex(entry => entry.path === startPath)),
        canDownload: !!canDownload,
        canWrite: !!canWrite,
        startInEdit: !!edit,
        onSaved
    };

    origin = document.activeElement;
    overlay.hidden = false;
    document.querySelector('.mat-app').inert = true;
    closeButton.focus({ preventScroll: true });
    render();
}

export const isPreviewOpen = () => !overlay.hidden;

document.addEventListener('keydown', event => {
    if (overlay.hidden || document.querySelector('dialog[open]')) {
        return;
    }

    if (event.key === 'Escape') {
        event.preventDefault();
        close();
        return;
    }

    // Im Editor und in der Wiedergabe gehören die Pfeiltasten dem Inhalt.
    if (event.target instanceof Element && event.target.closest('.mfe, video, audio')) {
        return;
    }

    if (event.key === 'ArrowRight' || event.key === 'ArrowLeft') {
        event.preventDefault();
        step(event.key === 'ArrowRight' ? 1 : -1);
    }
});
