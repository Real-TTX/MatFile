// Prueft Ansicht und Bearbeitung von Textdateien: Syntaxhervorhebung,
// begrenzte Breite, Speichern und der Schutz vor ungespeicherten Aenderungen.
import { spawn } from 'node:child_process';
import { writeFileSync, mkdtempSync, existsSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const BASE = process.argv[2] || 'http://localhost:2222';
const PASS = process.argv[3] || 'admin';
const ROOT = process.argv[4] || 'Demo';
const OUT = process.argv[5] || 'editor.png';
const PORT = 9382;

const EDGE = __headlessShell();

const profile = mkdtempSync(join(tmpdir(), 'mfedit-'));
const edge = spawn(EDGE, ['--headless=new', `--remote-debugging-port=${PORT}`, `--user-data-dir=${profile}`,
    '--window-size=1600,1000', '--no-first-run', '--disable-gpu', 'about:blank'], { stdio: 'ignore' });

const sleep = ms => new Promise(r => setTimeout(r, ms));

let page = null;
for (let i = 0; i < 40 && !page; i++) {
    try {
        const list = await (await fetch(`http://127.0.0.1:${PORT}/json/list`)).json();
        page = list.find(t => t.type === 'page');
    } catch { }
    if (!page) await sleep(250);
}

const socket = new WebSocket(page.webSocketDebuggerUrl);
await new Promise(r => socket.addEventListener('open', r));

let id = 1;
const pending = new Map();
const consoleErrors = [];
let loads = 0;

socket.addEventListener('message', e => {
    const d = JSON.parse(e.data);
    if (d.id && pending.has(d.id)) { pending.get(d.id)(d.result); pending.delete(d.id); }
    if (d.method === 'Page.loadEventFired') loads++;
    if (d.method === 'Runtime.consoleAPICalled' && d.params.type === 'error') {
        consoleErrors.push(d.params.args.map(a => a.value || a.description || '').join(' '));
    }
    if (d.method === 'Runtime.exceptionThrown') {
        consoleErrors.push(d.params.exceptionDetails.exception?.description || d.params.exceptionDetails.text);
    }
});

const send = (m, p = {}) => { const n = id++; socket.send(JSON.stringify({ id: n, method: m, params: p })); return new Promise(r => pending.set(n, r)); };
const evaluate = async e => (await send('Runtime.evaluate', { expression: e, awaitPromise: true, returnByValue: true })).result?.value;
const go = async u => { const b = loads; await send('Page.navigate', { url: u }); for (let i = 0; i < 60 && loads === b; i++) await sleep(150); await sleep(700); };

await send('Page.enable');
await send('Runtime.enable');

await go(`${BASE}/Login`);
await evaluate(`document.querySelector('#Input_Username').value='admin';
    document.querySelector('#Input_Password').value=${JSON.stringify(PASS)};
    document.querySelector('form.mf-form').submit(); true;`);
await sleep(1500);
await go(`${BASE}/`);

// In den Ordner mit den Beispieldateien wechseln
await evaluate(`(() => {
    const item = [...document.querySelectorAll('#mfx-roots .mfx-side-item')]
        .find(i => i.textContent.includes(${JSON.stringify(ROOT)}));
    if (item) item.click();
    return !!item;
})()`);
await sleep(1200);
await evaluate(`(() => {
    const row = [...document.querySelectorAll('.mfx-row')].find(r => r.dataset.path === 'Code');
    row.dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    return true;
})()`);
await sleep(1200);

const folder = await evaluate(`[...document.querySelectorAll('.mfx-row .mfx-name')].map(e => e.textContent)`);

/** Datei per Doppelklick oeffnen. */
const open = async name => {
    await evaluate(`(() => {
        const row = [...document.querySelectorAll('.mfx-row')].find(r => r.dataset.path.endsWith(${JSON.stringify(name)}));
        row.dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
        return true;
    })()`);
    await sleep(1300);
};

const editorState = () => evaluate(`(() => {
    const box = document.querySelector('.mfe');
    if (!box) return null;
    const doc = document.querySelector('.mfx-preview-doc');
    const tokens = {};
    box.querySelectorAll('.mfe-highlight span').forEach(s => {
        const type = s.className.replace('tok-', '');
        tokens[type] = (tokens[type] || 0) + 1;
    });
    return {
        language: box.dataset.language,
        docWidth: Math.round(doc.getBoundingClientRect().width),
        viewportWidth: window.innerWidth,
        lines: box.querySelector('.mfe-numbers').textContent.split('\\n').length,
        readOnly: box.querySelector('.mfe-input').readOnly,
        tokens,
        title: document.querySelector('.mfx-preview-title')?.textContent,
        editVisible: !document.querySelector('.mfx-preview-bar .mfx-btn').hidden,
        buttons: [...document.querySelectorAll('.mfx-preview-bar .mfx-btn')].filter(b => !b.hidden).length
    };
})()`);

await open('config.json');
const json = await editorState();
const shot1 = await send('Page.captureScreenshot', { format: 'png' });
writeFileSync(OUT, Buffer.from(shot1.data, 'base64'));

// Bearbeiten, tippen, speichern
await evaluate(`(() => {
    const buttons = [...document.querySelectorAll('.mfx-preview-bar .mfx-btn')];
    buttons[0].click();
    return true;
})()`);
await sleep(400);

const editing = await evaluate(`(() => {
    const input = document.querySelector('.mfe-input');
    return { readOnly: input.readOnly, focused: document.activeElement === input };
})()`);

await evaluate(`(() => {
    const input = document.querySelector('.mfe-input');
    input.value = input.value.replace('2222', '3333');
    input.dispatchEvent(new Event('input', { bubbles: true }));
    return true;
})()`);
await sleep(300);

const dirty = await evaluate(`document.querySelector('.mfx-preview-title')?.textContent`);

await evaluate(`(() => {
    const buttons = [...document.querySelectorAll('.mfx-preview-bar .mfx-btn')].filter(b => !b.hidden);
    buttons.find(b => b.title.includes('peichern') || b.title.includes('Save')).click();
    return true;
})()`);
await sleep(1500);

const afterSave = await evaluate(`(() => ({
    title: document.querySelector('.mfx-preview-title')?.textContent,
    flash: document.querySelector('.mfx-flash')?.textContent || null,
    value: document.querySelector('.mfe-input')?.value
}))()`);

// Schliessen und erneut oeffnen: der neue Inhalt steht in der Datei
await evaluate(`document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); true;`);
await sleep(900);
await open('config.json');

const reopened = await evaluate(`(() => ({
    value: document.querySelector('.mfe-input')?.value,
    readOnly: document.querySelector('.mfe-input')?.readOnly
}))()`);

await evaluate(`document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); true;`);
await sleep(700);

// Markdown und XML bekommen eigene Farben
await open('liesmich.md');
const markdown = await editorState();
const shot2 = await send('Page.captureScreenshot', { format: 'png' });
writeFileSync(OUT.replace(/\.png$/, '-md.png'), Buffer.from(shot2.data, 'base64'));
await evaluate(`document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); true;`);
await sleep(700);

await open('daten.xml');
const xml = await editorState();
await evaluate(`document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); true;`);
await sleep(700);

// --- Neue Datei anlegen und gleich beschreiben ---------------------------
await evaluate(`document.querySelector('#mfx-newfile').click(); true;`);
await sleep(600);

const createDialog = await evaluate(`(() => {
    const box = document.querySelector('dialog[open]');
    if (!box) return null;
    return {
        title: box.querySelector('h2')?.textContent,
        suggestion: box.querySelector('input')?.value,
        chips: [...box.querySelectorAll('.mf-chip')].map(c => c.textContent)
    };
})()`);

await evaluate(`(() => {
    const box = document.querySelector('dialog[open]');
    const input = box.querySelector('input');
    input.value = 'neue-notiz';
    [...box.querySelectorAll('.mf-chip')].find(c => c.textContent === '.json').click();
    return true;
})()`);
await sleep(300);

const afterChip = await evaluate(`document.querySelector('dialog[open] input')?.value`);

await evaluate(`document.querySelector('dialog[open] .mf-btn-primary').click(); true;`);
await sleep(1800);

const created = await evaluate(`(() => ({
    rows: [...document.querySelectorAll('.mfx-row .mfx-name')].map(e => e.textContent),
    editorOpen: !!document.querySelector('.mfe'),
    readOnly: document.querySelector('.mfe-input')?.readOnly,
    value: document.querySelector('.mfe-input')?.value,
    title: document.querySelector('.mfx-preview-title')?.textContent
}))()`);

// Inhalt schreiben und speichern
await evaluate(`(() => {
    const input = document.querySelector('.mfe-input');
    input.value = '{ "angelegt": true }';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    const buttons = [...document.querySelectorAll('.mfx-preview-bar .mfx-btn')].filter(b => !b.hidden);
    buttons.find(b => b.title.includes('peichern') || b.title.includes('Save')).click();
    return true;
})()`);
await sleep(1500);

const savedNew = await evaluate(`(() => ({
    flash: document.querySelector('.mfx-flash')?.textContent || null,
    value: document.querySelector('.mfe-input')?.value
}))()`);

await evaluate(`document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); true;`);
await sleep(900);

const listAfterCreate = await evaluate(`(() => {
    const row = [...document.querySelectorAll('.mfx-row')].find(r => r.dataset.path.endsWith('neue-notiz.json'));
    return {
        rows: [...document.querySelectorAll('.mfx-row .mfx-name')].map(e => e.textContent),
        size: row ? row.querySelector('.mfx-cell-size')?.textContent : null
    };
})()`);

console.log(JSON.stringify({
    folder, json, editing, dirty, afterSave, reopened, markdown, xml,
    createDialog, afterChip, created, savedNew, listAfterCreate, consoleErrors
}, null, 2));

socket.close();
edge.kill();
process.exit(consoleErrors.length > 0 ? 1 : 0);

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
