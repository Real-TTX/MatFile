// Startet Playwrights Headless-Shell (nie Edge oder Chrome), meldet sich an, oeffnet den Explorer und meldet
// Konsolenfehler plus einen Screenshot. Ohne npm-Abhaengigkeiten (CDP ueber WebSocket).
import { spawn } from 'node:child_process';
import { writeFileSync, mkdtempSync, existsSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const BASE = process.argv[2] || 'http://localhost:2222';
const USER = process.argv[3] || 'admin';
const PASS = process.argv[4] || 'MatFile-Test-2026';
const OUT = process.argv[5] || 'explorer.png';
const PORT = 9333;

const EDGE = __headlessShell();

const profile = mkdtempSync(join(tmpdir(), 'mfedge-'));

const edge = spawn(EDGE, [
    '--headless=new',
    `--remote-debugging-port=${PORT}`,
    `--user-data-dir=${profile}`,
    '--window-size=1440,900',
    '--no-first-run',
    '--no-default-browser-check',
    '--disable-gpu',
    'about:blank'
], { stdio: 'ignore' });

const sleep = ms => new Promise(r => setTimeout(r, ms));

async function targets() {
    for (let i = 0; i < 40; i++) {
        try {
            const response = await fetch(`http://127.0.0.1:${PORT}/json/list`);
            const list = await response.json();
            const page = list.find(t => t.type === 'page');
            if (page) return page;
        } catch { /* Browser startet noch */ }
        await sleep(250);
    }
    throw new Error('Der Browser hat den Debug-Port nicht geoeffnet');
}

const page = await targets();
const socket = new WebSocket(page.webSocketDebuggerUrl);
await new Promise(resolve => socket.addEventListener('open', resolve));

let nextId = 1;
const pending = new Map();
const consoleErrors = [];
const failedRequests = [];
const scriptErrors = [];
let loads = 0;

socket.addEventListener('message', event => {
    const data = JSON.parse(event.data);

    if (data.id && pending.has(data.id)) {
        pending.get(data.id)(data.result);
        pending.delete(data.id);
        return;
    }

    if (data.method === 'Runtime.consoleAPICalled' && data.params.type === 'error') {
        consoleErrors.push(data.params.args.map(a => a.value || a.description || '').join(' '));
    }
    if (data.method === 'Runtime.exceptionThrown') {
        consoleErrors.push(data.params.exceptionDetails.exception?.description
            || data.params.exceptionDetails.text);
    }
    if (data.method === 'Network.responseReceived' && data.params.response.status >= 400) {
        failedRequests.push(`${data.params.response.status} ${data.params.response.url}`);
    }
    if (data.method === 'Page.loadEventFired') {
        loads++;
    }
});

function send(method, params = {}) {
    const id = nextId++;
    socket.send(JSON.stringify({ id, method, params }));
    return new Promise(resolve => pending.set(id, resolve));
}

async function evaluate(expression) {
    const result = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });

    // Fiel ein Schnipsel auf die Nase, lieferte der Schritt früher einfach nichts
    // und der Check galt trotzdem als grün. Das wird jetzt gezählt.
    if (result.exceptionDetails) {
        scriptErrors.push(result.exceptionDetails.exception?.description
            || result.exceptionDetails.text);
    }

    return result.result?.value;
}

async function navigate(url) {
    const before = loads;
    await send('Page.navigate', { url });
    for (let i = 0; i < 60 && loads === before; i++) {
        await sleep(150);
    }
    await sleep(400);
}

await send('Page.enable');
await send('Runtime.enable');
await send('Network.enable');

await navigate(`${BASE}/Login`);
await evaluate(`
    document.querySelector('#Input_Username').value = ${JSON.stringify(USER)};
    document.querySelector('#Input_Password').value = ${JSON.stringify(PASS)};
    document.querySelector('form.mf-form').submit();
    true;
`);
// Warten, bis die Anmeldung wirklich durch ist: eine feste Wartezeit hat die
// Navigation danach gelegentlich abgebrochen - dann stand eine Fehlerseite da,
// auf der jeder folgende Schritt ins Leere lief.
for (let i = 0; i < 40; i++) {
    if (await evaluate('location.pathname') === '/') break;
    await sleep(250);
}

// Der Explorer muss auch gezeichnet haben - ein abgebrochener Modulaufruf
// hinterliess sonst eine leere Seite ohne jeden Fehler im Protokoll.
let bereit = false;

