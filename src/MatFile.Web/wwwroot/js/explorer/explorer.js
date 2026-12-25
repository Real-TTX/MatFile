// MatFile Explorer: Tabs, Navigation, Auswahl und Dateioperationen.
import { api, formatSize, errorText } from './api.js';
import { t, el, icon, iconButton, flash, emptyState, askName, askConfirm, openDialog, openMenu, openMenuAt, closeMenu, factList } from '../ui.js';
import {
    state, rights, activeTab, isFolderTab, createTab, permissions, rootOf, rootName, tabTitle, fullPath, visibleEntries, usableEntries, selectedEntries
} from './state.js';
import { initSidebar, renderRoots, renderBookmarks, checkOnline, highlight, addBookmark, refreshFolder, refreshBranch, refreshTree } from './sidebar.js';
import { loadSpaces, renderOverview, updatePlace } from './overview.js';
import { renderSearch, runSearch } from './searchview.js';
import { newSearch, disposeSearch } from './search.js';
import { listFrame, listRow, gridFrame, gridTile } from './listing.js';
import { renderDetails, showProperties, detailsVisible, setOverlay, isWide, onWidthChange } from './details.js';
import { uploadFiles, fromInput, fromDrop, trackJob, onTransfersFinished } from './transfers.js';
import { openPreview, isPreviewOpen } from './preview.js';
import { downloadFile, downloadZip } from './download.js';

const page = {
    tabs: document.getElementById('mf-tabs'),
    newTab: document.getElementById('mf-new-tab'),
    path: document.getElementById('mf-path'),
    files: document.getElementById('mf-files'),
    bar: document.getElementById('mf-bar'),
    content: document.getElementById('mf-content'),
    status: document.getElementById('mf-status')
};

const isMac = /Mac|iPhone|iPad/.test(navigator.platform);
const controlKey = isMac ? '⌘' : t('Keys.Ctrl');

const fail = error => flash(errorText(error?.code), true);

// ---------------------------------------------------------------- Tabs

/** Der Tab, dessen Inhalt gerade dasteht. */
let front = null;

async function activate(index) {
    if (index < 0 || index >= state.tabs.length) {
        return;
    }

    // Alle Tabs teilen sich eine Fläche: jeder merkt sich seine Stelle selbst.
    if (front) {
        front.scroll = page.content.scrollTop;
    }

    state.active = index;
    const tab = activeTab();
    front = tab;
    renderAll();
    page.content.scrollTop = tab.scroll;

    if (isFolderTab(tab) && !tab.loaded && !tab.loading) {
        await navigate(tab, tab.rootId, tab.path);
    } else {
        refreshStale();
    }
}

function addTab(tab) {
    state.tabs.push(tab);
    return activate(state.tabs.length - 1);
}

const openTab = (rootId, path) => addTab(createTab('folder', rootId, path));

function closeTab(index) {
    if (state.tabs.length < 2) {
        return;
    }

    const [closed] = state.tabs.splice(index, 1);

    if (closed.search) {
        disposeSearch(closed.search);
    }

    const next = index < state.active ? state.active - 1 : Math.min(state.active, state.tabs.length - 1);
    persistTabs();
    activate(next);
}

function closeOthers(keep) {
    state.tabs.filter(tab => tab !== keep && tab.search).forEach(tab => disposeSearch(tab.search));
    state.tabs = state.tabs.filter(tab => tab === keep || tab.pinned);
    persistTabs();
    activate(state.tabs.indexOf(keep));
}

function togglePin(tab) {
    tab.pinned = !tab.pinned;
    renderTabs();
    persistTabs();
}

/** Neuer Ordnertab beim offenen Ordner, sonst beim ersten Speicherort. */
function newTab() {
    const tab = activeTab();
    const rootId = tab?.rootId ?? state.roots[0]?.id;

    if (rootId === undefined) {
        return;
    }

    openTab(rootId, isFolderTab(tab) ? tab.path : '');
}

const tabIcon = tab => tab.kind === 'overview' ? 'hard-drive' : tab.kind === 'search' ? 'search' : 'folder';

function renderTabs() {
    const hadFocus = page.tabs.contains(document.activeElement);

    page.tabs.replaceChildren(...state.tabs.map((tab, index) => {
        const active = index === state.active;
        const title = tabTitle(tab);

        return el('div', { class: 'mat-worktab' + (active ? ' is-active' : ''), dataset: { index } },
            el('button', { type: 'button', class: 'mat-worktab__main', role: 'tab', 'aria-selected': String(active), title },
                icon(tab.pinned ? 'pin' : tabIcon(tab)),
                el('span', { class: 'mat-worktab__title', text: title })),
            state.tabs.length > 1
                ? el('button', { type: 'button', class: 'mat-worktab__close', tabindex: '-1', 'aria-label': `${t('CloseTab')}: ${title}` }, icon('x'))
                : null);
    }));

    window.MatUi.refresh(page.tabs.parentElement);

    if (hadFocus) {
        page.tabs.querySelector('.is-active .mat-worktab__main')?.focus({ preventScroll: true });
    }
}

const tabIndexOf = element => Number(element.closest('.mat-worktab').dataset.index);

page.tabs.addEventListener('mat:worktab-select', event => {
    event.preventDefault();
    activate(tabIndexOf(event.target));
});

page.tabs.addEventListener('mat:worktab-close', event => {
    event.preventDefault();
    closeTab(tabIndexOf(event.target));
});

page.tabs.addEventListener('contextmenu', event => {
    const box = event.target.closest('.mat-worktab');

    if (!box) {
        return;
    }

    event.preventDefault();
    const index = tabIndexOf(box);
    const tab = state.tabs[index];

    openMenu(event.clientX, event.clientY, [
        ...(isFolderTab(tab) ? [
            { label: tab.pinned ? t('Unpin') : t('Pin'), icon: tab.pinned ? 'pin-off' : 'pin', action: () => togglePin(tab) },
            { label: t('OpenInNewTab'), icon: 'copy', action: () => openTab(tab.rootId, tab.path) },
            '-'
        ] : []),
        { label: t('CloseTab'), icon: 'x', disabled: state.tabs.length < 2, action: () => closeTab(index) },
        { label: t('CloseOthers'), icon: 'x-circle', disabled: state.tabs.length < 2, action: () => closeOthers(tab) }
    ]);
});

page.newTab.addEventListener('click', newTab);

// Der Rechtsklick fragt nach der Art des Tabs.
page.newTab.addEventListener('contextmenu', event => {
    event.preventDefault();
    openMenuAt(page.newTab, [
        { label: t('NewTab'), icon: 'folder', action: newTab },
        { label: t('AllLocations'), icon: 'hard-drive', action: () => addTab(createTab('overview')).then(refreshSpaces) },
        { label: t('SearchTab'), icon: 'search', action: () => openSearch('') }
    ]);
});

// ---------------------------------------------------------------- Merken

let tabsTimer = null;
let settingsTimer = null;

/** Angeheftete Ordnertabs bleiben über die Anmeldung hinaus. */
function persistTabs() {
    clearTimeout(tabsTimer);
    tabsTimer = setTimeout(() => {
        const pinned = state.tabs.filter(tab => tab.pinned && isFolderTab(tab)).map((tab, order) => ({
            rootId: tab.rootId,
            path: tab.path,
            title: tabTitle(tab),
            sortOrder: order,
            isActive: tab === activeTab()
        }));

        api.saveTabs(pinned).catch(() => { /* Nicht kritisch für die Bedienung. */ });
    }, 500);
}

function persistSettings() {
    clearTimeout(settingsTimer);
    settingsTimer = setTimeout(() => api.saveSettings(state.settings).catch(() => { }), 400);
}

document.addEventListener('matfile:nav-width', event => {
    state.settings.sidebarWidth = event.detail;
    persistSettings();
});

