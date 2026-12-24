// Der Detailbereich rechts: der gewählte Eintrag, mehrere zusammen oder der offene Ordner. Dazu Eigenschaften mit Zugriffsrechten.
import { api, formatSize, formatDate, fileType, errorText } from './api.js';
import { t, el, icon, iconButton, flash, factList, openDialog } from '../ui.js';
import { state, activeTab, isFolderTab, permissions, selectedEntries, visibleEntries, rootOf, tabTitle, fullPath } from './state.js';
import { fileIcon, hasThumbnail, thumbnail, rootIcon, rootType } from './files.js';

const panel = document.getElementById('mf-details');
const wide = window.matchMedia('(min-width: 1101px)');

let section = 'details';

// Auf schmalen Fenstern liegt der Bereich über der Liste und öffnet sich nur auf Wunsch.
let openOverlay = false;

export const detailsVisible = () => isFolderTab(activeTab()) && (wide.matches ? state.settings.showDetails : openOverlay);

export const setOverlay = value => { openOverlay = value; };

export const isWide = () => wide.matches;

export const onWidthChange = callback => wide.addEventListener('change', callback);

const typeName = entry => entry.isDirectory ? t('Folder') : fileType(entry.name) || t('File');

/** Ordner und Dateien zählen, mit der Größe der Dateien. */
function summary(entries) {
    const files = entries.filter(entry => !entry.isDirectory);

    return {
        counts: t('FolderCounts', entries.length - files.length, files.length),
        size: formatSize(files.reduce((sum, entry) => sum + entry.size, 0))
    };
}

export function renderDetails(onClose, actions) {
    const visible = detailsVisible();
    panel.hidden = !visible;

    if (!visible) {
        return;
    }

    const tab = activeTab();
    const selected = selectedEntries(tab);
    const entry = selected.length === 1 ? selected[0] : null;

    panel.replaceChildren(
        el('header', { class: 'mf-details__head' },
            el('h2', { text: t('Details') }),
            iconButton('x', t('Close'), onClose, { class: 'mat-btn--sm', 'data-tip-align': 'end' })),
        el('div', { class: 'mf-details__body' },
            entry ? entryDetails(tab, entry, actions) : selected.length > 1 ? manyDetails(selected) : folderDetails(tab)));
}

function figure(content, name, meta) {
    return [
        el('div', { class: 'mf-details__figure' }, content),
        el('div', { class: 'mf-details__name', text: name }),
        el('div', { class: 'mf-details__meta', text: meta })
    ];
}

function folderDetails(tab) {
    const root = rootOf(tab.rootId);
    const { counts, size } = summary(visibleEntries(tab));
    const isRoot = !tab.path;

    return [
        ...figure(
            isRoot && root ? el('span', { class: 'mf-icon', dataset: { type: root.type } }, icon(rootIcon(root))) : fileIcon({ isDirectory: true, name: '' }),
            tabTitle(tab),
            isRoot && root ? rootType(root) : t('Folder')),
        factList([
            [t('Contents'), counts],
            [t('Size'), size],
            [t('Path'), fullPath(tab.rootId, tab.path)]
        ]),
        el('p', { class: 'mat-hint', text: t('NoSelection') })
    ];
}

function manyDetails(entries) {
    const { counts, size } = summary(entries);
    return [
        ...figure(el('span', { class: 'mf-icon', dataset: { kind: 'other' } }, icon('copy')), t('Selected', entries.length), counts),
        factList([[t('Size'), size]])
    ];
}

function entryDetails(tab, entry, actions) {
    const canDownload = permissions(tab).canDownload;
    const picture = hasThumbnail(entry) && canDownload ? thumbnail(entry, api.previewUrl(tab.rootId, entry.path)) : fileIcon(entry);

    const switcher = el('div', { class: 'mat-seg mf-details__seg', role: 'group', 'aria-label': t('Details') },
        [['details', t('Details')], ['activity', t('Activity')]].map(([key, label]) => el('button', {
            type: 'button', class: 'mat-seg__btn', 'aria-pressed': String(section === key), text: label,
            onclick: () => {
                section = key;
                actions.refresh();
            }
        })));

    return [
        ...figure(picture, entry.name, entry.isDirectory ? t('Folder') : `${typeName(entry)} · ${formatSize(entry.size)}`),
        switcher,
        section === 'activity' ? activity(tab, entry) : factList([
            [t('Modified'), formatDate(entry.modified)],
            [t('Path'), fullPath(tab.rootId, entry.path)]
        ]),
        section === 'details'
            ? el('button', { type: 'button', class: 'mat-btn mat-btn--secondary mat-btn--sm', onclick: () => showProperties(tab, entry) },
                icon('info'), el('span', { text: t('Properties') }))
            : null
    ];
}