for (let versuch = 0; versuch < 3 && !bereit; versuch++) {
    await navigate(`${BASE}/`);

    for (let i = 0; i < 40 && !bereit; i++) {
        bereit = await evaluate("document.querySelectorAll('.mfx-row').length > 0"
            + " || document.querySelectorAll('#mfx-roots li').length > 0");
        if (!bereit) await sleep(250);
    }
}

if (!bereit) {
    scriptErrors.push('Der Explorer hat nichts gezeichnet.');
}

const report = await evaluate(`(() => {
    const rows = [...document.querySelectorAll('.mfx-row .mfx-name')].map(e => e.textContent);
    return {
        url: location.pathname,
        roots: [...document.querySelectorAll('#mfx-roots .mfx-side-label')].map(e => e.textContent),
        tabs: [...document.querySelectorAll('.mfx-tab .mfx-tab-title')].map(e => e.textContent),
        crumbs: [...document.querySelectorAll('.mfx-crumb:not(.mfx-crumb-overview)')].map(e => e.textContent),
        rows,
        status: document.querySelector('#mfx-status')?.textContent?.trim(),
        message: document.querySelector('.mfx-message')?.textContent?.trim() || null
    };
})()`);

// Ordner oeffnen (Doppelklick auf die erste Zeile)
await evaluate(`(() => {
    const row = document.querySelector('.mfx-row');
    row.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    row.dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    return true;
})()`);
await sleep(900);

const afterOpen = await evaluate(`(() => ({
    crumbs: [...document.querySelectorAll('.mfx-crumb:not(.mfx-crumb-overview)')].map(e => e.textContent),
    rows: [...document.querySelectorAll('.mfx-row .mfx-name')].map(e => e.textContent),
    status: document.querySelector('#mfx-status')?.textContent?.trim()
}))()`);

// Zurueck nach oben, damit fuer das Kontextmenue Zeilen da sind
await evaluate(`document.querySelector('#mfx-up').click(); true;`);
await sleep(900);

// Auswahl und Kontextmenue
await evaluate(`(() => {
    const row = document.querySelector('.mfx-row');
    if (!row) return false;
    row.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, button: 0 }));
    row.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, clientX: 320, clientY: 260 }));
    return true;
})()`);
await sleep(400);

// Ist der geöffnete Ordner leer, fehlt allen folgenden Schritten die Grundlage -
// dann wieder eine Ebene höher, wo Einträge stehen.
if (afterOpen.rows.length === 0) {
    await evaluate("document.querySelector('#mfx-up').click(); true;");
    await sleep(1000);
}

const menu = await evaluate(`(() => ({
    open: !document.querySelector('#mfx-menu').hidden,
    items: [...document.querySelectorAll('#mfx-menu .mfx-menu-item span')].map(e => e.textContent),
    selected: document.querySelectorAll('.mfx-row.is-selected').length
}))()`);

// Ordner ueber die Oberflaeche anlegen und wieder loeschen
await evaluate(`document.body.click(); document.querySelector('#mfx-newfolder').click(); true;`);
await sleep(500);

const folderName = 'UI-Check-Ordner';
const dialog = await evaluate(`(() => {
    const box = document.querySelector('dialog[open]');
    if (!box) return null;
    const input = box.querySelector('input[type=text]');
    input.value = ${JSON.stringify(folderName)};
    box.querySelector('.mf-btn-primary').click();
    return true;
})()`);
await sleep(1200);

const created = await evaluate(`[...document.querySelectorAll('.mfx-row .mfx-name')].map(e => e.textContent)`);

// Wieder aufraeumen: Zeile auswaehlen, Entf, bestaetigen
await evaluate(`(() => {
    const row = [...document.querySelectorAll('.mfx-row')]
        .find(r => r.querySelector('.mfx-name')?.textContent === ${JSON.stringify(folderName)});
    if (!row) return false;
    row.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, button: 0 }));
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Delete', bubbles: true }));
    return true;
})()`);
await sleep(500);

await evaluate(`(() => {
    const box = document.querySelector('dialog[open]');
    if (!box) return false;
    box.querySelector('.mf-btn-danger').click();
    return true;
})()`);
await sleep(2500);

const afterDelete = await evaluate(`[...document.querySelectorAll('.mfx-row .mfx-name')].map(e => e.textContent)`);
const operations = {
    dialogOpened: dialog === true,
    createdFolder: created.includes(folderName),
    deletedFolder: !afterDelete.includes(folderName),
    entries: afterDelete
};

