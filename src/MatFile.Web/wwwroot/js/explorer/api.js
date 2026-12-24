// Zugriff auf die MatFile-API und kleine Formatierungshelfer.
import { t, hasText } from '../ui.js';

async function request(url, options) {
    const response = await fetch(url, {
        credentials: 'same-origin',
        headers: { 'Accept': 'application/json' },
        ...options
    });

    // Sitzung abgelaufen: neu laden, damit die Anmeldung erscheint.
    if (response.status === 401) {
        window.location.reload();
        throw Object.assign(new Error('unauthorized'), { status: 401, code: 'unauthorized' });
    }

    if (!response.ok) {
        let code = 'error';
        try {
            const body = await response.json();
            code = body.error || code;
        } catch (ignored) {
            // Antwort ohne JSON-Körper, z. B. eine Weiterleitung auf die Anmeldung.
        }

        const error = new Error(code);
        error.status = response.status;
        error.code = code;
        throw error;
    }

    return response.status === 204 ? null : response.json();
}

function send(url, method, body) {
    return request(url, {
        method,
        headers: { 'Content-Type': 'application/json', 'Accept': 'application/json' },
        body: JSON.stringify(body)
    });
}

/** Baut eine Abfragezeichenfolge und lässt leere Werte weg. */
function queryString(values) {
    const parts = Object.entries(values || {})
        .filter(([, value]) => value !== null && value !== undefined && value !== '')
        .map(([key, value]) => `${encodeURIComponent(key)}=${encodeURIComponent(value)}`);

    return parts.length === 0 ? '' : '?' + parts.join('&');
}

export const api = {
    roots: () => request('/api/fs/roots'),

    list: (rootId, path) =>
        request(`/api/fs/list?rootId=${encodeURIComponent(rootId)}&path=${encodeURIComponent(path || '')}`),

    status: rootId => request(`/api/fs/status?rootId=${encodeURIComponent(rootId)}`),

    /** Belegung eines Speicherorts - fuer die Uebersicht. */
    space: rootId => request(`/api/fs/space?rootId=${encodeURIComponent(rootId)}`),

    text: (rootId, path) =>
        request(`/api/fs/text?rootId=${encodeURIComponent(rootId)}&path=${encodeURIComponent(path || '')}`),

    saveText: (rootId, path, content, ifModified) =>
        send('/api/fs/text', 'PUT', { rootId, path, content, ifModified }),

    activity: (rootId, path) =>
        request(`/api/fs/activity?rootId=${encodeURIComponent(rootId)}&path=${encodeURIComponent(path || '')}`),

    previewUrl: (rootId, path) =>
        `/api/fs/preview?rootId=${encodeURIComponent(rootId)}&path=${encodeURIComponent(path || '')}`,

    downloadUrl: (rootId, path) =>
        `/api/fs/download?rootId=${encodeURIComponent(rootId)}&path=${encodeURIComponent(path || '')}`,

    settings: () => request('/api/settings'),
    saveSettings: settings => send('/api/settings', 'PUT', settings),

    bookmarks: () => request('/api/bookmarks'),
    addBookmark: (rootId, path, name) => send('/api/bookmarks', 'POST', { rootId, path, name }),
    deleteBookmark: id => request(`/api/bookmarks/${id}`, { method: 'DELETE' }),

    tabs: () => request('/api/tabs'),
    saveTabs: tabs => send('/api/tabs', 'PUT', tabs),

    // --- Dateioperationen ---
    createFolder: (rootId, path, name) => send('/api/fs/folder', 'POST', { rootId, path, name }),
    createFile: (rootId, path, name) => send('/api/fs/file', 'POST', { rootId, path, name }),
    rename: (rootId, path, newName) => send('/api/fs/rename', 'POST', { rootId, path, newName }),
    remove: (rootId, paths) => send('/api/fs/delete', 'POST', { rootId, paths }),

    transfer: (sourceRootId, paths, targetRootId, targetPath, move, overwrite) =>
        send('/api/fs/transfer', 'POST', { sourceRootId, paths, targetRootId, targetPath, move, overwrite }),

    compress: (rootId, paths, targetPath, name) =>
        send('/api/fs/compress', 'POST', { rootId, paths, targetPath, name }),

    extract: (rootId, path, targetPath) => send('/api/fs/extract', 'POST', { rootId, path, targetPath }),

    zipUrl: (rootId, paths) =>
        `/api/fs/zip?rootId=${encodeURIComponent(rootId)}&`
        + paths.map(p => `path=${encodeURIComponent(p)}`).join('&'),

    // --- Upload ---
    uploadBegin: (rootId, path, name, size, overwrite) =>
        send('/api/fs/upload/begin', 'POST', { rootId, path, name, size, overwrite }),

    uploadChunk: (uploadId, offset, blob) => request(
        `/api/fs/upload/chunk?uploadId=${encodeURIComponent(uploadId)}&offset=${offset}`,
        { method: 'POST', body: blob, headers: { 'Content-Type': 'application/octet-stream' } }),

    uploadFinish: uploadId => request(`/api/fs/upload/finish?uploadId=${encodeURIComponent(uploadId)}`, { method: 'POST' }),
    uploadAbort: uploadId => request(`/api/fs/upload/abort?uploadId=${encodeURIComponent(uploadId)}`, { method: 'POST' }),

    permissions: (rootId, path) => request('/api/fs/permissions' + queryString({ rootId, path })),
    savePermissions: (rootId, path, mode) => send('/api/fs/permissions', 'PUT', { rootId, path, mode }),

    // --- Speicherorte (nur mit dem Recht Root-Pfade verwalten) ---
    deleteRoot: id => request(`/api/roots/${id}`, { method: 'DELETE' }),
    testRoot: data => send('/api/roots/test', 'POST', data),

    browseRoot: (data, path) =>
        send(`/api/roots/browse?path=${encodeURIComponent(path || '')}`, 'POST', data),

    // --- Rekursive Suche ---
    startSearch: options => send('/api/search', 'POST', options),

    searchStatus: (id, from) =>
        request(`/api/search/${encodeURIComponent(id)}?from=${from || 0}`),

    cancelSearch: id => request(`/api/search/${encodeURIComponent(id)}/cancel`, { method: 'POST' }),

    // --- Jobs ---
    jobs: () => request('/api/jobs'),
    cancelJob: token => request(`/api/jobs/${encodeURIComponent(token)}/cancel`, { method: 'POST' })
};

