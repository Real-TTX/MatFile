// Rekursive Suche: Lauf starten, Fortschritt nachfragen, abbrechen.
// Die Anzeige liegt im Explorer - jede Suche gehört zu ihrem Tab.
import { api } from './api.js';

const POLL_MS = 400;

/** Frischer Zustand für einen Suchtab. */
export function newSearch(rootId, path) {
    return {
        // Eingaben
        term: '',
        content: false,
        hidden: false,
        scopeRootId: rootId ?? null,
        scopePath: path || '',

        // Lauf
        id: null,
        state: 'idle',
        percent: 0,
        folders: 0,
        files: 0,
        current: '',
        total: 0,
        truncated: false,
        error: null,
        hits: [],
        received: 0,
        timer: null,

        // Womit der Lauf begann - das Formular kann inzwischen etwas anderes sagen.
        runRootId: null,
        runTerm: '',
        // Nummer des Laufs: Antworten eines früheren zählen nicht mehr.
        run: 0
    };
}

export function isRunning(search) {
    return search.state === 'running';
}

/** Startet die Suche neu. Jede Änderung meldet sich über onUpdate. */
export async function startSearch(search, onUpdate) {
    stopPolling(search);

    if (search.id) {
        api.cancelSearch(search.id).catch(() => { });
    }

    const { run } = search;

    Object.assign(search, {
        id: null, state: 'running', percent: 0, folders: 0, files: 0,
        current: '', total: 0, truncated: false, error: null, hits: [], received: 0,
        runRootId: search.scopeRootId, runTerm: search.term.trim()
    });

    onUpdate();

    try {
        const started = await api.startSearch({
            rootId: search.scopeRootId,
            path: search.scopePath,
            query: search.term,
            content: search.content,
            includeHidden: search.hidden
        });

        // Inzwischen neu gestartet oder geschlossen: diesen Lauf braucht niemand mehr.
        if (search.run !== run) {
            api.cancelSearch(started.searchId).catch(() => { });
            return;
        }

        search.id = started.searchId;
    } catch (error) {
        fail(search, run, error, onUpdate);
        return;
    }

    await poll(search, run, onUpdate);
}

function fail(search, run, error, onUpdate) {
    if (search.run === run) {
        search.state = 'failed';
        search.error = error && error.code;
        onUpdate();
    }
}

/** Fragt den Stand ab. Die nächste Frage geht erst nach der Antwort hinaus, sonst kämen Treffer doppelt. */
async function poll(search, run, onUpdate) {
    let snapshot;

    try {
        snapshot = await api.searchStatus(search.id, search.received);
    } catch (error) {
        fail(search, run, error, onUpdate);
        return;
    }

    if (search.run !== run) {
        return;
    }

    // Treffer kommen stückweise nach, damit lange Läufe früh etwas zeigen.
    snapshot.hits.forEach(hit => search.hits.push(hit));
    search.received += snapshot.hits.length;

    search.percent = snapshot.percent;
    search.folders = snapshot.folders;
    search.files = snapshot.files;
    search.current = snapshot.current;
    search.total = snapshot.total;
    search.truncated = snapshot.truncated;
    search.state = snapshot.state;
    search.error = snapshot.error;

    if (snapshot.state === 'running') {
        search.timer = setTimeout(() => poll(search, run, onUpdate), POLL_MS);
    }

    onUpdate();
}

/** Bricht den Lauf auf der Gegenseite ab; der Zustand kommt über die Abfrage nach. */
export function cancelSearch(search) {
    if (search.id) {
        api.cancelSearch(search.id).catch(() => { });
    }
}

/** Beendet das Nachfragen; eine Antwort, die noch unterwegs ist, gilt nicht mehr. */
function stopPolling(search) {
    clearTimeout(search.timer);
    search.timer = null;
    search.run++;
}

/** Tab wird geschlossen: nicht weiter fragen und die Gegenseite entlasten. */
export function disposeSearch(search) {
    stopPolling(search);
    cancelSearch(search);
}
