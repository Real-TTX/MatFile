// Stellt die Fälle nach, in denen man Daten verlieren oder steckenbleiben könnte. Jeder Fall steht für einen Fehler, den es einmal gab.
//
//   node pitfalls.mjs --base http://localhost:2223 --user admin --password admin --storage /storage/sample
//
// Alles entsteht in einem eigenen Unterordner von --storage, der am Ende wieder verschwindet.
import { api, base, check, finish, launch, login, picture, session, storage, until } from './browser.mjs';

const stamp = Date.now() % 1000000;
const work = `ui-pitfalls-${stamp}`;
const place = { eins: `Eins ${stamp}`, zwei: `Zwei ${stamp}` };
const roots = {};
const users = [];
let homeRoot = 0;

const browser = await launch();
const tab = await session(browser);
const { page } = tab;

const post = (path, body) => api(page, 'POST', path, body);
const names = async (root, path = '') => {
    const result = await api(page, 'GET', `/api/fs/list?rootId=${root}&path=${encodeURIComponent(path)}`);
    return result.status === 200 ? result.data.entries.map(entry => entry.name) : [];
};
const has = async (root, path) => {
    const parts = path.split('/');
    const file = parts.pop();
    return (await names(root, parts.join('/'))).includes(file);
};
const bytes = (root, path) => page.evaluate(async url => [...new Uint8Array(await (await fetch(url)).arrayBuffer())],
    `/api/fs/download?rootId=${root}&path=${encodeURIComponent(path)}`);

const rowIn = (view, text) => view.locator('.mf-row', { has: view.locator('.mf-name__label', { hasText: new RegExp(`^${text.replaceAll('.', '\\.')}$`) }) });
const row = text => rowIn(page, text);
const select = (text, ...modifiers) => row(text).locator('.mf-col-modified').click({ modifiers });
const selected = () => page.locator('.mf-row.is-selected .mf-name__label').allInnerTexts();
const dialog = () => page.locator('dialog[open]');
const confirm = () => dialog().locator('.mat-btn--danger, .mat-btn--primary').last().click();
const treeItem = text => page.locator('#mf-tree').getByText(text, { exact: true });

const open = async (root, path = '') => {
    await page.goto(`${base}/?root=${root}&path=${encodeURIComponent(path)}`);
    await page.locator('.mf-row, .mat-empty').first().waitFor();
};
const upload = async (root, path, files) => {
    await open(root, path);
    await page.click('#mf-new');
    const [chooser] = await Promise.all([page.waitForEvent('filechooser'), page.click('[data-mf-new=upload]')]);
    await chooser.setFiles(files.map(([name, content]) => ({ name, mimeType: 'application/octet-stream', buffer: Buffer.from(content) })));
    await until(async () => { const there = await names(root, path); return files.every(([name]) => there.includes(name)); });
    await open(root, path);
};
/** Jeder Fall bringt seine Datei selbst mit, auch wenn ein früherer sie verloren hat. */
const ensure = async (root, name) => {
    if (!await has(root, name)) {
        await post('/api/fs/file', { rootId: root, path: '', name });
    }
};
/** Hält die Antwort für einen Speicherort zurück, bis man sie freigibt. */
const hold = async root => {
    let release;
    const gate = new Promise(resolve => { release = resolve; });
    const url = new RegExp(`/api/fs/list\\?rootId=${root}&`);
    await page.route(url, async route => { await gate; await route.continue(); });
    return async () => { release(); await page.waitForTimeout(500); await page.unroute(url); };
};
/** Ein Fall darf den nächsten nicht mitreißen. */
const attempt = async (name, act) => {
    try {
        const result = await act();
        check(name, result === true, result === true ? '' : JSON.stringify(result));
    } catch (error) {
        check(name, false, error.message.split('\n').slice(0, 2).join(' | '));
        await picture(page, `fall-${name.replace(/\W+/g, '-').slice(0, 40)}`);
    }

    await page.unrouteAll({ behavior: 'ignoreErrors' });
};

