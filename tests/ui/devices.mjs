// Ein Gerät meldet sich über den Browser an, wie es die App auf dem iPhone tut: Frage, erlauben, ablehnen, Liste, trennen -
// auf PC, Tablet und Handy, hell und dunkel.
//
//   node devices.mjs --base http://localhost:2223 --user admin --password admin [--shots ordner]
import { base, check, finish, launch, login, password, picture, session, user } from './browser.mjs';

const SIZES = [
    { name: 'pc', width: 1440, height: 900, language: 'en' },
    { name: 'tablet', width: 820, height: 1180, touch: true, dark: true, language: 'de' },
    { name: 'handy', width: 390, height: 844, touch: true, language: 'de' }
];

const post = async (path, body, key) => {
    const answer = await fetch(`${base}/api/apps/v1/device/${path}`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', ...(key ? { Authorization: `Bearer ${key}` } : {}) },
        body: body ? JSON.stringify(body) : undefined
    });
    const text = await answer.text();
    return { status: answer.status, data: text ? JSON.parse(text) : null };
};

const browser = await launch();

async function look(size) {
    const tab = await session(browser, size);
    const { page, problems } = tab;
    const device = `iPhone ${size.name}`;
    const narrow = () => page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
    const row = page.locator('[data-device]', { hasText: device });

    // Wer noch nicht angemeldet ist, kommt nach der Anmeldung zur Frage zurück.
    const start = (await post('start', { client: 'matdrive-ios', deviceName: device })).data;
    await page.goto(start.verificationUrl);
    await page.fill('[name="Input.Username"]', user);
    await page.fill('[name="Input.Password"]', password);
    await Promise.all([page.waitForNavigation(), page.click('#login-form button[type=submit]')]);
    check(`${size.name}: nach der Anmeldung steht die Frage da`, await page.locator('[data-device-question]').count() === 1, page.url());

    // Neu anmelden, damit die Sprache dieser Größe gilt.
    await tab.context.clearCookies();
    await login(tab);
    await page.goto(start.verificationUrl);
    check(`${size.name}: derselbe Code wie in der App`, (await page.locator('[data-device-code]').innerText()).trim() === start.userCode);
    check(`${size.name}: die Frage nennt App und Gerät`, /MatDrive \(iOS\)[\s\S]*iPhone/.test(await page.locator('[data-device-question]').innerText()));
    check(`${size.name}: die Frage passt in die Breite`, await narrow() <= 0);
    await picture(page, `geraet-frage-${size.name}`);
    check(`${size.name}: die App wartet noch`, (await post('poll', { deviceCode: start.deviceCode })).status === 202);

    await Promise.all([page.waitForNavigation(), page.click('button[value=allow]')]);
    const done = await post('poll', { deviceCode: start.deviceCode });
    check(`${size.name}: die App bekommt ihren Schlüssel`, done.status === 200 && done.data.token.startsWith('mdk_'), String(done.status));
    await page.goto(`${base}/Account/Devices`);
    await row.waitFor();
    check(`${size.name}: die Liste passt in die Breite`, await narrow() <= 0);
    await picture(page, `geraete-${size.name}`);

    // Ablehnen, über den eingetippten Code (klein und ohne Strich).
    const other = (await post('start', { client: 'matdrive-ios', deviceName: 'Fremd' })).data;
    await page.fill('#mat-device-code', other.userCode.toLowerCase().replace('-', ''));
    await Promise.all([page.waitForNavigation(), page.press('#mat-device-code', 'Enter')]);
    await Promise.all([page.waitForNavigation(), page.click('button[value=refuse]')]);
    check(`${size.name}: abgelehnt ist abgelehnt`, (await post('poll', { deviceCode: other.deviceCode })).status === 403);

    // Ein Code, den es nicht gibt.
    await page.goto(`${base}/Account/Devices?code=AAAA-0000`);
    check(`${size.name}: ein alter Code sagt es`, await page.locator('[data-device-result][role=alert]').count() === 1);

    // Trennen fragt nach.
    await row.locator('button[value=disconnect]').click();
    const confirm = page.locator('dialog[open], .mat-dialog:visible').first();
    await confirm.waitFor();
    await picture(page, `geraet-trennen-${size.name}`);
    await Promise.all([page.waitForNavigation(), confirm.locator('.mat-btn--danger, .mat-btn--primary').last().click()]);
    check(`${size.name}: getrennt`, await row.count() === 0);
    check(`${size.name}: der Schlüssel gilt nicht mehr`, (await post('logout', null, done.data.token)).status === 401);

    check(`${size.name}: keine Fehler im Browser`, problems.length === 0, problems.join(' | '));
    await tab.context.close();
}

try {
    await Promise.all(SIZES.map(look));
} catch (error) {
    check('Ablauf', false, error.message.split('\n').slice(0, 3).join(' | '));
} finally {
    await browser.close();
    finish();
}
