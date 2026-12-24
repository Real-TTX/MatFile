// Bedient den Explorer wie ein Mensch: Speicherort anlegen, hochladen, umbenennen, kopieren, packen, bearbeiten, löschen.
//
//   node files.mjs --base http://localhost:2223 --user admin --password admin --storage /storage/sample
//
// --storage ist ein Ordner, den der Server beschreiben darf. Alles entsteht in einem eigenen Unterordner,
// der am Ende wieder verschwindet.
import { mkdtempSync, mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { api, base, check, finish, launch, login, picture, session, storage, until } from './browser.mjs';

const local = mkdtempSync(join(tmpdir(), 'matfile-ui-'));
mkdirSync(join(local, 'mappe', 'innen'), { recursive: true });
writeFileSync(join(local, 'a.txt'), 'Hallo A');
writeFileSync(join(local, 'b.txt'), 'Hallo B');
writeFileSync(join(local, 'mappe', 'eins.txt'), '1');
writeFileSync(join(local, 'mappe', 'innen', 'zwei.txt'), '2');

const name = `Oberfläche ${Date.now() % 100000}`;
const work = `ui-check-${Date.now()}`;

const browser = await launch();
const tab = await session(browser);
const { page, problems } = tab;
let rootId = null;

const list = async folder => {
    const result = await api(page, 'GET', `/api/fs/list?rootId=${rootId}&path=${encodeURIComponent([work, folder].filter(Boolean).join('/'))}`);
    return result.status === 200 ? result.data.entries.map(entry => entry.name) : [];
};
const has = async path => {
    const parts = path.split('/');
    const file = parts.pop();
    return (await list(parts.join('/'))).includes(file);
};
const content = async path => (await api(page, 'GET', `/api/fs/text?rootId=${rootId}&path=${encodeURIComponent(`${work}/${path}`)}`)).data?.content;

const row = text => page.locator('.mf-row', { has: page.locator('.mf-name__label', { hasText: new RegExp(`^${text.replaceAll('.', '\\.')}$`) }) });
const select = text => row(text).locator('.mf-col-modified').click();
const openFolder = async text => {
    await row(text).locator('.mf-name__label').dblclick();
    await page.locator('.mf-crumb[aria-current=page]', { hasText: text }).waitFor();
};
const menu = async (text, item) => {
    await row(text).locator('.mf-col-modified').click({ button: 'right' });
    await page.locator('.mat-menu__item:visible', { hasText: item }).first().click();
};
const dialog = () => page.locator('dialog[open]');
const pick = async (kind, files) => {
    await page.click('#mf-new');
    const [chooser] = await Promise.all([page.waitForEvent('filechooser'), page.click(`[data-mf-new=${kind}]`)]);
    await chooser.setFiles(files);
};

try {
    await login(tab);

    // Die Ansicht soll nicht davon abhängen, was zuletzt eingestellt war.
    const settings = (await api(page, 'GET', '/api/settings')).data;
    await api(page, 'PUT', '/api/settings', { ...settings, viewMode: 'list', sortKey: 'name', sortDir: 'asc', showDetails: false });

    // ---- Speicherort über die Verwaltung
    await page.goto(`${base}/Admin/Locations/Edit?returnUrl=%2F`);
    await page.fill('[name=Name]', name);
    await page.fill('[name=Path]', storage);
    await page.click('[data-location-test]');
    check('Verbindungstest meldet Erfolg', await until(() => page.locator('.mat-toast').count()));

    if (storage.startsWith('/')) {
        await page.click('[data-location-browse]');
        check('Ordnerauswahl zeigt den eingetragenen Ordner', await until(async () => (await dialog().innerText()).includes(storage)));
        await picture(page, 'browse');
        await dialog().locator('.mat-btn--primary').click();
        check('Ordnerauswahl übernimmt den Pfad', await page.inputValue('[name=Path]') === storage);
    }

    await Promise.all([page.waitForNavigation(), page.locator('#location-form button[type=submit]').first().click()]);
    check('Speichern führt zurück in die Dateien', new URL(page.url()).pathname === '/', page.url());
    rootId = (await api(page, 'GET', '/api/fs/roots')).data.find(root => root.name === name)?.id;
    check('Speicherort ist angelegt', !!rootId);
    check('Speicherort steht im Menü', await until(() => page.locator('#mf-tree', { hasText: name }).count()));

    await page.goto(`${base}/?root=${rootId}&path=`);
    await page.locator('#mf-bar').waitFor();

    // ---- Anlegen
    await page.click('#mf-new');
    await page.click('[data-mf-new=folder]');
    await dialog().locator('input').first().fill(work);
    await page.keyboard.press('Enter');
    await row(work).waitFor();
    await openFolder(work);
    check('Leerer Ordner sagt, was zu tun ist', await page.locator('.mat-empty').isVisible());

    await page.locator('#mf-bar .mf-cmd').nth(1).click();
    await page.keyboard.type('Ziel');
    await page.keyboard.press('Enter');
    check('Ordner anlegen', await until(() => has('Ziel')));

    await page.click('#mf-new');
    await page.click('[data-mf-new=file]');
    await dialog().locator('input').first().fill('notiz.md');
    await page.keyboard.press('Enter');
    check('Datei anlegen', await until(() => has('notiz.md')));
    check('Neue Textdatei öffnet den Editor', await until(() => page.locator('.mf-preview').isVisible()));
    await page.keyboard.press('Escape');
    await until(async () => !await page.locator('.mf-preview').isVisible());

    // ---- Hochladen
    await pick('upload', [join(local, 'a.txt'), join(local, 'b.txt')]);
    check('Dateien hochladen', await until(async () => await has('a.txt') && await has('b.txt')));

    await pick('upload-folder', join(local, 'mappe'));
    check('Ordner hochladen', await until(async () => await has('mappe/eins.txt') && await has('mappe/innen/zwei.txt')));

    writeFileSync(join(local, 'a.txt'), 'Hallo A, neu');
    await pick('upload', [join(local, 'a.txt'), join(local, 'b.txt')]);
    await dialog().waitFor();
    await picture(page, 'conflict');
    await dialog().locator('input[type=checkbox]').check();
    await dialog().locator('.mat-btn--primary, .mat-btn--danger').first().click();
    check('Überschreiben auf Nachfrage', await until(async () => await content('a.txt') === 'Hallo A, neu'));
    check('„Für alle“ fragt nur einmal', await dialog().count() === 0);

    await page.evaluate(() => {
        const data = new DataTransfer();
        data.items.add(new File(['x'], 'gezogen.txt'));
        for (const type of ['dragenter', 'dragover', 'drop']) {
            document.querySelector('#mf-content').dispatchEvent(new DragEvent(type, { bubbles: true, cancelable: true, dataTransfer: data }));
        }
    });
    check('Ablegen mit der Maus', await until(() => has('gezogen.txt')));

    // ---- Ordnen
    await row('b.txt').waitFor();
    await select('b.txt');
    await page.keyboard.press('F2');
    await dialog().waitFor();
    await page.keyboard.type('bericht');
    await page.keyboard.press('Enter');
    check('Umbenennen lässt die Endung stehen', await until(async () => await has('bericht.txt') && !await has('b.txt')));

    await row('bericht.txt').waitFor();
    await select('a.txt');
    await page.keyboard.press('Control+c');
    await openFolder('Ziel');
    await page.keyboard.press('Control+v');
    check('Kopieren und Einfügen', await until(async () => await has('Ziel/a.txt') && await has('a.txt')));

    await page.keyboard.press('Backspace');
    await row('bericht.txt').waitFor();
    await select('bericht.txt');
    await page.keyboard.press('Control+x');
    await openFolder('Ziel');
    await page.keyboard.press('Control+v');
    check('Ausschneiden und Einfügen', await until(async () => await has('Ziel/bericht.txt') && !await has('bericht.txt')));

    await page.keyboard.press('Backspace');
    await row('Ziel').waitFor();
    await menu('Ziel', 'Als ZIP packen');
    check('Packen', await until(async () => {
        if (await dialog().count()) {
            await page.keyboard.press('Enter');
        }
        return (await list('')).some(file => file.endsWith('.zip'));
    }));

    // ---- Suchen
    await page.fill('.mf-filter input', 'bericht');
    await page.keyboard.press('Enter');
    check('Suche findet in Unterordnern', await until(() => page.locator('.mf-hit', { hasText: 'bericht.txt' }).count()));
    check('Suche hat einen eigenen Tab', await page.locator('.mat-worktab').count() === 2);
    await page.locator('.mat-worktab__close').last().click();
    check('Tab schließen', await until(async () => await page.locator('.mat-worktab').count() === 1));

    // ---- Bearbeiten
    await page.fill('.mf-filter input', '');
    await row('notiz.md').locator('.mf-name__label').dblclick();
    await page.locator('.mf-preview button', { hasText: 'Bearbeiten' }).click();
    await page.keyboard.type('# Titel');
    await page.keyboard.press('Control+s');
    // Sofort schließen: es darf keine Rückfrage kommen, solange das Speichern noch läuft.
    await page.keyboard.press('Escape');
    check('Editor speichert', await until(async () => (await content('notiz.md'))?.trim() === '# Titel'));
    check('Schließen nach dem Speichern fragt nicht', await until(async () => !await page.locator('.mf-preview').isVisible()) && await dialog().count() === 0);

    // ---- Favorit, Kacheln, Details
    await menu('Ziel', 'Favoriten');
    check('Favorit steht im Menü', await until(() => page.locator('#mf-bookmark-list', { hasText: 'Ziel' }).count()));
    await page.locator('#mf-bookmark-list li', { hasText: 'Ziel' }).locator('.mf-bookmark__remove').click({ force: true });
    check('Favorit entfernen', await until(async () => await page.locator('#mf-bookmark-list', { hasText: 'Ziel' }).count() === 0));

    await page.click('[data-view=grid]');
    check('Kacheln', await until(() => page.locator('.mf-tile').count()));
    await page.click('[data-view=list]');
    await page.locator('#mf-bar [aria-label=Details]').click();
    check('Details', await until(() => page.locator('#mf-details').isVisible()));
    await page.locator('#mf-bar [aria-label=Details]').click();

    // ---- Löschen
    await select('gezogen.txt');
    await page.keyboard.press('Delete');
    await dialog().waitFor();
    check('Löschen fragt nach', await has('gezogen.txt'));
    await dialog().locator('.mat-btn--danger, .mat-btn--primary').last().click();
    check('Löschen', await until(async () => !await has('gezogen.txt')));
} catch (error) {
    check('Ablauf', false, error.message.split('\n').slice(0, 3).join(' | '));
    await picture(page, 'abbruch');
} finally {
    if (rootId) {
        await api(page, 'POST', '/api/fs/delete', { rootId, paths: [work] });
        await until(async () => (await api(page, 'GET', `/api/fs/list?rootId=${rootId}&path=${work}`)).status === 404);
        const removed = await api(page, 'DELETE', `/api/roots/${rootId}`);
        check('Aufgeräumt', removed.status === 204, String(removed.status));
    }

    // Die Abfrage nach dem gelöschten Ordner endet absichtlich mit 404.
    const unexpected = problems.filter(problem => !problem.includes(work));
    check('Keine Fehler im Browser', unexpected.length === 0, unexpected.join(' | '));

    rmSync(local, { recursive: true, force: true });
    await browser.close();
    finish();
}