// Zurueck auf die oberste Ebene des Roots
await evaluate(`document.querySelector('.mfx-crumb:not(.mfx-crumb-overview)').click(); true;`);
await sleep(900);

// Detailbereich einblenden (der Zustand kommt aus den gespeicherten Einstellungen)
await evaluate(`(() => {
    const toggle = document.querySelector('#mfx-details-toggle');
    if (toggle.getAttribute('aria-pressed') !== 'true') { toggle.click(); }
    return true;
})()`);
await sleep(400);

const detailsPanel = await evaluate(`(() => {
    const row = [...document.querySelectorAll('.mfx-row')]
        .find(r => /\\.(png|jpe?g|txt|md)$/i.test(r.querySelector('.mfx-name')?.textContent || ''));
    if (!row) return { found: false };
    row.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, button: 0 }));
    const panel = document.querySelector('#mfx-details');
    return {
        found: true,
        pressed: document.querySelector('#mfx-details-toggle').getAttribute('aria-pressed'),
        visible: !panel.hidden,
        name: panel.querySelector('.mfx-details-name')?.textContent || null,
        tabs: [...panel.querySelectorAll('.mfx-details-tab')].map(e => e.textContent),
        facts: [...panel.querySelectorAll('.mfx-details-body dt')].map(e => e.textContent)
    };
})()`);

// Vorschau oeffnen
await evaluate(`(() => {
    const row = [...document.querySelectorAll('.mfx-row')]
        .find(r => /\\.(png|jpe?g|txt|md)$/i.test(r.querySelector('.mfx-name')?.textContent || ''));
    if (!row) return false;
    row.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    row.dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    return true;
})()`);
await sleep(1200);

const previewState = await evaluate(`(() => {
    const box = document.querySelector('.mfx-preview');
    return {
        open: !box.hidden,
        title: box.querySelector('.mfx-preview-title')?.textContent || null,
        content: box.querySelector('.mfx-preview-stage')?.firstElementChild?.tagName || null
    };
})()`);

const shot = await send('Page.captureScreenshot', { format: 'png' });
writeFileSync(OUT, Buffer.from(shot.data, 'base64'));

// Vorschau mit Escape schliessen
await evaluate(`document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); true;`);
await sleep(300);
const previewClosed = await evaluate(`document.querySelector('.mfx-preview').hidden`);

// Zustand der Speicherorte: was die API sagt, muss auch in der Leiste stehen
await sleep(2500);

const zustaende = await evaluate(`(async () => {
    const roots = await (await fetch('/api/fs/roots')).json();
    const zeilen = [];

    for (const root of roots) {
        const status = await (await fetch('/api/fs/status?rootId=' + root.id)).json();
        const slot = document.querySelector('.mfx-side-state[data-root-id="' + root.id + '"]');
        const item = slot?.closest('.mfx-side-item');

        zeilen.push({
            name: root.name,
            typ: root.type,
            erreichbar: status.available,
            kreuz: !!slot?.classList.contains('is-offline'),
            durchgestrichen: !!item?.classList.contains('is-unavailable'),
            punkt: !!slot?.querySelector('.mfx-side-dot.is-online')
        });
    }

    return {
        zeilen,
        stimmig: zeilen.every(z => z.erreichbar ? (!z.kreuz && !z.durchgestrichen) : (z.kreuz && z.durchgestrichen)),
        punktNurBeiGegenstellen: zeilen.every(z => !z.punkt || z.typ !== 'Local')
    };
})()`);

// Favorit über das Kontextmenü der Seitenleiste setzen und wieder entfernen
const favorit = await evaluate(`(() => {
    const warte = ms => new Promise(r => setTimeout(r, ms));
    const namen = () => [...document.querySelectorAll('#mfx-bookmarks .mfx-side-item')]
        .map(b => b.textContent.trim());

    return (async () => {
        const vorher = namen();

        const ort = document.querySelector('#mfx-roots .mfx-side-item');
        ort.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, clientX: 100, clientY: 200 }));
        await warte(400);

        const menue = [...document.querySelectorAll('#mfx-menu .mfx-menu-item')].map(b => b.textContent.trim());
        [...document.querySelectorAll('#mfx-menu .mfx-menu-item')]
            .find(b => /Favorit|favorite|favourite/i.test(b.textContent)).click();
        await warte(1200);

        const nachher = namen();
        const meldung = document.querySelector('.mfx-flash')?.textContent || null;
        const neuerName = nachher.find(name => !vorher.includes(name));

        // Zustand wiederherstellen: der neue Favorit fliegt wieder raus.
        if (neuerName) {
            const fav = [...document.querySelectorAll('#mfx-bookmarks .mfx-side-item')]
                .find(b => b.textContent.trim() === neuerName);
            fav.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, clientX: 100, clientY: 300 }));
            await warte(350);
            [...document.querySelectorAll('#mfx-menu .mfx-menu-item')]
                .find(b => /Remove favorite|Favorit entfernen/i.test(b.textContent)).click();
            await warte(900);
        }

        return { menue, neuerName, meldung, wiederFrei: namen().length === vorher.length };
    })();
})()`);
await sleep(300);