/** Die Adresse zeigt den offenen Ordner - neu laden und Weitergeben führen wieder dorthin. */
function syncAddress(tab) {
    const query = isFolderTab(tab) ? new URLSearchParams({ root: tab.rootId, ...(tab.path ? { path: tab.path } : {}) }) : null;
    const address = query ? `/?${query}` : '/';

    if (address !== window.location.pathname + window.location.search) {
        window.history.replaceState(null, '', address);
    }

    document.title = tab ? `${tabTitle(tab)} · MatFile` : 'MatFile';

    const returnUrl = document.querySelector('#user-menu input[name="returnUrl"]');

    if (returnUrl) {
        returnUrl.value = address;
    }
}

// ---------------------------------------------------------------- Navigation

let requestNumber = 0;

/**
 * Lädt einen Ordner in den Tab.
 * @param options.history false beim Blättern im Verlauf
 * @param options.keep    true beim Aktualisieren desselben Ordners: Auswahl, Filter und Stelle bleiben
 */
async function navigate(tab, rootId, path, { history = true, keep = false } = {}) {
    const request = ++requestNumber;

    Object.assign(tab, { request, loading: true, leaving: !keep, stale: false });
    renderBusy();

    try {
        const data = await api.list(rootId, path);

        // Inzwischen ging es in diesem Tab schon woanders hin.
        if (tab.request !== request) {
            return;
        }

        const kept = keep ? new Set(data.entries.map(entry => entry.path)) : null;

        Object.assign(tab, {
            kind: 'folder',
            search: null,
            view: null,
            rootId: data.rootId,
            rootName: data.rootName,
            path: data.path || '',
            parentPath: data.parentPath,
            permissions: data.permissions,
            entries: data.entries,
            selection: new Set(kept ? [...tab.selection].filter(item => kept.has(item)) : []),
            anchor: kept?.has(tab.anchor) ? tab.anchor : null,
            cursor: kept?.has(tab.cursor) ? tab.cursor : null,
            filter: keep ? tab.filter : '',
            loaded: true,
            error: null
        });
    } catch (error) {
        if (tab.request !== request) {
            return;
        }

        Object.assign(tab, {
            kind: 'folder', search: null, view: null, rootId, path: path || '', rootName: rootName(rootId),
            parentPath: path ? path.split('/').slice(0, -1).join('/') : null,
            entries: [], permissions: null, selection: new Set(), loaded: true,
            error: { 404: 'ErrorNotFound', 403: 'ErrorAccess', 503: 'ErrorUnavailable' }[error.status] || 'Error'
        });
    }

    // Auch ein Ordner, der sich nicht öffnen lässt, gehört in den Verlauf: sonst führte „Zurück“ an dem davor vorbei.
    if (history) {
        tab.history = [...tab.history.slice(0, tab.historyIndex + 1), { rootId: tab.rootId, path: tab.path }];
        tab.historyIndex = tab.history.length - 1;
    }

    tab.loading = false;
    tab.leaving = false;

    if (!keep) {
        tab.scroll = 0;
    }

    if (!tab.error) {
        refreshFolder(tab.rootId, tab.path, tab.entries);
    }

    if (tab === activeTab()) {
        const scroll = keep ? page.content.scrollTop : 0;

        // Ein offenes Menü meint noch einen Eintrag des vorigen Ordners.
        if (!keep) {
            closeMenu(true);
        }

        renderAll();
        page.content.scrollTop = scroll;
    }

    persistTabs();
    refreshStale();
}

/** Dateien haben sich geändert: der offene Ordner lädt gleich neu, die übrigen Tabs, sobald sie wieder vorn sind. */
function contentChanged() {
    markStale();
    refreshStale();
}

const markStale = () => state.tabs.forEach(tab => { tab.stale = true; });

/** Was gerade lädt, bleibt ungestört: navigate() fragt am Ende hier noch einmal nach. */
function refreshStale() {
    const tab = activeTab();

    if (isFolderTab(tab) && tab.stale && !tab.loading) {
        reload();
    }
}

/** Einen Ordner im offenen Tab zeigen; ohne Tab in einem neuen. */
function open(rootId, path) {
    const tab = activeTab();

    if (!tab) {
        return openTab(rootId, path);
    }

    if (tab.search) {
        disposeSearch(tab.search);
    }

    return navigate(tab, rootId, path);
}

/** Stelle im Verlauf für Zurück (-1) und Vorwärts (1). Die Übersicht steht nicht darin: von dort geht es zurück in den Ordner davor. */
const historyStep = (tab, step) => tab.historyIndex + (tab.kind === 'overview' && step < 0 ? 0 : step);

const canStep = (tab, step) => !!tab?.history[historyStep(tab, step)];

function goHistory(step) {
    const tab = activeTab();

    if (canStep(tab, step)) {
        tab.historyIndex = historyStep(tab, step);
        const target = tab.history[tab.historyIndex];
        navigate(tab, target.rootId, target.path, { history: false });
    }
}

const canGoUp = tab => isFolderTab(tab) && tab.parentPath !== null && tab.parentPath !== undefined;

function goUp() {
    const tab = activeTab();

    if (canGoUp(tab)) {
        navigate(tab, tab.rootId, tab.parentPath);
    }
}

async function reload() {
    const tab = activeTab();

    if (tab?.kind === 'overview') {
        state.space = {};
        await reloadRoots();
    } else if (tab?.kind === 'search') {
        if (tab.search.id) {
            runSearch(tab, searchUpdated);
        }
    } else if (tab) {
        await navigate(tab, tab.rootId, tab.path, { history: false, keep: true });
    }
}

/**
 * Neu laden und den genannten Eintrag wählen - nach dem Anlegen und Umbenennen. Liefert den Eintrag.
 * Zeigt der Tab inzwischen einen anderen Ordner oder ist er auf dem Weg dorthin, bleibt er dabei.
 */
async function reloadAndSelect(tab, rootId, folder, path) {
    markStale();

    if (!isFolderTab(tab) || tab.leaving || tab.rootId !== rootId || tab.path !== folder) {
        refreshStale();
        return null;
    }

    tab.filter = '';
    await navigate(tab, rootId, folder, { history: false, keep: true });
    return showEntry(tab, path);
}

/** Wählt einen Eintrag und zeigt ihn. Liefert null, wenn der Tab nicht mehr vorn ist oder ihn nicht hat. */
function showEntry(tab, path) {
    const entry = tab === activeTab() && isFolderTab(tab) && entryAt(path);

    if (!entry) {
        return null;
    }

    selectOnly(path);
    scrollToEntry(path);
    return entry;
}

async function reloadRoots() {
    state.roots = await api.roots();
    renderRoots();
    checkOnline(placeChanged);

    // Ein Speicherort ist weg: seine Tabs zeigen stattdessen die Übersicht, und seine Favoriten gibt es nicht mehr.
    state.tabs.filter(tab => tab.rootId !== null && !rootOf(tab.rootId)).forEach(tab => {
        if (tab.search) {
            disposeSearch(tab.search);
        }

        Object.assign(tab, createTab('overview'), { id: tab.id });
    });

    state.bookmarks = state.bookmarks.filter(bookmark => rootOf(bookmark.rootId));
    renderBookmarks();

    refreshSpaces();
    renderAll();
}

/** Die Übersicht im offenen Tab. Ein angehefteter behält seinen Ordner, dann hat sie einen eigenen. */
function showOverview() {
    const tab = activeTab();
    const existing = state.tabs.findIndex(item => item.kind === 'overview');

    if (tab?.search) {
        disposeSearch(tab.search);
    }

    if (tab && !tab.pinned) {
        Object.assign(tab, createTab('overview'), { id: tab.id, history: tab.history, historyIndex: tab.historyIndex });
        persistTabs();
        renderAll();
    } else if (existing >= 0) {
        activate(existing);
    } else {
        addTab(createTab('overview'));
    }

    refreshSpaces();
    checkOnline(placeChanged);
}

const refreshSpaces = () => loadSpaces(placeChanged);

/** Belegung oder Zustand eines Speicherorts sind eingetroffen. */
function placeChanged(root) {
    const tab = activeTab();

    if (tab?.kind === 'overview') {
        updatePlace(root, open);
    } else if (isFolderTab(tab) && tab.rootId === root.id) {
        renderStatus();
    }
}

