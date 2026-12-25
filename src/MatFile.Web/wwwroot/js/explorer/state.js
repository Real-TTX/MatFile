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
        // Bis hierher reicht eine mit Umschalt erweiterte Auswahl.
        cursor: null,
        // Am Handy: Antippen wählt aus, statt zu öffnen.
        selecting: false,
        filter: '',
        scroll: 0,
        history: [],
        historyIndex: -1,
        // Nummer der letzten Anfrage; eine Antwort mit einer älteren gilt nicht mehr.
        request: 0,
        loaded: false,
        loading: false,
        // Lädt einen anderen Ordner als den, der gerade dasteht.
        leaving: false,
        // Seit dem letzten Laden hat sich auf den Speicherorten etwas geändert.
        stale: false,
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

/** Prüft je Eintrag, ob ihn der Filter und die Einstellung für versteckte Dateien zeigen. */
function visibleIn(tab) {
    const needle = tab.filter.toLowerCase();
    return entry => (state.settings.showHidden || !entry.isHidden) && (!needle || entry.name.toLowerCase().includes(needle));
}

/** Die Einträge des Tabs, wie sie zu sehen sind: gefiltert und sortiert, Ordner zuerst. */
export function visibleEntries(tab) {
    const direction = state.settings.sortDir === 'desc' ? -1 : 1;
    const key = state.settings.sortKey;

    return tab.entries
        .filter(visibleIn(tab))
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

/** Davon die, mit denen man etwas tun kann. Der Pfad der anderen (ein Backslash im Namen) führt zu einer fremden Datei. */
export const usableEntries = tab => visibleEntries(tab).filter(entry => !entry.isUnusable);

/** Die gewählten Einträge, die man auch sieht: was gerade ausgeblendet ist, soll niemand mitlöschen. */
export function selectedEntries(tab = activeTab()) {
    if (!isFolderTab(tab)) {
        return [];
    }

    const isVisible = visibleIn(tab);
    return tab.entries.filter(entry => tab.selection.has(entry.path) && !entry.isUnusable && isVisible(entry));
}
