// Gemeinsames für die Oberflächentests: Browser starten, anmelden, Prüfungen zählen.
// Es läuft immer Playwrights eigene Headless-Shell, nie ein installierter Edge oder Chrome.
import { existsSync, readdirSync } from 'node:fs';
import { homedir } from 'node:os';
import { join } from 'node:path';
import { chromium } from 'playwright-core';

const args = process.argv.slice(2);
const option = (name, fallback) => {
    const index = args.indexOf(`--${name}`);
    return index >= 0 ? args[index + 1] : fallback;
};

export const base = option('base', 'http://localhost:2223').replace(/\/$/, '');
export const user = option('user', 'admin');
export const password = option('password', 'admin');
export const storage = option('storage', '/storage/sample');
export const shots = option('shots', '');

/** Die Headless-Shell, die Playwright mitbringt - oder die neueste, die schon auf dem Rechner liegt. */
function shell() {
    const own = chromium.executablePath();
    if (own && existsSync(own) && own.includes('headless')) {
        return own;
    }

    const root = process.env.PLAYWRIGHT_BROWSERS_PATH
        || (process.platform === 'win32' ? join(process.env.LOCALAPPDATA, 'ms-playwright')
            : process.platform === 'darwin' ? join(homedir(), 'Library/Caches/ms-playwright')
                : join(homedir(), '.cache/ms-playwright'));

    const folders = existsSync(root)
        ? readdirSync(root).filter(name => name.startsWith('chromium_headless_shell-')).sort((a, b) => Number(b.split('-')[1]) - Number(a.split('-')[1]))
        : [];

    for (const folder of folders) {
        for (const build of readdirSync(join(root, folder))) {
            for (const name of ['chrome-headless-shell.exe', 'chrome-headless-shell', 'headless_shell']) {
                const path = join(root, folder, build, name);
                if (existsSync(path)) {
                    return path;
                }
            }
        }
    }

    throw new Error('Keine Headless-Shell gefunden. Bitte einmal "npm run browser" in tests/ui ausführen.');
}

export const launch = () => chromium.launch({ executablePath: shell() });

/** Eine eigene Sitzung; gesammelt wird alles, was der Browser als Fehler meldet. */
export async function session(browser, { width = 1440, height = 900, touch = false, dark = false, language = 'de' } = {}) {
    const context = await browser.newContext({
        viewport: { width, height }, hasTouch: touch, isMobile: touch, colorScheme: dark ? 'dark' : 'light'
    });
    const page = await context.newPage();
    page.setDefaultTimeout(8000);

    const problems = [];
    page.on('pageerror', error => problems.push(`Skript: ${error.message}`));
    page.on('response', response => {
        // 409 ist beim Hochladen die Rückfrage, ob überschrieben werden soll.
        if (response.status() >= 400 && response.status() !== 409) {
            problems.push(`${response.status()} ${response.url()}`);
        }
    });

    return { context, page, problems, language };
}

export async function login({ page, language }, name = user, secret = password) {
    await page.goto(`${base}/Login`);
    await page.fill('[name="Input.Username"]', name);
    await page.fill('[name="Input.Password"]', secret);
    await Promise.all([page.waitForNavigation(), page.click('#login-form button[type=submit]')]);

    if (new URL(page.url()).pathname !== '/') {
        throw new Error(`Anmeldung als ${name} führt nach ${page.url()}`);
    }

    // Nach der Anmeldung gilt die gespeicherte Sprache des Benutzers; die Prüfung braucht eine bestimmte.
    await page.evaluate(async culture => {
        const token = document.querySelector('[name=__RequestVerificationToken]').value;
        await fetch('/SetLanguage', { method: 'POST', body: new URLSearchParams({ __RequestVerificationToken: token, culture, returnUrl: '/' }) });
    }, language);
    await page.goto(base);

    if (await page.evaluate(() => document.documentElement.lang) !== language) {
        throw new Error(`Die Sprache ${language} wird nicht übernommen`);
    }
}

/** API-Aufruf mit der Sitzung und dem Schutzschlüssel der offenen Seite. */
export const api = (page, method, path, body) => page.evaluate(async ([verb, url, payload]) => {
    const token = document.querySelector('[name=__RequestVerificationToken]')?.value ?? '';
    const response = await fetch(url, {
        method: verb,
        headers: { 'Content-Type': 'application/json', RequestVerificationToken: token },
        body: payload === undefined ? undefined : JSON.stringify(payload)
    });
    const text = await response.text();
    let data = null;
    try { data = JSON.parse(text); } catch { /* keine JSON-Antwort */ }
    return { status: response.status, data, text };
}, [method, path, body]);

export const picture = async (page, name) => {
    if (shots) {
        await page.screenshot({ path: join(shots, `${name}.png`) });
    }
};

let passed = 0;
const failed = [];

export function check(name, ok, detail = '') {
    if (ok) {
        passed++;
        console.log(`OK    ${name}`);
    } else {
        failed.push(name);
        console.log(`FAIL  ${name}${detail ? `  ${detail}` : ''}`);
    }
}

/** Wartet, bis die Bedingung stimmt - höchstens fünf Sekunden. */
export async function until(condition) {
    const end = Date.now() + 5000;
    while (Date.now() < end) {
        if (await condition()) {
            return true;
        }
        await new Promise(resolve => setTimeout(resolve, 80));
    }
    return false;
}

export function finish() {
    console.log(`\nErgebnis: ${passed}/${passed + failed.length} bestanden`);
    process.exitCode = failed.length > 0 ? 1 : 0;
}