async function openEntry(entry) {
    const tab = activeTab();

    if (entry.isDirectory) {
        await navigate(tab, tab.rootId, entry.path);
    } else if (!permissions().canDownload) {
        flash(t('ErrorAccessDenied'), true);
    } else if (entry.preview && entry.preview !== 'none') {
        preview(entry, false);
    } else {
        downloadFile(tab.rootId, entry.path);
    }
}

/** Vorschau mit den Rechten des Speicherorts öffnen - auf Wunsch gleich im Editor. */
function preview(entry, edit) {
    const tab = activeTab();
    const { canDownload, canWrite } = permissions(tab);
    const entries = usableEntries(tab);
    // Eine eben angelegte versteckte Datei fehlt in der Liste; sonst ginge statt ihrer die erste zum Bearbeiten auf.
    openPreview(tab.rootId, entries.some(item => item.path === entry.path) ? entries : [entry], entry.path, { canDownload, canWrite, edit, onSaved: contentChanged });
}

// ---------------------------------------------------------------- Suche

function openSearch(term) {
    const from = activeTab();
    const rootId = from?.rootId ?? state.roots[0]?.id;

    if (rootId === undefined) {
        return;
    }

    const tab = createTab('search', rootId);
    tab.search = newSearch(rootId, isFolderTab(from) ? from.path : '');
    tab.search.term = term;
    tab.search.hidden = state.settings.showHidden;
    addTab(tab);

    if (term.length >= 2) {
        runSearch(tab, searchUpdated);
    } else {
        document.getElementById('mf-search-term')?.focus();
    }
}

let lastSearchTitle = '';

function searchUpdated(tab) {
    const title = tabTitle(tab);

    if (title !== lastSearchTitle) {
        lastSearchTitle = title;
        renderTabs();
    }
}

const searchActions = {
    onUpdate: searchUpdated,

    open(rootId, hit) {
        const { canDownload, canWrite } = rootOf(rootId)?.permissions || {};

        if (hit.isDirectory) {
            openTab(rootId, hit.path);
        } else if (!canDownload) {
            flash(t('ErrorAccessDenied'), true);
        } else if (hit.preview && hit.preview !== 'none') {
            openPreview(rootId, [hit], hit.path, { canDownload, canWrite, onSaved: contentChanged });
        } else {
            downloadFile(rootId, hit.path);
        }
    },

    /** Den Ordner des Treffers in einem eigenen Tab zeigen; die Suche bleibt mit ihren Ergebnissen offen. */
    async reveal(rootId, hit) {
        const tab = createTab('folder', rootId, hit.parentPath || '');
        await addTab(tab);
        showEntry(tab, hit.path);
    }
};

// ---------------------------------------------------------------- Anzeige: Pfadzeile

const back = iconButton('back', t('Back'), () => goHistory(-1), { 'data-tip-align': 'start', 'data-tip-place': 'below' });
const forward = iconButton('arrow-right', t('Forward'), () => goHistory(1), { class: 'mf-path__wide', 'data-tip-place': 'below' });
const up = iconButton('arrow-up', t('Up'), goUp, { 'data-tip-place': 'below' });
const refresh = iconButton('refresh', t('Refresh'), () => reload(), { class: 'mf-path__wide', 'data-tip-place': 'below' });
const crumbs = el('nav', { class: 'mf-crumbs', 'aria-label': t('Path') });

const filter = el('input', {
    class: 'mat-input', type: 'search', placeholder: t('SearchPlaceholder'), 'aria-label': t('Search'), autocomplete: 'off', spellcheck: 'false',
    oninput: () => {
        activeTab().filter = filter.value.trim();
        renderListing();
        // Was der Filter ausblendet, zählt nicht mehr zur Auswahl.
        selectionChanged();
    },
    onkeydown: event => {
        if (event.key === 'Enter') {
            event.preventDefault();
            openSearch(filter.value.trim());
        } else if (event.key === 'Escape' && filter.value) {
            event.preventDefault();
            filter.value = '';
            filter.dispatchEvent(new Event('input'));
        }
    }
});

const filterBox = el('div', { class: 'mat-input-icon mf-filter' }, icon('search'), filter);

page.path?.append(el('div', { class: 'mf-path__buttons' }, back, forward, up, refresh), crumbs, filterBox);

function renderPath(tab) {
    const crumb = (label, onclick, current, iconName) => el('button', {
        type: 'button', class: 'mf-crumb', 'aria-current': current ? 'page' : null, onclick,
        'aria-label': iconName && !current ? t('AllLocations') : null, title: iconName ? t('AllLocations') : null
    }, iconName ? icon(iconName) : null, label ? el('span', { text: label }) : null);

    const parts = [crumb(isFolderTab(tab) ? '' : t('AllLocations'), showOverview, tab?.kind === 'overview', 'hard-drive')];

    if (isFolderTab(tab)) {
        const segments = tab.path ? tab.path.split('/') : [];
        parts.push(crumb(rootName(tab.rootId) || tab.rootName, () => open(tab.rootId, ''), segments.length === 0));
        segments.forEach((segment, index) => parts.push(
            crumb(segment, () => open(tab.rootId, segments.slice(0, index + 1).join('/')), index === segments.length - 1)));
    } else if (tab?.kind === 'search') {
        parts.push(el('span', { class: 'mf-crumb', 'aria-current': 'page' }, el('span', { text: t('SearchTab') })));
    }

    crumbs.replaceChildren(...parts.flatMap((part, index) => index === 0 ? [part] : [icon('chevron-right', 'mf-crumbs__sep'), part]));
    crumbs.scrollLeft = crumbs.scrollWidth;

    back.disabled = !canStep(tab, -1);
    forward.disabled = !canStep(tab, 1);
    up.disabled = !canGoUp(tab);
    filterBox.hidden = !isFolderTab(tab);

    if (isFolderTab(tab) && filter.value.trim() !== tab.filter) {
        filter.value = tab.filter;
    }
}

// ---------------------------------------------------------------- Anzeige: Befehle

const command = (name, label, onclick, { disabled, danger } = {}) => el('button', {
    type: 'button', class: 'mat-btn mat-btn--ghost mat-btn--sm mf-cmd' + (danger ? ' mf-cmd--danger' : ''),
    'aria-label': label, 'data-tip': label, 'data-tip-place': 'below', disabled: !!disabled, onclick
}, icon(name), el('span', { text: label }));

const commands = el('div', { class: 'mf-bar__commands' });

/** Ein hochgeladener Ordner legt Unterordner an, dafür reicht das Recht zum Hochladen allein nicht. */
const canUploadFolder = access => !!access.canUpload && !!access.canWrite;

const viewButton = (mode, iconName, label) => el('button', {
    type: 'button', class: 'mat-seg__btn', 'aria-label': label, 'data-tip': label, 'data-tip-place': 'below', dataset: { view: mode },
    onclick: () => {
        state.settings.viewMode = mode;
        persistSettings();
        renderListing();
        renderBar();
    }
}, icon(iconName));

const views = el('div', { class: 'mat-seg mf-views', role: 'group', 'aria-label': t('MenuView') },
    viewButton('list', 'list', t('ViewList')), viewButton('grid', 'grid', t('ViewGrid')));

const detailsButton = iconButton('panel-right', t('Details'), toggleDetails, { class: 'mat-btn--sm', 'data-tip-place': 'below' });

const moreButton = iconButton('more-horizontal', t('MoreActions'), () => openMenuAt(moreButton, viewMenu()),
    { class: 'mat-btn--sm', 'data-tip-place': 'below', 'data-tip-align': 'end', 'aria-haspopup': 'menu' });

page.bar?.append(commands, el('div', { class: 'mf-bar__tools' }, views, detailsButton, moreButton));

