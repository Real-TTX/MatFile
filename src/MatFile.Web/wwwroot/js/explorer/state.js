// Zustand des Explorers: Speicherorte, Favoriten, Einstellungen und Tabs.
import { t } from '../ui.js';

export const rights = JSON.parse(document.getElementById('mf-rights')?.textContent || '{}');

export const state = {
    roots: [],
    bookmarks: [],
    settings: {
        viewMode: 'list', sortKey: 'name', sortDir: 'asc',
        showHidden: false, showDetails: false, showSidebar: true, sidebarWidth: 260, sidebarTree: false
    },
    // Belegung je Speicherort: undefined = noch nicht gefragt, null = keine Auskunft.
    space: {},
    // Erreichbarkeit je Speicherort: undefined = noch nicht bekannt.
    online: {},
    tabs: [],
    active: 0,
    clipboard: null
};

export const activeTab = () => state.tabs[state.active];

/** Zeigt der Tab einen Ordner - oder die Übersicht beziehungsweise eine Suche? */
export const isFolderTab = tab => !!tab && tab.kind === 'folder';

let tabNumber = 0;

export function createTab(kind, rootId, path, pinned) {
    return {
        id: ++tabNumber,
        kind,
        search: null,
        rootId: rootId ?? null,
        rootName: '',
        path: path || '',
        parentPath: null,
        pinned: !!pinned,
        entries: [],
        permissions: null,
        selection: new Set(),
        anchor: null,
        filter: '',
        history: [],
        historyIndex: -1,
        loaded: false,
        loading: false,
        error: null
    };
}

export const rootOf = rootId => state.roots.find(root => root.id === rootId);

export const rootName = rootId => rootOf(rootId)?.name || '';

/** Rechte am Speicherort des Tabs; ohne geladenen Ordner gibt es keine. */
export const permissions = (tab = activeTab()) => (isFolderTab(tab) && tab.permissions) || {};

export function tabTitle(tab) {
    if (tab.kind === 'overview') {
        return t('AllLocations');
    }

    if (tab.kind === 'search') {
        return tab.search.term ? `${t('SearchTab')}: ${tab.search.term}` : t('SearchTab');
    }

    return tab.path ? tab.path.split('/').pop() : tab.rootName || rootName(tab.rootId) || '/';
}

/** Speicherort und Pfad in einem Stück, so wie man ihn liest. */
export const fullPath = (rootId, path) => `${rootName(rootId)}/${path || ''}`.replace(/\/+$/, '');

const collator = new Intl.Collator(document.documentElement.lang || undefined, { numeric: true, sensitivity: 'base' });

/** Die Einträge des Tabs, wie sie zu sehen sind: gefiltert und sortiert, Ordner zuerst. */
export function visibleEntries(tab) {
    const needle = tab.filter.toLowerCase();
    const direction = state.settings.sortDir === 'desc' ? -1 : 1;
    const key = state.settings.sortKey;

    return tab.entries
        .filter(entry => (state.settings.showHidden || !entry.isHidden) && (!needle || entry.name.toLowerCase().includes(needle)))
        .sort((a, b) => {
            if (a.isDirectory !== b.isDirectory) {
                return a.isDirectory ? -1 : 1;
            }

            const byName = collator.compare(a.name, b.name);
            const result = key === 'size' ? a.size - b.size || byName
                : key === 'modified' ? new Date(a.modified) - new Date(b.modified) || byName
                    : byName;

            return result * direction;
        });
}

export function selectedEntries(tab = activeTab()) {
    return isFolderTab(tab) ? tab.entries.filter(entry => tab.selection.has(entry.path)) : [];
}
