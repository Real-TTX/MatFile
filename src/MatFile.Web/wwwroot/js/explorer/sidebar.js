// Das Menü links: Speicherorte als Baum mit ihrem Zustand, darunter die Favoriten.
import { api, errorText } from './api.js';
import { t, el, icon, flash, openMenu, askConfirm } from '../ui.js';
import { state, rights, activeTab, isFolderTab, rootOf } from './state.js';
import { fileIcon, rootIcon } from './files.js';

const tree = document.getElementById('mf-tree');
const bookmarkBox = document.getElementById('mf-bookmarks');
const bookmarkList = document.getElementById('mf-bookmark-list');
const overview = document.getElementById('mf-overview');

let actions = null;

const nodeId = (rootId, path) => `${rootId}:${path || ''}`;

/** "7:Fotos/2026" zurück in Speicherort und Pfad. */
function parseNode(item) {
    const id = item.dataset.treeId;
    const colon = id.indexOf(':');
    return { rootId: Number(id.slice(0, colon)), path: id.slice(colon + 1) };
}

/** Auf dem Handy liegt das Menü über der Seite: nach der Wahl geht es zu. */
function closeDrawer() {
    if (document.querySelector('.is-nav-open')) {
        document.querySelector('[data-nav-close]')?.click();
    }
}

export function initSidebar(callbacks) {
    actions = callbacks;

    overview.addEventListener('click', () => {
        closeDrawer();
        actions.showOverview();
    });

    // Ein Klick auf eine Zeile öffnet den Ordner - auch, wenn sie schon gewählt ist.
    tree.addEventListener('click', event => {
        const row = event.target.closest('.mat-tree__row');

        if (row && !event.target.closest('.mat-tree__toggle')) {
            const { rootId, path } = parseNode(row.parentElement);
            closeDrawer();
            actions.open(rootId, path);
        }
    });

    tree.addEventListener('keydown', event => {
        if (event.key === 'Enter' && event.target.matches('.mat-tree__item')) {
            const { rootId, path } = parseNode(event.target);
            actions.open(rootId, path);
        }
    });

    tree.addEventListener('mat:tree-load', event => loadChildren(event.detail.item));

    tree.addEventListener('contextmenu', event => {
        const item = event.target.closest('.mat-tree__item');

        if (item) {
            event.preventDefault();
            const { rootId, path } = parseNode(item);
            openMenu(event.clientX, event.clientY, path === ''
                ? locationMenu(rootOf(rootId))
                : folderMenu(rootId, path, path.split('/').pop()));
        }
    });

    bookmarkList.addEventListener('contextmenu', event => {
        const bookmark = state.bookmarks.find(item => String(item.id) === event.target.closest('li')?.dataset.id);

        if (bookmark) {
            event.preventDefault();
            openMenu(event.clientX, event.clientY, [
                { label: t('Open'), icon: 'folder-open', action: () => actions.open(bookmark.rootId, bookmark.path) },
                { label: t('OpenInNewTab'), icon: 'plus', action: () => actions.openTab(bookmark.rootId, bookmark.path) },
                '-',
                { label: t('RemoveBookmark'), icon: 'trash', danger: true, action: () => removeBookmark(bookmark) }
            ]);
        }
    });
}

const folderMenu = (rootId, path, name) => [
    { label: t('Open'), icon: 'folder-open', action: () => actions.open(rootId, path) },
    { label: t('OpenInNewTab'), icon: 'plus', action: () => actions.openTab(rootId, path) },
    { label: t('AddBookmark'), icon: 'star', action: () => addBookmark(rootId, path, name) }
];

/** Menü eines Speicherorts, dasselbe im Baum und auf der Kachel. */
export const locationMenu = root => [
    ...folderMenu(root.id, '', root.name),
    ...(rights.manageRoots ? [
        '-',
        {
            label: t('EditLocation'), icon: 'edit',
            action: () => { window.location.href = `/Admin/Locations/Edit?id=${root.id}&returnUrl=%2F`; }
        },
        { label: t('RemoveLocation'), icon: 'trash', danger: true, action: () => removeLocation(root) }
    ] : [])
];

async function removeLocation(root) {
    if (!await askConfirm(t('RemoveLocation'), t('RemoveLocationQuestion', root.name), t('Remove'), true)) {
        return;
    }

    try {
        await api.deleteRoot(root.id);
        flash(t('LocationRemoved'));
        await actions.reloadRoots();
    } catch (error) {
        flash(errorText(error.code), true);
    }
}

// ---------------------------------------------------------------- Baum

function node(rootId, path, name, symbol, badge) {
    return el('li', {
        class: 'mat-tree__item', 'data-lazy': true, 'data-tree-id': nodeId(rootId, path), 'aria-expanded': 'false'
    }, el('div', { class: 'mat-tree__row', title: name }, symbol, el('span', { class: 'mat-tree__label', text: name }), badge));
}

export function renderRoots() {
    const list = el('ul', { class: 'mat-tree mat-tree--nav', 'data-tree': true, 'aria-label': t('Roots') },
        state.roots.map(root => node(root.id, '', root.name,
            el('span', { class: 'mat-tree__icon' }, icon(rootIcon(root))),
            el('span', { class: 'mf-online', dataset: { rootId: root.id } }))));

    // MatUi richtet einen Baum nur einmal ein, deshalb kommt jedes Mal ein neuer.
    tree.replaceChildren(list);

    // Ohne Speicherort gibt es nichts anzulegen und nichts aufzuklappen; das Plus bleibt für alle, die einen hinzufügen dürfen.
    const none = state.roots.length === 0;
    document.getElementById('mf-new').closest('li').hidden = none;
    document.getElementById('mf-roots-title').hidden = none && !document.querySelector('#mf-roots-title a');
    window.MatUi.tree.init(tree);
    state.roots.forEach(showOnline);
    highlight();
}

