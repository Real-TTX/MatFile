// Die Einträge eines Ordners als Liste oder als Kacheln. Hier entsteht nur die Anzeige; Klicks und Tasten behandelt der Explorer.
import { api, formatSize, formatDate, fileType } from './api.js';
import { t, el, icon } from '../ui.js';
import { state, permissions } from './state.js';
import { fileIcon, hasThumbnail, thumbnail } from './files.js';

const checkbox = entry => el('label', { class: 'mf-check' }, el('input', { type: 'checkbox', tabindex: '-1', 'aria-label': entry.name }));

const menuButton = entry => el('button', {
    type: 'button', class: 'mat-btn mat-btn--ghost mat-btn--icon mat-btn--sm mf-row__menu', tabindex: '-1',
    'aria-label': `${t('Actions')}: ${entry.name}`, 'data-entry-menu': true
}, icon('more-vertical'));

const typeName = entry => entry.isDirectory ? t('Folder') : fileType(entry.name) || t('File');

/** Ausgeschnittene Einträge stehen blasser da, bis sie eingefügt sind. */
const cutClass = (tab, entry) =>
    state.clipboard?.move && state.clipboard.rootId === tab.rootId && state.clipboard.paths.includes(entry.path) ? ' is-cut' : '';

/**
 * Der Rahmen der Liste, noch ohne Zeilen.
 * @param sort(key) wird bei einem Klick auf eine Spalte aufgerufen
 */
export function listFrame(total, sort) {
    const { sortKey, sortDir } = state.settings;

    const column = (key, label) => {
        const active = sortKey === key;

        return el('th', {
            scope: 'col', class: `mf-col-${key}`,
            'aria-sort': active ? (sortDir === 'desc' ? 'descending' : 'ascending') : null
        }, el('button', { type: 'button', class: 'mf-sort', onclick: () => sort(key) },
            el('span', { text: label }), active ? icon(sortDir === 'desc' ? 'chevron-down' : 'chevron-up') : null));
    };

    return el('table', { class: 'mf-list', role: 'grid', 'aria-multiselectable': 'true', 'aria-rowcount': total + 1 },
        el('thead', {}, el('tr', {},
            el('th', { scope: 'col', class: 'mf-col-check' },
                el('label', { class: 'mf-check' }, el('input', { type: 'checkbox', 'aria-label': t('SelectAll'), 'data-select-all': true }))),
            column('name', t('Name')), column('size', t('Size')), column('modified', t('Modified')),
            el('th', { scope: 'col', class: 'mf-col-type', text: t('Type') }),
            el('th', { scope: 'col', class: 'mf-col-menu' }, el('span', { class: 'mat-sr-only', text: t('Actions') })))),
        el('tbody'));
}

/** Was der Explorer als Zeile erkennt. Ohne das ist ein Eintrag nur zu sehen: Auswahl, Menü und Öffnen träfen eine andere Datei. */
const rowOf = (tab, entry, role) => entry.isUnusable ? { class: '', role, 'aria-disabled': 'true' }
    : { class: 'mf-row' + cutClass(tab, entry), role, 'aria-selected': 'false', dataset: { path: entry.path } };

export function listRow(tab, entry) {
    const size = entry.isDirectory ? '' : formatSize(entry.size);
    const date = formatDate(entry.modified);

    return el('tr', rowOf(tab, entry),
        el('td', { class: 'mf-col-check' }, entry.isUnusable ? null : checkbox(entry)),
        el('td', { class: 'mf-col-name' }, el('div', { class: 'mf-name' },
            fileIcon(entry),
            el('span', { class: 'mf-name__text' },
                el('span', { class: 'mf-name__label', title: entry.name, text: entry.name }),
                entry.isUnusable ? el('span', { class: 'mf-name__hint', title: t('UnusableName'), text: t('UnusableName') })
                    // Nur auf schmalen Geräten zu sehen: dort gibt es keine weiteren Spalten.
                    : el('span', { class: 'mf-name__meta', text: [size, date].filter(Boolean).join(' · ') })))),
        el('td', { class: 'mf-col-size', text: size }),
        el('td', { class: 'mf-col-modified', text: date }),
        el('td', { class: 'mf-col-type', text: typeName(entry) }),
        el('td', { class: 'mf-col-menu' }, entry.isUnusable ? null : menuButton(entry)));
}

export const gridFrame = () => el('div', { class: 'mat-gallery mf-tiles', role: 'listbox', 'aria-multiselectable': 'true' });

export function gridTile(tab, entry) {
    const picture = !entry.isUnusable && permissions(tab).canDownload && hasThumbnail(entry);
    const row = rowOf(tab, entry, 'option');
    const meta = entry.isUnusable ? t('UnusableName') : entry.isDirectory ? t('Folder') : `${typeName(entry)} · ${formatSize(entry.size)}`;

    return el('div', { ...row, class: `mat-tile mf-tile ${row.class}` },
        entry.isUnusable ? null : checkbox(entry),
        el('div', { class: 'mat-tile__media' + (picture ? ' has-image' : '') },
            picture ? thumbnail(entry, api.previewUrl(tab.rootId, entry.path)) : fileIcon(entry)),
        el('div', { class: 'mat-tile__body' },
            el('div', { class: 'mat-tile__title', title: entry.name, text: entry.name }),
            el('div', { class: 'mat-tile__meta', title: entry.isUnusable ? meta : null, text: meta })),
        entry.isUnusable ? null : menuButton(entry));
}