// Übersicht der Tastenkürzel über F1
await evaluate(`document.dispatchEvent(new KeyboardEvent('keydown', { key: 'F1', bubbles: true })); true;`);
await sleep(700);

const tastenkuerzel = await evaluate(`(() => {
    const box = [...document.querySelectorAll('dialog[open]')].pop();
    if (!box) return null;
    const werte = {
        titel: box.querySelector('h2')?.textContent,
        abschnitte: [...box.querySelectorAll('.mfx-manage-heading')].map(e => e.textContent),
        tasten: [...box.querySelectorAll('.mfx-key')].map(e => e.textContent),
        passt: box.getBoundingClientRect().height <= innerHeight
    };
    box.close();
    return werte;
})()`);
await sleep(300);

// Ordnerbaum in der Seitenleiste: einschalten, aufklappen, zuklappen, wieder aus
const baum = await evaluate(`(() => {
    const warte = ms => new Promise(r => setTimeout(r, ms));
    const punkt = () => {
        document.querySelector('.mfx-menubar-item[data-menu="view"]').click();
        return [...document.querySelectorAll('#mfx-menu .mfx-menu-item')]
            .find(b => /Ordnerbaum|Folder tree/.test(b.textContent));
    };

    return (async () => {
        const vorher = punkt().textContent.trim();
        const warAn = vorher.includes('✓');
        if (!warAn) { punkt().click(); await warte(600); }

        const dreiecke = document.querySelectorAll('#mfx-roots .mfx-side-twisty').length;
        const ersteDreieck = document.querySelector('#mfx-roots .mfx-side-twisty');
        ersteDreieck.click();
        await warte(1500);

        const kinder = document.querySelectorAll('#mfx-roots .mfx-side-children .mfx-side-item').length;
        const offen = ersteDreieck.getAttribute('aria-expanded');

        ersteDreieck.click();
        await warte(400);
        const nachDemZuklappen = document.querySelectorAll('#mfx-roots .mfx-side-children').length;

        // Zustand wiederherstellen, damit der Check nichts umstellt
        if (!warAn) { punkt().click(); await warte(500); }

        return { dreiecke, kinder, offen, nachDemZuklappen };
    })();
})()`);
await sleep(300);

// Breite der Seitenleiste über die Tastatur ändern
const breite = await evaluate(`(() => {
    const griff = document.querySelector('#mfx-sidebar-resizer');
    const breiteJetzt = () => Math.round(document.querySelector('#mfx-sidebar').getBoundingClientRect().width);
    const vorher = breiteJetzt();
    griff.focus();
    griff.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }));
    const nachRechts = breiteJetzt();
    griff.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowLeft', bubbles: true }));
    return { vorher, nachRechts, wieder: breiteJetzt() };
})()`);
await sleep(500);

