// Sieht sich jede Seite in vier Breiten an: nichts läuft seitlich über, nichts wirft Fehler, die Wege stimmen.
// Dazu die Sicht eines Benutzers ohne Verwaltungsrechte.
//
//   node pages.mjs --base http://localhost:2223 --user admin --password admin --storage /storage/sample [--shots ordner]
//
// --storage ist ein Ordner auf dem Server; er bekommt für die Dauer der Prüfung einen eigenen Speicherort.
import { api, base, check, finish, launch, login, picture, session, storage } from './browser.mjs';

const SIZES = [
    { name: 'pc', width: 1440, height: 900 },
    { name: 'schmal', width: 1000, height: 700 },
    { name: 'tablet', width: 820, height: 1180, touch: true, dark: true },
    { name: 'handy', width: 390, height: 844, touch: true }
];

const PAGES = ['/', '/Admin/Users', '/Admin/Users/Edit', '/Admin/Roles', '/Admin/Roles/Edit', '/Admin/Locations',
    '/Admin/Locations/Edit', '/Admin/Activity', '/Admin/MatCloud', '/Admin/System', '/Account/ChangePassword', '/Account/Devices'];

const browser = await launch();
const place = `Ansicht ${Date.now() % 1000000}`;
let rootId = 0;

/** Legt den Speicherort an, dessen Dateien jede Größe zeigt, und gibt zurück, wie man ihn wieder entfernt. */
async function addPlace() {
    const { context, page, language } = await session(browser);
    await login({ page, language });

    const answer = await api(page, 'POST', '/api/roots', { name: place, type: 'Local', path: storage, isEnabled: true, sortOrder: 99, access: [] });
    rootId = (await api(page, 'GET', '/api/fs/roots')).data.find(root => root.name === place)?.id;

    if (!rootId) {
        throw new Error(`Speicherort ${storage} lässt sich nicht anlegen: ${answer.status} ${answer.text}`);
    }

    return () => api(page, 'DELETE', `/api/roots/${rootId}`).finally(() => context.close());
}

async function look(size) {
    const tab = await session(browser, { ...size, language: size.name === 'pc' ? 'en' : 'de' });
    const { page, problems } = tab;
    await login(tab);

    for (const path of [...PAGES, `/Admin/Locations/Edit?id=${rootId}`, `/?root=${rootId}&path=`]) {
        await page.goto(base + path);
        await page.locator('h1, .mf-place, .mat-empty, .mf-row').first().waitFor();

        const over = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
        check(`${size.name}: ${path} passt in die Breite`, over <= 0, `${over} px zu breit`);
        await picture(page, `${size.name}${path.replace(String(rootId), 'ort').replace(/\W+/g, '-')}`);
    }

    // Der Inhalt beginnt oben - auch dort, wo das Menü zur Schublade wird.
    const top = await page.evaluate(() => document.querySelector('.mf-path').getBoundingClientRect().top);
    check(`${size.name}: Inhalt beginnt oben`, top < 140, `${top} px`);

    if (size.width <= 900) {
        const covered = () => page.evaluate(() => document.querySelector('.mat-nav').getBoundingClientRect().right > 0);
        check(`${size.name}: Menü ist zu`, !await covered());
        await page.locator('[data-nav-toggle]:visible, [data-nav-open]:visible').first().click();
        await page.waitForTimeout(500);
        check(`${size.name}: Menü geht auf`, await covered());
        await picture(page, `${size.name}-menue`);
    }

    check(`${size.name}: keine Fehler im Browser`, problems.length === 0, problems.join(' | '));
    await tab.context.close();
}

/** Ein Benutzer mit der Rolle „User“ sieht die Dateien, aber keine Verwaltung. */
async function limited() {
    const admin = await session(browser);
    await login(admin);

    const name = `ui${Date.now() % 1000000}`;
    const secret = `Ui-${Date.now()}-abc`;
    const roles = (await api(admin.page, 'GET', '/api/users')).data.roles;
    const created = await api(admin.page, 'POST', '/api/users', {
        username: name, displayName: 'Nur Dateien', newPassword: secret, isActive: true,
        mustChangePassword: false, roleIds: [roles.find(role => role.name === 'User').id]
    });

    const tab = await session(browser);
    try {
        await login(tab, name, secret);
        check('Ohne Rechte: kein Weg in die Verwaltung', await tab.page.locator('a[href^="/Admin"]').count() === 0);

        const answer = await tab.page.goto(`${base}/Admin/Users`);
        check('Ohne Rechte: Verwaltung antwortet mit 403', answer.status() === 403, String(answer.status()));
        check('Ohne Rechte: Seite führt zurück', await tab.page.locator('a[href="/"]').count() > 0);
        await picture(tab.page, 'kein-zugriff');
    } finally {
        await api(admin.page, 'DELETE', `/api/users/${created.data.id}`);
        await tab.context.close();
        await admin.context.close();
    }
}

let removePlace = null;

try {
    removePlace = await addPlace();
    await Promise.all([...SIZES.map(look), limited()]);
} catch (error) {
    check('Ablauf', false, error.message.split('\n').slice(0, 3).join(' | '));
} finally {
    await removePlace?.();
    await browser.close();
    finish();
}