function renderBar() {
    const tab = activeTab();
    const folder = isFolderTab(tab);
    const access = permissions(tab);
    const selected = selectedEntries(tab);

    page.bar.hidden = !folder;
    page.bar.classList.toggle('has-selection', selected.length > 0);

    commands.replaceChildren(...(selected.length > 0 ? [
        el('button', { type: 'button', class: 'mf-bar__count', 'aria-label': `${t('Selected', selected.length)} - ${t('ClearSelection')}`, onclick: clearSelection },
            icon('x'), el('span', { text: t('Selected', selected.length) })),
        command('download', t('Download'), downloadSelected, { disabled: !access.canDownload }),
        command('cut', t('Cut'), () => setClipboard(true), { disabled: !access.canDelete }),
        command('copy', t('Copy'), () => setClipboard(false), { disabled: !access.canRead }),
        selected.length === 1 ? command('edit', t('Rename'), () => renameEntry(selected[0]), { disabled: !access.canWrite }) : null,
        command('file-archive', t('CompressShort'), compressSelected, { disabled: !access.canWrite }),
        command('trash', t('Delete'), deleteSelected, { disabled: !access.canDelete, danger: true })
    ] : [
        command('upload', t('Upload'), () => chooseUpload(false), { disabled: !access.canUpload }),
        command('folder-plus', t('NewFolder'), newFolder, { disabled: !access.canWrite }),
        command('file-plus', t('NewFile'), newFile, { disabled: !access.canWrite }),
        state.clipboard ? command('paste', `${t('Paste')} (${state.clipboard.paths.length})`, paste, { disabled: !access.canWrite }) : null
    ]).filter(Boolean));

    views.querySelectorAll('button').forEach(button =>
        button.setAttribute('aria-pressed', String(button.dataset.view === (state.settings.viewMode === 'grid' ? 'grid' : 'list'))));

    detailsButton.setAttribute('aria-pressed', String(detailsVisible()));

    // Das Menü „Neu“ links gilt für den offenen Ordner.
    document.querySelectorAll('[data-mf-new]').forEach(item => {
        const kind = item.dataset.mfNew;
        item.disabled = kind === 'upload' ? !access.canUpload : kind === 'upload-folder' ? !canUploadFolder(access) : !access.canWrite;
    });
}

function sortBy(key) {
    const { settings } = state;
    settings.sortDir = settings.sortKey === key && settings.sortDir === 'asc' ? 'desc' : 'asc';
    settings.sortKey = key;
    persistSettings();
    renderListing();
}

function toggleDetails() {
    if (isWide()) {
        state.settings.showDetails = !state.settings.showDetails;
        persistSettings();
    } else {
        setOverlay(!detailsVisible());
    }

    renderDetailsPanel();
    renderBar();
}

/** Alles rund um die Ansicht und den Ordner, was keinen eigenen Knopf braucht. */
function viewMenu() {
    const tab = activeTab();
    const { settings } = state;
    const sort = (key, label) => ({ label: `${t('SortBy')}: ${label}`, icon: settings.sortDir === 'desc' && settings.sortKey === key ? 'sort-desc' : 'sort-asc', checked: settings.sortKey === key, action: () => sortBy(key) });

    return [
        sort('name', t('Name')), sort('size', t('Size')), sort('modified', t('Modified')),
        '-',
        { label: t('ShowHidden'), icon: 'eye', checked: settings.showHidden, action: toggleHidden },
        { label: allSelected() ? t('ClearSelection') : t('SelectAll'), icon: 'list-checks', keys: `${controlKey}+A`, action: toggleSelectAll },
        { label: t('Refresh'), icon: 'refresh', keys: 'F5', action: reload },
        '-',
        { label: t('AddBookmark'), icon: 'star', action: () => addBookmark(tab.rootId, tab.path, tabTitle(tab)) },
        { label: tab.pinned ? t('Unpin') : t('Pin'), icon: tab.pinned ? 'pin-off' : 'pin', action: () => togglePin(tab) },
        { label: t('Properties'), icon: 'info', action: () => showProperties(tab, null) }
    ];
}

function toggleHidden() {
    state.settings.showHidden = !state.settings.showHidden;
    persistSettings();
    renderListing();
    selectionChanged();
    refreshTree();
}

// ---------------------------------------------------------------- Anzeige: Inhalt

function renderAll() {
    const tab = activeTab();

    renderTabs();
    renderPath(tab);
    renderListing();
    renderStatus();
    renderDetailsPanel();
    renderBar();
    renderBusy();
    highlight();
    syncAddress(tab);
}

const renderDetailsPanel = () => renderDetails(toggleDetails, { refresh: renderDetailsPanel });

function renderBusy() {
    const busy = !!activeTab()?.loading;
    page.files.classList.toggle('is-loading', busy);
    page.files.setAttribute('aria-busy', String(busy));
}

const linkButton = (iconName, label, href) => el('a', { class: 'mat-btn mat-btn--primary', href }, icon(iconName), el('span', { text: label }));

function renderListing() {
    const tab = activeTab();

    page.files.classList.toggle('is-plain', !isFolderTab(tab));

    if (state.roots.length === 0) {
        page.content.replaceChildren(rights.manageRoots
            ? emptyState('server', t('NoRootsTitle'), t('NoRootsAdmin'), linkButton('plus', t('AddLocation'), '/Admin/Locations/Edit?returnUrl=%2F'))
            : emptyState('server', t('NoRootsTitle'), t('NoRoots')));
    } else if (tab.kind === 'overview') {
        page.content.replaceChildren(renderOverview(open));
    } else if (tab.kind === 'search') {
        page.content.replaceChildren(...renderSearch(tab, searchActions));
    } else {
        renderFolder(tab);
    }
}

function renderFolder(tab) {
    if (tab.error) {
        page.content.replaceChildren(emptyState('alert', t(tab.error), '', el('button', {
            type: 'button', class: 'mat-btn mat-btn--secondary', onclick: reload
        }, icon('refresh'), el('span', { text: t('Retry') }))));
        return;
    }

    if (!tab.loaded) {
        page.content.replaceChildren();
        return;
    }

    const entries = visibleEntries(tab);

    if (entries.length === 0) {
        page.content.replaceChildren(tab.filter
            ? emptyState('filter', t('FilterNoMatch'), '', el('button', {
                type: 'button', class: 'mat-btn mat-btn--secondary', onclick: () => openSearch(tab.filter)
            }, icon('search'), el('span', { text: t('SearchRecursive') })))
            : emptyState('folder-open', t('EmptyTitle'), permissions(tab).canUpload ? t('EmptyText') : ''));
        return;
    }

    const grid = state.settings.viewMode === 'grid';
    const place = `${tab.id}|${tab.rootId}|${tab.path}|${grid}`;
    // Beim Aktualisieren bleibt so viel stehen wie vorher, sonst spränge die Liste nach oben.
    const wanted = listed?.place === place ? listed.count : BATCH;
    const frame = grid ? gridFrame() : listFrame(entries.length, sortBy);

    listed = { place, tab, entries, frame, into: grid ? frame : frame.tBodies[0], make: grid ? gridTile : listRow, rest: el('div', { 'aria-hidden': 'true' }), count: 0 };
    page.content.replaceChildren(frame, listed.rest);
    showEntries(wanted);
}

// In einem Ordner mit Tausenden Dateien entstehen nur die Zeilen, die man sieht, und ein Stück darunter.
// Ein leerer Block hält den Platz für den Rest frei, damit die Bildlaufleiste stimmt.
const BATCH = 200;
let listed = null;

/** Sorgt dafür, dass mindestens die ersten `count` Einträge dastehen. */
function showEntries(count) {
    const { tab, entries, into, make, frame, rest } = listed;
    const end = Math.min(entries.length, Math.ceil(count / BATCH) * BATCH);

    if (end > listed.count) {
        into.append(...entries.slice(listed.count, end).map(entry => make(tab, entry)));
        listed.count = end;
        applySelection();
    }

    rest.style.height = `${Math.round((entries.length - end) * frame.offsetHeight / end)}px`;
}

page.content?.addEventListener('scroll', () => {
    if (!listed?.frame.isConnected || listed.count >= listed.entries.length) {
        return;
    }

    const box = page.content;
    const height = listed.frame.offsetHeight;
    const needed = box.scrollTop + 2 * box.clientHeight;

    if (needed > height) {
        showEntries(Math.max(listed.count + 1, Math.ceil(listed.count * needed / height)));
    }
}, { passive: true });