/** Der Satz zu einem Fehlercode der API: access_denied -> ErrorAccessDenied. */
export function errorText(code, fallback) {
    const key = 'Error' + String(code || '').replace(/(^|_)(\w)/g, (match, prefix, letter) => letter.toUpperCase());
    return code && hasText(key) ? t(key) : (fallback ?? t('Error'));
}

/** Dateigröße in einer lesbaren Einheit. */
export function formatSize(bytes) {
    if (bytes === null || bytes === undefined) {
        return '';
    }

    if (bytes < 1024) {
        return `${bytes} B`;
    }

    const units = ['KB', 'MB', 'GB', 'TB', 'PB'];
    let value = bytes / 1024;
    let unit = 0;

    while (value >= 1024 && unit < units.length - 1) {
        value /= 1024;
        unit++;
    }

    return `${value.toLocaleString(document.documentElement.lang || undefined, { maximumFractionDigits: value < 10 ? 1 : 0 })} ${units[unit]}`;
}

/** Datum in der Sprache der Oberfläche. */
export function formatDate(value) {
    if (!value) {
        return '';
    }

    const date = new Date(value);
    if (Number.isNaN(date.getTime())) {
        return '';
    }

    // Dieselbe Form wie UiDates.Stamp auf den Verwaltungsseiten: „14.11.2026, 13:47“ und "2026-11-14, 13:47".
    const two = number => String(number).padStart(2, '0');
    const day = document.documentElement.lang === 'de'
        ? `${two(date.getDate())}.${two(date.getMonth() + 1)}.${date.getFullYear()}`
        : `${date.getFullYear()}-${two(date.getMonth() + 1)}-${two(date.getDate())}`;

    return `${day}, ${two(date.getHours())}:${two(date.getMinutes())}`;
}

/** Endung als Typbezeichnung, z. B. "TXT". */
export function fileType(name) {
    const dot = name.lastIndexOf('.');
    return dot > 0 ? name.slice(dot + 1).toUpperCase() : '';
}