function activity(tab, entry) {
    const box = el('div', { class: 'mf-details__activity' }, el('p', { class: 'mat-hint', text: t('Loading') }));

    api.activity(tab.rootId, entry.path)
        .then(items => box.replaceChildren(items.length === 0
            ? el('p', { class: 'mat-hint', text: t('NoActivity') })
            : el('ul', { class: 'mf-activity' }, items.map(item => el('li', {},
                el('span', { text: t('Action' + item.action) }),
                el('small', { text: [formatDate(item.date), item.user].filter(Boolean).join(' · ') }))))))
        .catch(() => box.replaceChildren(el('p', { class: 'mat-hint', text: t('Error') })));

    return box;
}

// ---------------------------------------------------------------- Eigenschaften

/** Eigenschaften eines Eintrags oder des offenen Ordners, wo es sie gibt samt Zugriffsrechten. */
export async function showProperties(tab, entry) {
    // Bis zum Speichern kann im Tab ein anderer Ordner stehen.
    const { rootId } = tab;
    const path = entry ? entry.path : tab.path;
    const title = entry ? entry.name : tabTitle(tab);
    const facts = [
        [t('Type'), entry ? typeName(entry) : t('Folder')],
        [t('Path'), fullPath(rootId, path)]
    ];

    if (entry && !entry.isDirectory) {
        facts.push([t('Size'), formatSize(entry.size)]);
    }

    if (entry) {
        facts.push([t('Modified'), formatDate(entry.modified)]);
    }

    // Rechte kennen nur manche Speicherarten - lokal, SFTP und FTP mit SITE CHMOD.
    const access = await api.permissions(rootId, path).catch(() => null);
    const grid = access?.supported ? permissionGrid(access) : null;
    const canSave = !!grid && access.canChange;

    if (grid && access.owner) {
        facts.push([t('PermOwner'), [access.owner, access.group].filter(Boolean).join(' · ')]);
    }

    await openDialog({
        title,
        icon: 'info',
        body: el('div', { class: 'mat-form' }, factList(facts), grid?.element),
        buttons: canSave
            ? [{ label: t('Save'), value: 'ok', kind: 'primary', icon: 'check' }, { label: t('Cancel'), value: null }]
            : [{ label: t('Close'), value: null, kind: 'primary' }],
        validate: async () => {
            try {
                await api.savePermissions(rootId, path, grid.mode());
                flash(t('Saved'));
                return true;
            } catch (error) {
                flash(errorText(error.code), true);
                return false;
            }
        }
    });
}

/** Neun Kästchen wie bei chmod, dazu die Oktalzahl zum Mitlesen. */
function permissionGrid(access) {
    const rows = [t('PermOwner'), t('PermGroup'), t('PermOthers')];
    const columns = [t('PermRead'), t('PermWrite'), t('PermExecute')];
    const value = el('output', { class: 'mat-mono' });

    // Bit 8 ist Lesen für den Besitzer, Bit 0 Ausführen für Andere.
    const boxes = rows.flatMap((row, rowIndex) => columns.map((column, columnIndex) => el('input', {
        type: 'checkbox',
        checked: (access.mode & (1 << (8 - rowIndex * 3 - columnIndex))) !== 0,
        disabled: !access.canChange,
        'aria-label': `${row} · ${column}`,
        onchange: () => show()
    })));

    const mode = () => boxes.reduce((total, box, index) => box.checked ? total | (1 << (8 - index)) : total, 0);
    const show = () => { value.textContent = mode().toString(8).padStart(3, '0'); };
    show();

    return {
        mode,
        element: el('section', { class: 'mf-perm' },
            el('h3', { text: t('PermTitle') }),
            el('table', {},
                el('thead', {}, el('tr', {}, el('td'), columns.map(column => el('th', { scope: 'col', text: column })))),
                el('tbody', {}, rows.map((row, index) => el('tr', {},
                    el('th', { scope: 'row', text: row }),
                    boxes.slice(index * 3, index * 3 + 3).map(box => el('td', {}, box)))))),
            el('p', { class: 'mat-hint' }, `${t('PermMode')} `, value))
    };
}