function renderStatus() {
    const tab = activeTab();
    page.status.hidden = !isFolderTab(tab) || !!tab.error || !tab.loaded;

    if (page.status.hidden) {
        return;
    }

    const count = visibleEntries(tab).length;
    const selected = selectedEntries(tab);
    const size = selected.reduce((sum, entry) => sum + (entry.isDirectory ? 0 : entry.size), 0);
    const space = state.space[tab.rootId];

    if (space === undefined) {
        loadSpaces(placeChanged, [rootOf(tab.rootId)].filter(Boolean));
    }

    page.status.replaceChildren(
        el('span', { text: count === 1 ? t('ItemOne') : t('Items', count) }),
        selected.length > 0 ? el('span', { class: 'mf-status__selection', text: size > 0 ? t('SelectedWithSize', selected.length, formatSize(size)) : t('Selected', selected.length) }) : '',
        space ? el('span', { class: 'mf-status__space', text: t('SpaceFree', formatSize(space.free), formatSize(space.total)) }) : '');
}

// ---------------------------------------------------------------- Auswahl

function selectionChanged() {
    applySelection();
    renderStatus();
    renderDetailsPanel();
    renderBar();
}

function applySelection() {
    const tab = activeTab();

    if (!isFolderTab(tab)) {
        return;
    }

    const some = selectedEntries(tab).length > 0;

    // Ohne Auswahl endet auch das Auswählen durch Antippen.
    tab.selecting &&= some;
    page.content.classList.toggle('has-selection', some);

    page.content.querySelectorAll('.mf-row').forEach(row => {
        const selected = tab.selection.has(row.dataset.path);

        // Nur anfassen, was sich ändert: das hält auch lange Listen flott.
        if (row.classList.contains('is-selected') === selected) {
            return;
        }

        row.classList.toggle('is-selected', selected);
        row.setAttribute('aria-selected', String(selected));
        row.querySelector('.mf-check input').checked = selected;
    });

    const all = page.content.querySelector('[data-select-all]');

    if (all) {
        all.checked = allSelected();
        all.indeterminate = !all.checked && some;
    }
}

function selectOnly(path) {
    const tab = activeTab();
    Object.assign(tab, { selection: new Set([path]), anchor: path, cursor: null, selecting: false });
    selectionChanged();
}

function toggleSelection(path) {
    const tab = activeTab();

    if (!tab.selection.delete(path)) {
        tab.selection.add(path);
    }

    tab.anchor = path;
    tab.cursor = null;
    selectionChanged();
}

/** Ein Kästchen oder langes Drücken: ab jetzt wählt am Handy auch das Antippen aus, bis nichts mehr gewählt ist. */
function startSelecting(path) {
    activeTab().selecting = true;
    toggleSelection(path);
}

/** Vom Ankerpunkt bis hierher; der Anker bleibt stehen. */
function selectRange(path) {
    const tab = activeTab();
    const paths = usableEntries(tab).map(entry => entry.path);
    const from = paths.indexOf(tab.anchor);
    const to = paths.indexOf(path);

    if (from < 0 || to < 0) {
        selectOnly(path);
        return;
    }

    tab.selection = new Set(paths.slice(Math.min(from, to), Math.max(from, to) + 1));
    tab.cursor = path;
    selectionChanged();
}

function allSelected() {
    const tab = activeTab();
    const entries = isFolderTab(tab) ? usableEntries(tab) : [];
    return entries.length > 0 && entries.every(entry => tab.selection.has(entry.path));
}

/** Derselbe Weg hin und zurück - Haken in der Kopfzeile, Menü und Strg+A. */
function toggleSelectAll() {
    const tab = activeTab();
    tab.selection = new Set(allSelected() ? [] : usableEntries(tab).map(entry => entry.path));
    tab.selecting = true;
    selectionChanged();
}

function clearSelection() {
    const tab = activeTab();

    if (isFolderTab(tab) && tab.selection.size > 0) {
        tab.selection.clear();
        selectionChanged();
    }
}

/** Der Eintrag zu einer Zeile. Nur einer mit einem Backslash im Namen kann denselben Pfad haben, und um den geht es nie. */
const entryAt = path => activeTab().entries.find(entry => entry.path === path && !entry.isUnusable);

const rowOf = path => page.content.querySelector(`.mf-row[data-path="${CSS.escape(path)}"]`);

function scrollToEntry(path) {
    if (!rowOf(path) && listed?.frame.isConnected) {
        showEntries(listed.entries.indexOf(entryAt(path)) + 1);
    }

    rowOf(path)?.scrollIntoView({ block: 'nearest' });
}

// ---------------------------------------------------------------- Dateioperationen

// Während ein Dialog offen ist, kann im Tab ein anderer Ordner ankommen. Speicherort und Pfad stehen deshalb vorher fest.

async function newFolder() {
    const tab = activeTab();
    const { rootId, path } = tab;
    const name = await askName(t('NewFolder'), { value: t('NewFolderName'), icon: 'folder-plus', label: t('Create') });

    if (name) {
        try {
            const created = await api.createFolder(rootId, path, name);
            await reloadAndSelect(tab, rootId, path, created.path);
        } catch (error) {
            fail(error);
        }
    }
}

/** Legt eine leere Datei an und öffnet sie gleich im Editor, wenn es Text ist. */
async function newFile() {
    const tab = activeTab();
    const { rootId, path } = tab;
    const name = await askName(t('NewFile'), {
        value: t('NewFileName'), icon: 'file-plus', label: t('Create'),
        extensions: ['.txt', '.md', '.json', '.xml', '.yml', '.csv', '.log', '.sh']
    });

    if (!name) {
        return;
    }

    try {
        const created = await api.createFile(rootId, path, name);
        const entry = await reloadAndSelect(tab, rootId, path, created.path);

        if (entry?.preview === 'text' && permissions(tab).canDownload) {
            preview(entry, true);
        }
    } catch (error) {
        fail(error);
    }
}

async function renameEntry(entry) {
    const tab = activeTab();
    const { rootId, path } = tab;
    const name = await askName(t('Rename'), { value: entry.name });

    if (name && name !== entry.name) {
        try {
            const renamed = await api.rename(rootId, entry.path, name);
            await reloadAndSelect(tab, rootId, path, renamed.path);
        } catch (error) {
            fail(error);
        }
    }
}

/** Startet einen Job und zeigt seinen Fortschritt; `done` läuft, wenn er zu Ende ist. */
async function run(start, done) {
    try {
        trackJob(await start(), done);
        return true;
    } catch (error) {
        fail(error);
        return false;
    }
}

const paths = entries => entries.map(entry => entry.path);
const parentOf = path => path.split('/').slice(0, -1).join('/');

async function deleteSelected() {
    const tab = activeTab();
    const { rootId } = tab;
    const entries = selectedEntries(tab);
    const question = entries.length === 1 ? t('DeleteQuestionOne', entries[0]?.name) : t('DeleteQuestionMany', entries.length);

    if (entries.length > 0 && permissions(tab).canDelete && await askConfirm(t('Delete'), question, t('Delete'), true)) {
        await run(() => api.remove(rootId, paths(entries)));
    }
}

function setClipboard(move) {
    const tab = activeTab();
    const entries = selectedEntries(tab);
    const access = permissions(tab);

    if (entries.length === 0 || !(move ? access.canDelete : access.canRead)) {
        return;
    }

    state.clipboard = { rootId: tab.rootId, paths: paths(entries), move };
    flash(t(move ? 'CutDone' : 'CopyDone', entries.length));
    tab.selection.clear();
    renderListing();
    selectionChanged();
}

async function paste() {
    const tab = activeTab();
    const { clipboard } = state;

    if (!clipboard || !permissions(tab).canWrite) {
        return;
    }

    // In einem anderen Speicherort gelten andere Rechte: dorthin geht nur, was man auch herunterladen darf.
    if (clipboard.rootId !== tab.rootId && !rootOf(clipboard.rootId)?.permissions.canDownload) {
        flash(errorText('access_denied'), true);
        return;
    }

    // In denselben Ordner verschoben, bekäme jeder Eintrag nur einen neuen Namen: dann ist das Ausschneiden zurückgenommen.
    if (clipboard.move && clipboard.rootId === tab.rootId && clipboard.paths.every(path => parentOf(path) === tab.path)) {
        state.clipboard = null;
        renderListing();
        renderBar();
        return;
    }

    // Der Ordner, aus dem verschoben wird, ist meist nicht mehr offen: im Baum links muss er trotzdem stimmen.
    const refreshSource = () => clipboard.move && refreshBranch(clipboard.rootId, parentOf(clipboard.paths[0]));

    if (await run(() => api.transfer(clipboard.rootId, clipboard.paths, tab.rootId, tab.path, clipboard.move, false), refreshSource) && clipboard.move) {
        state.clipboard = null;
        renderBar();
    }
}

