// Herunterladen, ohne die Seite zu verlassen: eine Datei, wie sie ist, oder mehrere Einträge als ZIP.
import { api } from './api.js';
import { t, el, flash } from '../ui.js';

const FRAME_LIFETIME = 60 * 60 * 1000;

let frameNumber = 0;

/**
 * Ein Formular lässt sich nicht als Download kennzeichnen. In einem eigenen unsichtbaren Rahmen fragt der Browser trotzdem nicht,
 * ob man die Seite verlassen will, und eine Fehlerantwort steht nicht anstelle des Explorers da.
 */
function hiddenFrame() {
    const frame = el('iframe', { name: `mf-download-${++frameNumber}`, hidden: true });

    // Eine Datei wird im Rahmen nie zum Dokument. Lädt dort doch eines, ist es ein Fehler - oder in manchen Browsern erst der leere Rahmen.
    frame.addEventListener('load', () => {
        if (frame.contentDocument?.URL !== 'about:blank') {
            frame.remove();
            flash(t('DownloadFailed'), true);
        }
    });

    document.body.append(frame);

    // Wann die Datei da ist, erfährt die Seite nicht. Zu früh entfernt, bräche der Rahmen eine langsame Antwort ab.
    setTimeout(() => frame.remove(), FRAME_LIFETIME);
    return frame;
}

/** Eine Datei: ein Link mit "download" verlässt die Seite nie und geht auch auf dem Handy. */
export function downloadFile(rootId, path) {
    const link = el('a', { href: api.downloadUrl(rootId, path), download: '', hidden: true });
    document.body.append(link);
    link.click();
    link.remove();
}

/** Die Pfade gehen im Rumpf mit: in der Adresse ist schon nach rund 150 Dateien Schluss. */
export function downloadZip(rootId, paths) {
    const form = el('form', { method: 'post', action: '/api/fs/zip', target: hiddenFrame().name, hidden: true },
        el('input', { type: 'hidden', name: 'rootId', value: rootId }));

    paths.forEach(path => form.append(el('input', { type: 'hidden', name: 'path', value: path })));

    document.body.append(form);
    form.submit();
    form.remove();
}