try {
    await login(tab);

    const settings = (await api(page, 'GET', '/api/settings')).data;
    await api(page, 'PUT', '/api/settings', { ...settings, viewMode: 'list', sortKey: 'name', sortDir: 'asc', showDetails: false, showHidden: false });
    await api(page, 'PUT', '/api/tabs', []);

    const add = async (name, path) => {
        const answer = await post('/api/roots', { name, type: 'Local', path, isEnabled: true, sortOrder: 90, access: [] });
        const id = (await api(page, 'GET', '/api/fs/roots')).data.find(root => root.name === name)?.id;
        if (!id) {
            throw new Error(`Speicherort ${path}: ${answer.status} ${answer.text}`);
        }
        return id;
    };

    homeRoot = await add(`Heim ${stamp}`, storage);
    await post('/api/fs/folder', { rootId: homeRoot, path: '', name: work });
    for (const key of ['eins', 'zwei']) {
        await post('/api/fs/folder', { rootId: homeRoot, path: work, name: key });
        roots[key] = await add(place[key], `${storage}/${work}/${key}`);
        await post('/api/fs/folder', { rootId: roots[key], path: '', name: 'Fotos' });
    }
    const { eins, zwei } = roots;

    // ---- Löschen trifft nur, was man sieht und meint
    for (const name of ['A.txt', 'B.txt', 'X.log']) {
        await post('/api/fs/file', { rootId: eins, path: '', name });
    }

    await attempt('Weggefilterte Dateien werden nicht mitgelöscht', async () => {
        await open(eins);
        await select('A.txt');
        await select('B.txt', 'Control');
        await page.fill('.mf-filter input', 'X.log');
        if (!await until(async () => await page.locator('.mf-row').count() === 1)) {
            return 'Der Filter greift nicht';
        }
        await select('X.log', 'Control');
        await page.keyboard.press('Delete');
        await confirm();
        await until(async () => !await has(eins, 'X.log'));
        await page.waitForTimeout(300);
        const left = await names(eins);
        return left.includes('A.txt') && left.includes('B.txt') && !left.includes('X.log') || left;
    });

    await attempt('Löschen bleibt im Speicherort, in dem man es ausgelöst hat', async () => {
        await open(eins);
        const release = await hold(zwei);
        await treeItem(place.zwei).click();
        await select('Fotos');
        await page.keyboard.press('Delete');
        await dialog().waitFor();
        await release();
        await confirm();
        await until(async () => !await has(eins, 'Fotos') || !await has(zwei, 'Fotos'));
        return !await has(eins, 'Fotos') && await has(zwei, 'Fotos') || { eins: await names(eins), zwei: await names(zwei) };
    });

    await attempt('Ausschneiden und im selben Ordner einfügen ändert nichts', async () => {
        await ensure(eins, 'A.txt');
        await open(eins);
        await select('A.txt');
        await page.keyboard.press('Control+x');
        await page.keyboard.press('Control+v');
        await page.waitForTimeout(1500);
        const left = await names(eins);
        return left.includes('A.txt') && !left.some(name => name.startsWith('A (')) || left;
    });

    await attempt('Umschalt+Pfeil beginnt beim zuletzt angeklickten Eintrag', async () => {
        for (let number = 1; number <= 9; number++) {
            await post('/api/fs/file', { rootId: zwei, path: '', name: `datei-${number}.txt` });
        }
        await open(zwei);
        await select('datei-2.txt');
        await select('datei-4.txt', 'Shift');
        await select('datei-7.txt');
        await page.keyboard.press('Shift+ArrowDown');
        const now = await selected();
        return now.join() === 'datei-7.txt,datei-8.txt' || now;
    });

    // ---- Der Editor lässt Dateien heil
    await attempt('Eine Datei in alter Zeichenkodierung bleibt, wie sie ist', async () => {
        const old = [0x47, 0x72, 0xFC, 0xDF, 0x65, 0x0D, 0x0A];
        await upload(eins, '', [['alt.txt', old]]);
        const answer = (await api(page, 'GET', `/api/fs/text?rootId=${eins}&path=alt.txt`)).data;
        await row('alt.txt').locator('.mf-name__label').dblclick();
        await page.locator('.mf-preview').waitFor();
        await page.waitForTimeout(500);
        const edit = await page.locator('.mf-preview button:visible', { hasText: 'Bearbeiten' }).count();
        await picture(page, 'fall-kodierung');
        await page.keyboard.press('Escape');
        return answer.editable === false && answer.content.startsWith('Grüße') && edit === 0 && (await bytes(eins, 'alt.txt')).join() === old.join() || { ...answer, edit };
    });

    await attempt('Windows-Zeilenenden und BOM überstehen das Speichern', async () => {
        await upload(eins, '', [['zeilen.txt', '\uFEFFeins\r\nzwei\r\n']]);
        await row('zeilen.txt').locator('.mf-name__label').dblclick();
        await page.locator('.mf-preview button', { hasText: 'Bearbeiten' }).click();
        await page.locator('.mf-preview textarea').press('Control+Home');
        await page.keyboard.type('neu ');
        // Erst die Antwort abwarten: wer die Datei währenddessen liest, sperrt sie unter Windows.
        const [saved] = await Promise.all([page.waitForResponse(answer => answer.request().method() === 'PUT' && answer.url().includes('/api/fs/text')), page.keyboard.press('Control+s')]);
        await page.keyboard.press('Escape');
        const text = Buffer.from(await bytes(eins, 'zeilen.txt')).toString('utf8');
        return saved.status() === 200 && text === '\uFEFFneu eins\r\nzwei\r\n' || { status: saved.status(), text };
    });

    // ---- Unterwegs im Explorer
    await attempt('Hunderte Dateien auf einmal herunterladen', async () => {
        await post('/api/fs/folder', { rootId: zwei, path: '', name: 'Viele' });
        await page.evaluate(async rootId => {
            const token = document.querySelector('[name=__RequestVerificationToken]')?.value ?? '';
            const all = Array.from({ length: 240 }, (_, index) => `Ein recht langer Dateiname für das Bild ${String(index).padStart(4, '0')}.txt`);
            while (all.length) {
                await Promise.all(all.splice(0, 12).map(name => fetch('/api/fs/file', {
                    method: 'POST', headers: { 'Content-Type': 'application/json', RequestVerificationToken: token }, body: JSON.stringify({ rootId, path: 'Viele', name })
                })));
            }
        }, zwei);
        await open(zwei, 'Viele');
        await row('Ein recht langer Dateiname für das Bild 0000.txt').locator('.mf-col-modified').click();
        await page.keyboard.press('Control+a');
        const [download] = await Promise.all([page.waitForEvent('download'), page.locator('#mf-bar .mf-cmd', { hasText: 'Herunterladen' }).click()]);
        const count = await page.locator('.mf-row').count();
        await download.cancel().catch(() => { });
        return download.suggestedFilename().endsWith('.zip') && count > 0 || { name: download.suggestedFilename(), count };
    });

    await attempt('„Alle Speicherorte“ löst einen angehefteten Tab nicht auf', async () => {
        // Erst weg vom Explorer: er speichert seine Tabs mit Verzögerung und überschriebe sonst den hier gesetzten.
        await page.goto(`${base}/Account/ChangePassword`);
        await api(page, 'PUT', '/api/tabs', [{ rootId: zwei, path: 'Viele', title: 'Viele', sortOrder: 0, isActive: true }]);
        await page.goto(base);
        await page.locator('.mf-row').first().waitFor();
        await page.click('#mf-overview');
        await page.locator('.mf-place').first().waitFor();
        await page.waitForTimeout(600);
        const kept = (await api(page, 'GET', '/api/tabs')).data;
        await api(page, 'PUT', '/api/tabs', []);
        return kept.some(item => item.path === 'Viele') || kept;
    });

    await attempt('Eine späte Antwort verdrängt die Übersicht nicht', async () => {
        await open(eins);
        const release = await hold(zwei);
        await treeItem(place.zwei).click();
        await page.waitForTimeout(200);
        await page.click('#mf-overview');
        await page.locator('.mf-place').first().waitFor();
        await release();
        return await page.locator('.mf-place').count() > 0;
    });

    await attempt('Der Ordnerbaum zeigt neue und umbenannte Ordner', async () => {
        await ensure(eins, 'A.txt');
        await open(eins);
        const item = page.locator('#mf-tree .mat-tree__item', { hasText: place.eins }).first();
        if (await item.getAttribute('aria-expanded') !== 'true') {
            await item.locator('.mat-tree__toggle').first().click();
        }
        await page.waitForTimeout(500);
        await page.locator('#mf-bar .mf-cmd', { hasText: 'Neuer Ordner' }).click();
        await dialog().locator('input').first().fill('Baumtest');
        await page.keyboard.press('Enter');
        const appeared = await until(() => treeItem('Baumtest').count());
        await row('Baumtest').waitFor();
        await select('A.txt');
        await select('Baumtest');
        await page.keyboard.press('F2');
        await dialog().waitFor();
        await page.keyboard.type('Umbenannt');
        await page.keyboard.press('Enter');
        const renamed = await until(async () => await treeItem('Umbenannt').count() && !await treeItem('Baumtest').count());
        await picture(page, 'fall-baum');
        return appeared && renamed || { appeared, renamed };
    });

    await attempt('Das Menü einer Datei geht mit der Tastatur auf', async () => {
        await ensure(eins, 'A.txt');
        await open(eins);
        await select('A.txt');
        await page.keyboard.press('Shift+F10');
        const opened = await until(() => page.locator('.mat-menu__item:visible', { hasText: 'Umbenennen' }).count());
        await page.keyboard.press('Escape');
        return opened;
    });

    await attempt('Die Knöpfe der Vorschau haben am Handy einen Namen', async () => {
        await ensure(eins, 'A.txt');
        await page.setViewportSize({ width: 390, height: 844 });
        await open(eins);
        await row('A.txt').locator('.mf-name__label').dblclick();
        await page.locator('.mf-preview').waitFor();
        await page.waitForTimeout(400);
        const nameless = await page.locator('.mf-preview button:visible, .mf-preview a:visible').evaluateAll(all =>
            all.filter(item => !item.getAttribute('aria-label') && !item.innerText.trim()).map(item => item.outerHTML.slice(0, 120)));
        await page.keyboard.press('Escape');
        await page.setViewportSize({ width: 1440, height: 900 });
        return nameless.length === 0 || nameless;
    });

    await attempt('Am Handy öffnet Tippen einen gerade angelegten Ordner', async () => {
        const phone = await browser.newContext({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true, storageState: await tab.context.storageState() });
        try {
            const view = await phone.newPage();
            view.setDefaultTimeout(8000);
            await view.goto(`${base}/?root=${eins}&path=`);
            await view.locator('.mf-row').first().waitFor();
            await view.locator('#mf-bar .mf-cmd').nth(1).tap();
            await view.locator('dialog[open] input').first().fill('Handy');
            await view.keyboard.press('Enter');
            await rowIn(view, 'Handy').waitFor();
            await rowIn(view, 'Handy').locator('.mf-name__label').tap();
            return await until(() => view.locator('.mf-crumb[aria-current=page]', { hasText: 'Handy' }).count());
        } finally {
            await phone.close();
        }
    });

    // ---- Verwaltung und Anmeldung
    await attempt('Der Verbindungstest nennt den Grund', async () => {
        await page.goto(`${base}/Admin/Locations/Edit`);
        await page.fill('[name=Path]', `${storage}/gibt-es-nicht-${stamp}`);
        await page.click('[data-location-test]');
        await page.locator('.mat-toast').first().waitFor();
        const text = await page.locator('.mat-toast').first().innerText();
        return !/Zugangsdaten/.test(text) || text;
    });

    const addUser = async (name, more) => {
        const role = (await api(page, 'GET', '/api/users')).data.roles.find(item => item.name === 'User');
        const created = await post('/api/users', { username: name, displayName: name, newPassword: `Start-${stamp}-abc`, isActive: true, mustChangePassword: false, roleIds: [role.id], ...more });
        users.push(created.data.id);
        return created.data.id;
    };
    const signIn = async (view, name, secret) => {
        await view.goto(`${base}/Login`);
        await view.fill('[name="Input.Username"]', name);
        await view.fill('[name="Input.Password"]', secret);
        await Promise.all([view.waitForNavigation(), view.click('#login-form button[type=submit]')]);
        return new URL(view.url()).pathname;
    };

    await attempt('Nach dem erzwungenen Kennwortwechsel geht es weiter in die App', async () => {
        await addUser(`neu${stamp}`, { mustChangePassword: true });
        const other = await session(browser);
        try {
            const forced = await signIn(other.page, `neu${stamp}`, `Start-${stamp}-abc`);
            const out = await other.page.locator('form[action*="Logout"], a[href*="Logout"], [formaction*="Logout"]').count();
            await other.page.fill('[name="Input.CurrentPassword"]', `Start-${stamp}-abc`);
            await other.page.fill('[name="Input.NewPassword"]', `Neu-${stamp}-xyz9`);
            await other.page.fill('[name="Input.ConfirmPassword"]', `Neu-${stamp}-xyz9`);
            await Promise.all([other.page.waitForNavigation(), other.page.click('form.mat-form button[type=submit]')]);
            const path = new URL(other.page.url()).pathname;
            return forced === '/Account/ChangePassword' && path === '/' && out > 0 && await other.page.locator('#mf-tabs').count() === 1 || { forced, path, out };
        } finally {
            await other.context.close();
        }
    });

    await attempt('Die Eingabetaste speichert auch bei einem gesperrten Benutzer', async () => {
        const id = await addUser(`zu${stamp}`);
        const other = await session(browser);
        try {
            for (let round = 0; round < 5; round++) {
                await signIn(other.page, `zu${stamp}`, 'falsch');
            }
            await page.goto(`${base}/Admin/Users/Edit?id=${id}`);
            const locked = await page.locator('[formaction*=Unlock], [form*=unlock], form[action*=Unlock]').count();
            const field = page.locator('input[type=password]').first();
            await field.fill(`Frisch-${stamp}-abc`);
            await Promise.all([page.waitForNavigation(), field.press('Enter')]);
            await page.goto(`${base}/Admin/Users/Edit?id=${id}`);
            const unlock = page.locator('[formaction*=Unlock], [form*=unlock], form[action*=Unlock] button').first();
            if (await unlock.count()) {
                await Promise.all([page.waitForNavigation(), unlock.click()]);
            }
            const path = await signIn(other.page, `zu${stamp}`, `Frisch-${stamp}-abc`);
            return locked > 0 && path === '/' || { locked, path };
        } finally {
            await other.context.close();
        }
    });

    await attempt('Das dunkle Design der alten Version bleibt nach dem Update', async () => {
        const fresh = await browser.newContext({ colorScheme: 'light' });
        try {
            await fresh.addCookies([{ name: 'matfile.theme', value: 'dark', url: base }]);
            const view = await fresh.newPage();
            await view.goto(`${base}/Login`);
            const theme = await view.evaluate(() => ({ stored: localStorage.getItem('mat-theme'), used: document.documentElement.getAttribute('data-theme') }));
            return theme.stored === 'dark' && theme.used === 'dark' || theme;
        } finally {
            await fresh.close();
        }
    });
} catch (error) {
    check('Ablauf', false, error.message.split('\n').slice(0, 3).join(' | '));
    await picture(page, 'fall-abbruch');
} finally {
    await page.goto(base).catch(() => { });
    for (const id of users) {
        await api(page, 'DELETE', `/api/users/${id}`);
    }
    for (const id of Object.values(roots)) {
        await api(page, 'DELETE', `/api/roots/${id}`);
    }
    if (homeRoot) {
        await post('/api/fs/delete', { rootId: homeRoot, paths: [work] });
        const gone = await until(async () => !await has(homeRoot, work));
        await api(page, 'DELETE', `/api/roots/${homeRoot}`);
        check('Aufgeräumt', gone);
    }
    await browser.close();
    finish();
}