async function compressSelected() {
    const tab = activeTab();
    const { rootId, path } = tab;
    const entries = selectedEntries(tab);
    const suggestion = entries.length === 1 ? entries[0].name.replace(/(?<=.)\.[^.]+$/, '') : tabTitle(tab);
    const name = await askName(t('Compress'), { value: `${suggestion}.zip`, icon: 'file-archive', label: t('CompressShort') });

    if (name) {
        await run(() => api.compress(rootId, paths(entries), path, name));
    }
}

const extractEntry = entry => run(() => api.extract(activeTab().rootId, entry.path, activeTab().path));

/** Eine einzelne Datei so, wie sie ist; alles andere als ZIP. */
function downloadSelected() {
    const tab = activeTab();
    const entries = selectedEntries(tab);

    if (entries.length === 1 && !entries[0].isDirectory) {
        downloadFile(tab.rootId, entries[0].path);
    } else if (entries.length > 0) {
        downloadZip(tab.rootId, paths(entries));
    }
}

function chooseUpload(folder) {
    const { rootId, path } = activeTab();
    const input = el('input', { type: 'file', multiple: true, webkitdirectory: folder });

    input.addEventListener('change', () => {
        const { files, folders } = fromInput(input.files);
        uploadFiles(files, folders, rootId, path);
    });

    input.click();
}

async function copyPath(entry) {
    const tab = activeTab();
    const value = fullPath(tab.rootId, entry ? entry.path : tab.path);

    try {
        await navigator.clipboard.writeText(value);
        flash(t('Copied'));
    } catch {
        // Ohne https gibt es keine Zwischenablage: dann steht der Pfad zum Kopieren im Dialog.
        window.MatUi.prompt(t('Path'), { title: t('CopyPath'), value });
    }
}

document.addEventListener('click', event => {
    const item = event.target.closest('[data-mf-new]');

    if (item) {
        ({ upload: () => chooseUpload(false), 'upload-folder': () => chooseUpload(true), folder: newFolder, file: newFile })[item.dataset.mfNew]();
    }
});

// ---------------------------------------------------------------- Kontextmenüs

function entryMenu(entry) {
    const tab = activeTab();
    const access = permissions(tab);
    const several = selectedEntries(tab).length > 1;
    const canPreview = !entry.isDirectory && entry.preview && entry.preview !== 'none';

    return [
        ...(several ? [] : entry.isDirectory ? [
            { label: t('Open'), icon: 'folder-open', keys: 'Enter', action: () => openEntry(entry) },
            { label: t('OpenInNewTab'), icon: 'plus', action: () => openTab(tab.rootId, entry.path) }
        ] : [
            canPreview ? { label: t('Preview'), icon: 'eye', keys: 'Enter', disabled: !access.canDownload, action: () => preview(entry, false) } : null,
            entry.preview === 'text' ? { label: t('Edit'), icon: 'edit', disabled: !access.canDownload || !access.canWrite, action: () => preview(entry, true) } : null
        ]),
        { label: several || entry.isDirectory ? t('DownloadZip') : t('Download'), icon: 'download', disabled: !access.canDownload, action: downloadSelected },
        '-',
        { label: t('Cut'), icon: 'cut', keys: `${controlKey}+X`, disabled: !access.canDelete, action: () => setClipboard(true) },
        { label: t('Copy'), icon: 'copy', keys: `${controlKey}+C`, disabled: !access.canRead, action: () => setClipboard(false) },
        state.clipboard ? { label: t('Paste'), icon: 'paste', keys: `${controlKey}+V`, disabled: !access.canWrite, action: paste } : null,
        '-',
        several ? null : { label: t('Rename'), icon: 'edit', keys: 'F2', disabled: !access.canWrite, action: () => renameEntry(entry) },
        { label: t('Compress'), icon: 'file-archive', disabled: !access.canWrite, action: compressSelected },
        !several && !entry.isDirectory && /\.zip$/i.test(entry.name) ? { label: t('Extract'), icon: 'archive', disabled: !access.canWrite, action: () => extractEntry(entry) } : null,
        !several && entry.isDirectory ? { label: t('AddBookmark'), icon: 'star', action: () => addBookmark(tab.rootId, entry.path, entry.name) } : null,
        several ? null : { label: t('CopyPath'), icon: 'clipboard', action: () => copyPath(entry) },
        // Am Handy weicht der Knopf dafür den Befehlen der Auswahl.
        detailsVisible() ? null : { label: t('Details'), icon: 'panel-right', action: toggleDetails },
        several ? null : { label: t('Properties'), icon: 'info', action: () => showProperties(tab, entry) },
        '-',
        { label: t('Delete'), icon: 'trash', danger: true, keys: t('Keys.Delete'), disabled: !access.canDelete, action: deleteSelected }
    ];
}

function folderMenu() {
    const tab = activeTab();
    const access = permissions(tab);

    return [
        { label: t('UploadFiles'), icon: 'upload', disabled: !access.canUpload, action: () => chooseUpload(false) },
        { label: t('UploadFolder'), icon: 'folder-upload', disabled: !canUploadFolder(access), action: () => chooseUpload(true) },
        { label: t('NewFolder'), icon: 'folder-plus', disabled: !access.canWrite, action: newFolder },
        { label: t('NewFile'), icon: 'file-plus', disabled: !access.canWrite, action: newFile },
        '-',
        { label: t('Paste'), icon: 'paste', keys: `${controlKey}+V`, disabled: !state.clipboard || !access.canWrite, action: paste },
        { label: allSelected() ? t('ClearSelection') : t('SelectAll'), icon: 'list-checks', keys: `${controlKey}+A`, action: toggleSelectAll },
        { label: t('Refresh'), icon: 'refresh', keys: 'F5', action: reload },
        '-',
        { label: t('AddBookmark'), icon: 'star', action: () => addBookmark(tab.rootId, tab.path, tabTitle(tab)) },
        { label: t('CopyPath'), icon: 'clipboard', action: () => copyPath(null) },
        { label: t('Properties'), icon: 'info', action: () => showProperties(tab, null) }
    ];
}

// ---------------------------------------------------------------- Maus und Finger

const isTouch = event => event.pointerType === 'touch';

/** Der Ordner ist da und lässt sich bedienen; Suche und Übersicht bringen ihre eigenen Knöpfe mit. */
const hasListing = () => isFolderTab(activeTab()) && !activeTab().error && activeTab().loaded;

let pointer = 'mouse';
let pressTimer = null;
let pressed = false;

page.content?.addEventListener('pointerdown', event => {
    pointer = event.pointerType;
    pressed = false;
    clearTimeout(pressTimer);

    const row = event.target.closest('.mf-row');

    // Langes Drücken beginnt auf dem Handy die Auswahl.
    if (isTouch(event) && row && hasListing() && !event.target.closest('button, label')) {
        pressTimer = setTimeout(() => {
            pressed = true;
            navigator.vibrate?.(10);

            // Was vom Anlegen oder Umbenennen noch gewählt ist, zählt nicht mit.
            if (!activeTab().selecting) {
                activeTab().selection.clear();
            }

            startSelecting(row.dataset.path);
        }, 450);
    }
});

['pointerup', 'pointercancel', 'pointermove', 'scroll'].forEach(name => page.content?.addEventListener(name, event => {
    if (name !== 'pointermove' || Math.abs(event.movementX) + Math.abs(event.movementY) > 6) {
        clearTimeout(pressTimer);
    }
}, { passive: true }));

// Woher das Kontextmenü kommt, sieht man seinem Ereignis nicht in jedem Browser an.
document.addEventListener('keydown', () => { pointer = 'keyboard'; }, true);