// Alles auswählen und auf demselben Weg wieder aufheben
const auswahl = await evaluate(`(() => {
    const warte = ms => new Promise(r => setTimeout(r, ms));
    const status = () => document.querySelector('#mfx-status').textContent.trim();
    const suche = () => [...document.querySelectorAll('#mfx-menu .mfx-menu-item')]
        .find(b => /Alles auswählen|Select all|Auswahl aufheben|Clear selection/.test(b.textContent));

    // Das Menü füllt sich nicht im selben Zug wie der Klick - erst warten,
    // dann suchen. Und stand noch eines offen, schließt der erste Klick es nur.
    const eintrag = async () => {
        const leiste = document.querySelector('.mfx-menubar-item[data-menu="edit"]');
        leiste.click();
        await warte(300);
        if (suche()) { return suche(); }
        leiste.click();
        await warte(300);
        return suche();
    };

    return (async () => {
        const zuerst = await eintrag();

        // Fehlt der Eintrag, soll die Ausgabe sagen, was stattdessen im Menü stand.
        if (!zuerst) {
            return {
                fehler: 'Menueintrag "Alles auswaehlen" nicht gefunden',
                menue: [...document.querySelectorAll('#mfx-menu .mfx-menu-item')].map(b => b.textContent.trim()),
                zeilen: document.querySelectorAll('.mfx-row').length
            };
        }

        const beschriftungVorher = zuerst.textContent.trim();
        zuerst.click();
        await warte(500);

        const gewaehlt = status();
        const markiertNachAuswahl = document.querySelectorAll('.mfx-row.is-selected').length;

        const danach = await eintrag();
        const beschriftungNachher = danach ? danach.textContent.trim() : null;
        danach?.click();
        await warte(500);

        return {
            beschriftungVorher, beschriftungNachher, gewaehlt,
            wiederFrei: status(),
            markiertNachAuswahl,
            markiertDanach: document.querySelectorAll('.mfx-row.is-selected').length,
            zeilen: document.querySelectorAll('.mfx-row').length
        };
    })();
})()`);
await sleep(300);

// Eigenschaften eines Ordners: Angaben und Zugriffsrechte
await evaluate(`(() => {
    const row = [...document.querySelectorAll('.mfx-row')]
        .find(r => r.querySelector('.mfx-cell-type')?.textContent.match(/Ordner|Folder/))
        || document.querySelector('.mfx-row');
    row.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, clientX: 200, clientY: 200 }));
    return true;
})()`);
await sleep(400);
await evaluate(`(() => {
    [...document.querySelectorAll('#mfx-menu .mfx-menu-item')]
        .find(b => /Eigenschaften|Properties/.test(b.textContent)).click();
    return true;
})()`);
await sleep(1200);

const properties = await evaluate(`(() => {
    const box = [...document.querySelectorAll('dialog[open]')].pop();
    const perm = box.querySelector('.mfx-perm');
    return {
        title: box.querySelector('h2')?.textContent || null,
        facts: [...box.querySelectorAll('.mf-facts dt')].map(e => e.textContent),
        rights: perm ? {
            heading: perm.querySelector('h3')?.textContent,
            columns: [...perm.querySelectorAll('thead th')].map(e => e.textContent).filter(Boolean),
            rows: [...perm.querySelectorAll('tbody th')].map(e => e.textContent),
            boxes: perm.querySelectorAll('tbody input').length,
            mode: perm.querySelector('.mfx-perm-mode')?.textContent
        } : null,
        buttons: [...box.querySelectorAll('.mf-actions .mf-btn')].map(b => b.textContent.trim())
    };
})()`);

const shotProps = await send('Page.captureScreenshot', { format: 'png' });
writeFileSync(OUT.replace(/\.png$/, '-properties.png'), Buffer.from(shotProps.data, 'base64'));

// Ein Kaestchen umlegen: der Wert muss mitwandern, danach speichern
const modeChange = await evaluate(`(() => {
    const box = [...document.querySelectorAll('dialog[open]')].pop();
    const perm = box.querySelector('.mfx-perm');
    if (!perm) return null;
    const before = perm.querySelector('.mfx-perm-mode').textContent;
    const last = [...perm.querySelectorAll('tbody input')].pop();
    last.checked = !last.checked;
    last.dispatchEvent(new Event('change', { bubbles: true }));
    return { before, after: perm.querySelector('.mfx-perm-mode').textContent };
})()`);

await evaluate(`(() => {
    const box = [...document.querySelectorAll('dialog[open]')].pop();
    box.querySelector('.mf-actions .mf-btn-primary').click();
    return true;
})()`);
await sleep(1200);

const afterSave = await evaluate(`({
    flash: document.querySelector('.mfx-flash')?.textContent || null,
    dialogOpen: !!document.querySelector('dialog[open]')
})`);

// Noch einmal oeffnen: steht der neue Wert wirklich am Ordner? Danach zuruecksetzen,
// damit der Check den Zustand nicht bei jedem Lauf weiterdreht.
await evaluate(`(() => {
    const row = [...document.querySelectorAll('.mfx-row')]
        .find(r => r.querySelector('.mfx-cell-type')?.textContent.match(/Ordner|Folder/))
        || document.querySelector('.mfx-row');
    row.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, clientX: 200, clientY: 200 }));
    return true;
})()`);
await sleep(400);
await evaluate(`(() => {
    [...document.querySelectorAll('#mfx-menu .mfx-menu-item')]
        .find(b => /Eigenschaften|Properties/.test(b.textContent)).click();
    return true;
})()`);
await sleep(1200);

