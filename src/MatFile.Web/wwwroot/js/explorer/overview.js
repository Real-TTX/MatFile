// Alle Speicherorte als Kacheln: Name, Art, Belegung und Zustand.
import { api, formatSize } from './api.js';
import { t, el, icon, iconButton, openMenu, openMenuAt } from '../ui.js';
import { state } from './state.js';
import { rootIcon, rootType } from './files.js';
import { locationMenu } from './sidebar.js';

/** Holt die Belegung je Speicherort nach; jede Antwort füllt ihre Kachel. */
export function loadSpaces(onChange, roots = state.roots) {
    roots.filter(root => state.space[root.id] === undefined).forEach(root => {
        state.space[root.id] = null;

        api.space(root.id)
            .then(result => {
                state.space[root.id] = result.supported ? result : null;
                onChange(root);
            })
            .catch(() => { });
    });
}

export function renderOverview(open) {
    return el('div', { class: 'mf-places' }, state.roots.map(root => place(root, open)));
}

/** Zeichnet nur die eine Kachel neu, wenn Belegung oder Zustand eintreffen. */
export function updatePlace(root, open) {
    document.querySelector(`.mf-place[data-root-id="${root.id}"]`)?.replaceWith(place(root, open));
}

function place(root, open) {
    const space = state.space[root.id];
    const online = state.online[root.id];
    const menu = () => locationMenu(root);

    return el('article', {
        class: 'mat-card mf-place' + (online === false ? ' is-offline' : ''),
        dataset: { rootId: root.id },
        oncontextmenu: event => {
            event.preventDefault();
            openMenu(event.clientX, event.clientY, menu());
        }
    },
    el('div', { class: 'mf-place__head' },
        el('span', { class: 'mf-icon mf-place__icon', dataset: { type: root.type } }, icon(rootIcon(root))),
        el('div', { class: 'mf-place__titles' },
            el('button', { type: 'button', class: 'mf-place__name', text: root.name, onclick: () => open(root.id, '') }),
            el('span', { class: 'mf-place__type', text: rootType(root) })),
        iconButton('more-vertical', `${t('Actions')}: ${root.name}`, event => openMenuAt(event.currentTarget, menu()), { class: 'mf-place__menu', 'data-tip': null })),
    el('div', { class: 'mat-meter', 'aria-hidden': 'true' },
        el('div', {
            class: 'mat-meter__fill',
            'data-tone': space?.percent >= 90 ? 'error' : null,
            style: `--mat-meter: ${space ? Math.min(100, Math.max(1, space.percent)) : 0}%`
        })),
    el('div', { class: 'mf-place__foot' },
        el('span', { text: space ? t('SpaceFree', formatSize(space.free), formatSize(space.total)) : t('SpaceUnknown') }),
        online === false
            ? el('span', { class: 'mat-pill mat-pill--error', text: t('NotAvailable') })
            : online && root.type !== 'Local' ? el('span', { class: 'mat-pill mat-pill--ok', text: t('Online') }) : null));
}