/** Liegt der Zeiger auf der Bildlaufleiste? Sie gehört zum Inhalt und meldet sich wie eine freie Stelle. */
function onScrollbar(event) {
    const { left, top } = page.content.getBoundingClientRect();
    return event.target === page.content
        && (event.clientX - left >= page.content.clientWidth || event.clientY - top >= page.content.clientHeight);
}

page.content?.addEventListener('mousedown', event => {
    // Kopfzeile, Kästchen und Knöpfe behandeln ihren Klick selbst.
    if (pointer === 'touch' || !hasListing() || event.target.closest('thead, label, button, a') || onScrollbar(event)) {
        return;
    }

    const row = event.target.closest('.mf-row');
    // Auf dem Mac ist Strg+Klick der Rechtsklick; dazunehmen geht dort mit ⌘.
    const left = event.button === 0 && !(isMac && event.ctrlKey);
    const add = isMac ? event.metaKey : event.ctrlKey;

    if (!row) {
        if (left) {
            if (!add && !event.shiftKey) {
                clearSelection();
            }

            startRubberBand(event);
        }

        return;
    }

    const { path } = row.dataset;

    if (left && event.shiftKey) {
        event.preventDefault();
        page.content.focus({ preventScroll: true });
        selectRange(path);
    } else if (left && add) {
        toggleSelection(path);
    } else if (event.button !== 1 && !activeTab().selection.has(path)) {
        selectOnly(path);
    }
});

page.content?.addEventListener('click', event => {
    const row = event.target.closest('.mf-row');
    const entry = row && hasListing() && entryAt(row.dataset.path);

    if (!entry) {
        return;
    }

    if (event.target.closest('[data-entry-menu]')) {
        if (!activeTab().selection.has(entry.path)) {
            selectOnly(entry.path);
        }

        // Die Auswahl hat die Zeile nicht neu gebaut - der Knopf steht noch da.
        openMenuAt(event.target.closest('[data-entry-menu]'), entryMenu(entry));
        return;
    }

    if (event.target.closest('label, button') || pressed) {
        return;
    }

    if (pointer === 'touch') {
        if (activeTab().selecting) {
            toggleSelection(entry.path);
        } else {
            openEntry(entry);
        }
    } else if (!event.ctrlKey && !event.metaKey && !event.shiftKey && activeTab().selection.size > 1) {
        selectOnly(entry.path);
    }
});

page.content?.addEventListener('change', event => {
    if (event.target.matches('[data-select-all]')) {
        toggleSelectAll();
    } else if (event.target.matches('.mf-check input')) {
        startSelecting(event.target.closest('.mf-row').dataset.path);
    }
});

page.content?.addEventListener('dblclick', event => {
    const row = event.target.closest('.mf-row');

    if (row && pointer !== 'touch' && hasListing() && !event.target.closest('label, button')) {
        const entry = entryAt(row.dataset.path);

        if (entry) {
            openEntry(entry);
        }
    }
});

page.content?.addEventListener('contextmenu', event => {
    if (!hasListing()) {
        return;
    }

    event.preventDefault();

    // Der lange Druck hat schon ausgewählt; ein Menü obendrauf wäre zu viel.
    if (pointer === 'touch') {
        return;
    }

    // Die Menütaste meldet sich bei der Liste oder irgendwo in ihrer Mitte: gemeint ist die gewählte Zeile.
    // Der Fokus kann noch im Kästchen einer anderen stehen, er zählt nur ohne Auswahl.
    const byKey = pointer === 'keyboard' && event.button !== 2;
    const row = byKey ? selectedRow() ?? document.activeElement.closest('.mf-row') : event.target.closest('.mf-row');
    const entry = row && entryAt(row.dataset.path);

    if (entry && !activeTab().selection.has(entry.path)) {
        selectOnly(entry.path);
    }

    if (entry && byKey) {
        openMenuAt(row.querySelector('.mf-name') ?? row, entryMenu(entry));
    } else {
        openMenu(event.clientX, event.clientY, entry ? entryMenu(entry) : folderMenu());
    }
});

/** Die Zeile, bei der die Auswahl steht; sonst die erste gewählte, die gezeichnet ist. */
function selectedRow() {
    const row = rowOf(activeTab().anchor ?? '');
    return row?.classList.contains('is-selected') ? row : page.content.querySelector('.mf-row.is-selected');
}

/** Rahmenauswahl mit gedrückter Maustaste; mit Strg oder Umschalt kommt sie zur Auswahl dazu. */
function startRubberBand(start) {
    const tab = activeTab();
    const kept = new Set(tab.selection);
    const box = page.content;
    const originX = start.clientX + box.scrollLeft;
    const originY = start.clientY + box.scrollTop;
    let band = null;

    const move = event => {
        const x = event.clientX + box.scrollLeft;
        const y = event.clientY + box.scrollTop;

        if (!band) {
            if (Math.abs(x - originX) + Math.abs(y - originY) < 6) {
                return;
            }

            band = el('div', { class: 'mf-band' });
            box.append(band);
        }

        const bounds = box.getBoundingClientRect();
        const left = Math.min(originX, x);
        const top = Math.min(originY, y);
        const width = Math.abs(x - originX);
        const height = Math.abs(y - originY);

        Object.assign(band.style, {
            left: `${left - bounds.left}px`, top: `${top - bounds.top}px`, width: `${width}px`, height: `${height}px`
        });

        const screenLeft = left - box.scrollLeft;
        const screenTop = top - box.scrollTop;
        const hits = [...box.querySelectorAll('.mf-row')].filter(row => {
            const rect = row.getBoundingClientRect();
            return rect.right > screenLeft && rect.left < screenLeft + width && rect.bottom > screenTop && rect.top < screenTop + height;
        });

        tab.selection = new Set([...kept, ...hits.map(row => row.dataset.path)]);
        selectionChanged();
    };

    const stop = () => {
        band?.remove();
        document.removeEventListener('mousemove', move);
        document.removeEventListener('mouseup', stop);
    };

    document.addEventListener('mousemove', move);
    document.addEventListener('mouseup', stop);
}

// ---------------------------------------------------------------- Dateien hineinziehen

let dragDepth = 0;

const showDrop = visible => {
    const allowed = visible && hasListing() && permissions().canUpload;
    page.files.classList.toggle('is-dropping', !!allowed);
};

const hasFiles = event => event.dataTransfer?.types.includes('Files');

page.files?.setAttribute('data-drop-text', t('DropHere'));

page.files?.addEventListener('dragenter', event => {
    if (hasFiles(event)) {
        event.preventDefault();
        dragDepth++;
        showDrop(true);
    }
});

page.files?.addEventListener('dragleave', () => {
    dragDepth = Math.max(0, dragDepth - 1);

    if (dragDepth === 0) {
        showDrop(false);
    }
});

// Daneben gelassene Dateien soll der Browser nicht statt der Seite öffnen.
document.addEventListener('dragover', event => {
    if (hasFiles(event)) {
        event.preventDefault();
        event.dataTransfer.dropEffect = page.files?.contains(event.target) && permissions().canUpload ? 'copy' : 'none';
    }
});

document.addEventListener('drop', async event => {
    if (!hasFiles(event)) {
        return;
    }

    event.preventDefault();
    dragDepth = 0;
    showDrop(false);

    if (!page.files?.contains(event.target) || !hasListing()) {
        return;
    }

    const tab = activeTab();
    const { rootId, path } = tab;
    const access = permissions(tab);

    if (!access.canUpload) {
        flash(t('ErrorAccessDenied'), true);
        return;
    }

    const { files, folders, failed } = await fromDrop(event.dataTransfer);

    if (folders.length > 0 && !canUploadFolder(access)) {
        flash(t('ErrorAccessDenied'), true);
        return;
    }

    if (failed > 0) {
        flash(t('DropUnreadable', failed), true);
    }

    uploadFiles(files, folders, rootId, path);
});

// ---------------------------------------------------------------- Tasten