const reopened = await evaluate(`(() => {
    const box = [...document.querySelectorAll('dialog[open]')].pop();
    const perm = box.querySelector('.mfx-perm');
    const mode = perm.querySelector('.mfx-perm-mode').textContent;
    const last = [...perm.querySelectorAll('tbody input')].pop();
    last.checked = !last.checked;
    last.dispatchEvent(new Event('change', { bubbles: true }));
    box.querySelector('.mf-actions .mf-btn-primary').click();
    return mode;
})()`);
await sleep(1000);

// "Alle Speicherorte": jeder Ort als Kachel, und der Pfad beginnt dort
const uebersicht = await evaluate(`(async () => {
    const warte = ms => new Promise(r => setTimeout(r, ms));
    document.getElementById('mfx-overview').click();
    await warte(2500);

    const roots = await (await fetch('/api/fs/roots')).json();
    const kacheln = [...document.querySelectorAll('.mfx-place')].map(k => ({
        name: k.querySelector('.mfx-place-name')?.textContent,
        platz: k.querySelector('.mfx-place-space')?.textContent,
        balken: k.querySelector('.mfx-place-fill')?.style.width || null
    }));

    // In der Übersicht gibt es nichts hochzuladen und nichts anzulegen.
    const werkzeugeAus = ['mfx-upload', 'mfx-newfolder', 'mfx-newfile']
        .every(id => document.getElementById(id).disabled);
    const ersteKrumeIstWurzel = !!document.querySelector('#mfx-breadcrumb > .mfx-crumb-overview');

    const ziel = document.querySelector('.mfx-place');
    const name = ziel.querySelector('.mfx-place-name').textContent;
    ziel.click();
    await warte(1800);

    const imOrdner = {
        geoeffnet: name,
        tab: document.querySelector('.mfx-tab.is-active .mfx-tab-title')?.textContent,
        wurzelKrumeBleibt: !!document.querySelector('#mfx-breadcrumb > .mfx-crumb-overview'),
        listeDa: document.querySelectorAll('.mfx-row').length >= 0
    };

    document.querySelector('.mfx-crumb-overview').click();
    await warte(1500);

    return {
        kacheln,
        alleSpeicherorte: kacheln.length === roots.length,
        mitBelegung: kacheln.filter(k => k.balken).length,
        ersteKrumeIstWurzel,
        werkzeugeAus,
        imOrdner,
        tabWechseltZumOrdner: imOrdner.tab === name,
        zurueckInUebersicht: document.querySelectorAll('.mfx-place').length === roots.length
    };
})()`);

const shotUebersicht = await send('Page.captureScreenshot', { format: 'png' });
writeFileSync(OUT.replace('.png', '-alle-speicherorte.png'), Buffer.from(shotUebersicht.data, 'base64'));

console.log(JSON.stringify({
    report, afterOpen, menu, operations,
    detailsPanel, preview: { ...previewState, closedByEscape: previewClosed },
    zustaende, favorit, tastenkuerzel, baum, breite, auswahl, properties, modeChange, afterSave, reopened,
    uebersicht,
    consoleErrors, failedRequests, scriptErrors
}, null, 2));

socket.close();
edge.kill();
process.exit(consoleErrors.length > 0 || scriptErrors.length > 0 ? 1 : 0);

// Playwright's own headless shell, never Edge or Chrome on Windows: each of their starts with a fresh
// profile counts as a failed Windows sign-in (ten lock the account).
function __headlessShell() {
  const fs = process.getBuiltinModule('fs'), path = process.getBuiltinModule('path');
  const custom = process.env.PLAYWRIGHT_BROWSERS_PATH;
  const root = custom && custom !== '0' ? custom : path.join(process.env.LOCALAPPDATA || '', 'ms-playwright');
  const shells = fs.existsSync(root) ? fs.readdirSync(root).filter(d => d.startsWith('chromium_headless_shell-')) : [];
  shells.sort((a, b) => Number(b.split('-')[1]) - Number(a.split('-')[1]));
  for (const d of shells) {
    const exe = path.join(root, d, 'chrome-headless-shell-win64', 'chrome-headless-shell.exe');
    if (fs.existsSync(exe)) return exe;
  }
  return null;
}