async function loadChildren(item) {
    const { rootId, path } = parseNode(item);

    try {
        const data = await api.list(rootId, path);
        const folders = data.entries
            .filter(entry => entry.isDirectory && (state.settings.showHidden || !entry.isHidden))
            .sort((a, b) => a.name.localeCompare(b.name, undefined, { numeric: true, sensitivity: 'base' }));

        const children = folders.map(entry => node(rootId, entry.path, entry.name,
            el('span', { class: 'mat-tree__icon mat-tree__icon--folder' }, icon('folder'), icon('folder-open'))));

        window.MatUi.tree.setChildren(item, children.map(child => child.outerHTML).join(''));
        highlight();
    } catch (error) {
        window.MatUi.tree.setChildren(item, null);
        flash(errorText(error.code), true);
    }
}

/** Fragt jeden Speicherort, ob er erreichbar ist; ein fehlender lokaler Ordner zählt genauso. */
export function checkOnline(onChange) {
    state.roots.forEach(root => {
        api.status(root.id)
            .then(result => result.available, () => false)
            .then(available => {
                state.online[root.id] = available;
                showOnline(root);
                onChange(root);
            });
    });
}

/** Ein Punkt für eine Gegenstelle, die antwortet, ein rotes Kreuz für alles, was gerade nicht geht. */
function showOnline(root) {
    const slot = tree.querySelector(`.mf-online[data-root-id="${root.id}"]`);
    const online = state.online[root.id];

    if (!slot || online === undefined) {
        return;
    }

    const label = online ? t('Online') : t('NotAvailable');
    const quiet = online && root.type === 'Local';

    slot.className = 'mf-online' + (online ? '' : ' is-offline');
    slot.title = quiet ? '' : label;
    slot.replaceChildren(...(quiet ? [] : [
        online ? el('span', { class: 'mf-dot' }) : icon('x-circle'),
        el('span', { class: 'mat-sr-only', text: label })
    ]));
}

// ---------------------------------------------------------------- Favoriten

export function renderBookmarks() {
    bookmarkBox.hidden = state.bookmarks.length === 0;

    bookmarkList.replaceChildren(...state.bookmarks.map(bookmark => el('li', { class: 'mf-bookmark', dataset: { id: bookmark.id } },
        el('button', {
            type: 'button', class: 'mat-nav__item', title: bookmark.name,
            onclick: () => {
                closeDrawer();
                actions.open(bookmark.rootId, bookmark.path);
            }
        }, icon('star'), el('span', { text: bookmark.name })),
        el('button', {
            type: 'button', class: 'mf-bookmark__remove', 'aria-label': `${t('RemoveBookmark')}: ${bookmark.name}`,
            onclick: () => removeBookmark(bookmark)
        }, icon('x')))));

    highlight();
}

async function removeBookmark(bookmark) {
    try {
        await api.deleteBookmark(bookmark.id);
        state.bookmarks = state.bookmarks.filter(item => item.id !== bookmark.id);
        renderBookmarks();
    } catch (error) {
        flash(errorText(error.code), true);
    }
}

export async function addBookmark(rootId, path, name) {
    try {
        const bookmark = await api.addBookmark(rootId, path, name);

        if (!state.bookmarks.some(item => item.id === bookmark.id)) {
            state.bookmarks.push(bookmark);
        }

        renderBookmarks();
        flash(t('BookmarkAdded', name));
    } catch (error) {
        flash(errorText(error.code), true);
    }
}

// ---------------------------------------------------------------- Wo bin ich?

/** Hebt den offenen Ordner hervor; steht er nicht im Baum, seinen nächsten sichtbaren Elternordner. */
export function highlight() {
    const tab = activeTab();
    const folder = isFolderTab(tab) ? tab : null;

    overview.classList.toggle('is-active', tab?.kind === 'overview');

    tree.querySelectorAll('[aria-selected="true"], .is-within').forEach(item => {
        item.setAttribute('aria-selected', 'false');
        item.classList.remove('is-within');
    });

    if (folder) {
        const segments = folder.path ? folder.path.split('/') : [];

        for (let length = segments.length; length >= 0; length--) {
            const item = tree.querySelector(`[data-tree-id="${CSS.escape(nodeId(folder.rootId, segments.slice(0, length).join('/')))}"]`);

            if (item && isShown(item)) {
                if (length === segments.length) {
                    item.setAttribute('aria-selected', 'true');
                } else {
                    item.classList.add('is-within');
                }

                break;
            }
        }
    }

    bookmarkList.querySelectorAll('li').forEach(row => {
        const bookmark = state.bookmarks.find(item => String(item.id) === row.dataset.id);
        row.firstElementChild.classList.toggle('is-active',
            !!folder && !!bookmark && bookmark.rootId === folder.rootId && (bookmark.path || '') === folder.path);
    });
}

const isShown = item => !item.parentElement.closest('.mat-tree__item[aria-expanded="false"]');

tree.addEventListener('mat:tree-toggle', () => highlight());