/** Wie viele Kacheln stehen in einer Reihe? In der Liste ist es immer eine. */
function columnCount() {
    const tiles = [...page.content.querySelectorAll('.mf-tile')];
    const count = tiles.findIndex(tile => tile.offsetTop !== tiles[0].offsetTop);
    return tiles.length === 0 ? 1 : count < 0 ? tiles.length : count;
}

/** Bewegt die Auswahl um so viele Einträge; mit Umschalt wächst sie. */
function moveSelection(step, extend) {
    const tab = activeTab();
    const entries = usableEntries(tab);

    if (entries.length === 0) {
        return;
    }

    const from = entries.findIndex(entry => entry.path === (extend && tab.cursor || tab.anchor));
    const to = Math.min(entries.length - 1, Math.max(0, from < 0 && step !== Infinity ? 0 : from + step));
    const { path } = entries[to];

    if (extend && tab.anchor) {
        selectRange(path);
    } else {
        selectOnly(path);
    }

    scrollToEntry(path);

    // Ohne den Fokus in der Liste landete die Menütaste beim Browser.
    if (document.activeElement === document.body) {
        page.content.focus({ preventScroll: true });
    }
}

document.addEventListener('keydown', event => {
    const target = event.target instanceof Element ? event.target : document.body;

    if (isPreviewOpen() || document.querySelector('dialog[open]') || target.closest('.mat-menu')) {
        return;
    }

    if (event.key === 'F1') {
        event.preventDefault();
        showShortcuts();
        return;
    }

    const tab = activeTab();
    const typing = target.matches('input:not([type="checkbox"]), textarea, select');

    if (!tab || typing) {
        return;
    }

    const control = event.ctrlKey || event.metaKey;
    const key = event.key.toLowerCase();

    if (control && key === 'f' && !event.shiftKey) {
        event.preventDefault();
        openSearch(isFolderTab(tab) ? tab.filter : '');
        return;
    }

    if (event.key === 'F5' && !control) {
        event.preventDefault();
        reload();
        return;
    }

    // Ab hier gehören die Tasten der Dateiliste - nicht dem Menü, den Tabs oder einem Knopf.
    const inList = target === document.body || !!target.closest('.mf-explorer');

    if (!hasListing() || !inList) {
        return;
    }

    const selected = selectedEntries(tab);
    const access = permissions(tab);
    const single = selected.length === 1 ? selected[0] : null;
    const onButton = target.closest('button, a');
    const grid = state.settings.viewMode === 'grid';
    let action = null;

    if (control && !event.altKey) {
        // Markierter Text auf der Seite wird wie gewohnt kopiert.
        const textSelected = String(window.getSelection()).length > 0;

        action = {
            a: toggleSelectAll,
            c: selected.length > 0 && !textSelected && (() => setClipboard(false)),
            x: selected.length > 0 && (() => setClipboard(true)),
            v: state.clipboard && paste
        }[key];
    } else if (!event.altKey) {
        action = {
            F2: single && access.canWrite && (() => renameEntry(single)),
            Delete: selected.length > 0 && deleteSelected,
            Backspace: canGoUp(tab) && goUp,
            Enter: single && !onButton && (() => openEntry(single)),
            Escape: selected.length > 0 && clearSelection,
            ArrowDown: () => moveSelection(grid ? columnCount() : 1, event.shiftKey),
            ArrowUp: () => moveSelection(grid ? -columnCount() : -1, event.shiftKey),
            ArrowRight: grid && (() => moveSelection(1, event.shiftKey)),
            ArrowLeft: grid && (() => moveSelection(-1, event.shiftKey)),
            Home: () => moveSelection(-Infinity, event.shiftKey),
            End: () => moveSelection(Infinity, event.shiftKey)
        }[event.key];
    }

    if (action) {
        event.preventDefault();
        action();
    }
});

function showShortcuts() {
    const shift = t('Keys.Shift');
    const keys = text => text.split(' + ').flatMap((part, index) => [index > 0 ? ' + ' : null, el('kbd', { text: part })]);

    const sections = [
        [t('Keys.Navigation'), [
            ['Enter', t('Open')], ['↑ ↓', t('Keys.MoveSelection')], [`${shift} + ↑ ↓`, t('Keys.ExtendSelection')],
            [t('Keys.Backspace'), t('Up')], ['F5', t('Refresh')], [`${controlKey} + F`, t('SearchRecursive')]
        ]],
        [t('MenuEdit'), [
            [`${controlKey} + A`, t('SelectAll')], [`${controlKey} + C`, t('Copy')], [`${controlKey} + X`, t('Cut')],
            [`${controlKey} + V`, t('Paste')], ['F2', t('Rename')], [t('Keys.Delete'), t('Delete')]
        ]],
        [t('Keys.Viewing'), [
            ['← →', t('Keys.PreviewNavigate')], [`${controlKey} + S`, t('Save')], ['Tab', t('Keys.Indent')], ['Esc', t('Close')]
        ]]
    ];

    openDialog({
        title: t('Keys.Title'),
        icon: 'keyboard',
        size: 'lg',
        body: el('div', { class: 'mf-keys' }, sections.map(([heading, rows]) => el('section', {},
            el('h3', { text: heading }), factList(rows.map(([combo, label]) => [label, el('span', {}, keys(combo))]), 'mf-keys__list')))),
        buttons: [{ label: t('Close'), value: null, kind: 'primary' }]
    });
}

document.querySelector('[data-mf-shortcuts]')?.addEventListener('click', showShortcuts);

// ---------------------------------------------------------------- Start

/** Breite und Zustand des Menüs aus dem Konto - nur als Anfang, solange dieser Browser nichts Eigenes gemerkt hat. */
function startNav(standardWidth) {
    const { sidebarWidth, showSidebar } = state.settings;

    try {
        if (localStorage.getItem('matfile-nav-w') === null && sidebarWidth !== standardWidth) {
            const width = Math.min(480, Math.max(220, sidebarWidth));
            document.documentElement.style.setProperty('--mat-nav-w', `${width}px`);
            localStorage.setItem('matfile-nav-w', width);
        }

        if (localStorage.getItem('mat-nav:matfile') === null && !showSidebar) {
            window.MatUi.nav.fold(true);
        }
    } catch { /* privates Fenster */ }

    document.documentElement.addEventListener('mat:nav-fold', event => {
        state.settings.showSidebar = !event.detail.folded;
        persistSettings();
    });
}

async function init() {
    const standardWidth = state.settings.sidebarWidth;
    let savedTabs;

    try {
        [state.settings, state.roots, state.bookmarks, savedTabs] = await Promise.all([
            api.settings().then(saved => ({ ...state.settings, ...saved })), api.roots(), api.bookmarks(), api.tabs()
        ]);
    } catch (error) {
        page.content.replaceChildren(emptyState('alert', errorText(error.code)));
        return;
    }

    startNav(standardWidth);
    initSidebar({ open, openTab, showOverview, reloadRoots });
    renderRoots();
    renderBookmarks();
    checkOnline(placeChanged);

    state.tabs = savedTabs.map(saved => createTab('folder', saved.rootId, saved.path, true));

    // Die Adresse nennt einen Ordner: er kommt nach vorn, auch wenn ihn schon ein angehefteter Tab zeigt.
    const address = new URLSearchParams(window.location.search);
    const rootId = Number(address.get('root'));
    const path = address.get('path') || '';
    let active = savedTabs.findIndex(saved => saved.isActive);

    if (rootOf(rootId)) {
        active = state.tabs.findIndex(tab => tab.rootId === rootId && tab.path === path);

        if (active < 0) {
            state.tabs.push(createTab('folder', rootId, path));
            active = state.tabs.length - 1;
        }
    } else if (state.tabs.length === 0) {
        state.tabs.push(state.roots.length === 1 ? createTab('folder', state.roots[0].id) : createTab('overview'));
    }

    onTransfersFinished(contentChanged);

    onWidthChange(() => {
        setOverlay(false);
        renderDetailsPanel();
        renderBar();
    });

    await activate(Math.max(0, active));

    if (activeTab().kind === 'overview') {
        refreshSpaces();
    }
}

if (rights.explore) {
    init();
} else {
    [page.newTab, document.getElementById('mf-new'), document.getElementById('mf-overview')].forEach(button => { button.disabled = true; });
}
