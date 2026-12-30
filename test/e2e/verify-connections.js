// Saved connections: the list in the browser, and what must never be in it.
//
// The stand-in CamusDB does not speak the result-set format, so a connect always ends "Disconnected".
// The checks therefore read which server the session points at, not whether the connection is green.
const { chromium } = require('playwright');
const { CONSOLE_URL, FAKE_CAMUS, createReporter, runSuite } = require('./config');

const LIST_KEY = 'camusdb.webconsole.connections';
const PASSWORD = 'SUPER-SECRET-PASSWORD-DO-NOT-STORE';

// The endpoint in appsettings.json. run.sh does not override it.
const CONFIGURED = 'http://localhost:5095';

const dialog = page => page.locator('.mud-dialog').last();
const row = (page, name) => page.locator('.connection-item').filter({ hasText: name });
const footer = page => page.locator('.console-footer').innerText();
const chip = page => page.locator('.connection-chip').innerText({ timeout: 2000 }).then(t => t.trim()).catch(() => null);
const alertText = page => dialog(page).locator('.mud-alert-message').last().innerText({ timeout: 4000 }).catch(() => '');
const storage = page => page.evaluate(() => JSON.stringify([{ ...localStorage }, { ...sessionStorage }]));
const list = page => page.evaluate(key => JSON.parse(localStorage.getItem(key) || '[]'), LIST_KEY);

/** Opens the list. A cold cache can cost the page its circuit (see README.md), so it loads again then. */
async function openList(page) {
    for (let attempt = 0; attempt < 4; attempt++) {
        await page.goto(CONSOLE_URL, { waitUntil: 'domcontentloaded' });
        await page.waitForTimeout(2500);
        await page.locator('.connections-btn').click({ timeout: 10000 }).catch(() => {});

        if (await page.locator('.new-connection-btn').waitFor({ timeout: 6000 }).then(() => true).catch(() => false))
            return;
    }

    throw new Error('the Connections dialog did not open');
}

runSuite(async () => {
    const { check, finish } = createReporter();
    const browser = await chromium.launch();
    const context = await browser.newContext();
    const page = await context.newPage();

    const field = (label) => dialog(page).getByLabel(label, { exact: true });
    const save = () => dialog(page).locator('.save-btn').click();

    await openList(page);
    await page.locator('.new-connection-btn').click();
    await field('Connection name').fill('staging');
    await field('User').fill('app');
    await dialog(page).locator('input[type=password]').first().fill(PASSWORD);

    await field('Endpoint').fill('http://169.254.169.254');
    await save();
    let alert = await alertText(page);
    check('an off-list endpoint is refused', /allowed endpoint list/i.test(alert), `alert was ${JSON.stringify(alert)}`);

    await field('Endpoint').fill(FAKE_CAMUS.replace('://', `://app:${PASSWORD}@`));
    await save();
    await page.waitForTimeout(500);
    alert = await alertText(page);
    check('a password inside the endpoint is refused', /cannot hold a user/i.test(alert), `alert was ${JSON.stringify(alert)}`);

    await field('Endpoint').fill(FAKE_CAMUS);
    await save();
    await row(page, 'staging').waitFor();
    const saved = await list(page);
    check('the connection is saved with its user', saved.length === 1 && saved[0].user === 'app', JSON.stringify(saved));
    check('the password is not in the storage of the browser', !(await storage(page)).includes(PASSWORD));

    await page.locator('.new-connection-btn').click();
    await field('Connection name').fill('Staging');
    await field('Endpoint').fill(FAKE_CAMUS);
    await save();
    alert = await alertText(page);
    check('a name is used once', /has the name/i.test(alert), `alert was ${JSON.stringify(alert)}`);

    // Without a user, Connect needs no password form.
    await field('Connection name').fill('open');
    await save();
    await row(page, 'open').getByRole('button', { name: 'Connect' }).click();
    await page.waitForTimeout(2500);
    check('Connect moves the session', (await footer(page)).includes(FAKE_CAMUS) && await chip(page) === 'open', await footer(page));

    await openList(page);
    check('a reload stays on the saved connection', (await footer(page)).includes(FAKE_CAMUS) && await chip(page) === 'open',
        await footer(page));

    const other = await context.newPage();
    await openList(other);
    check('a new browser tab starts on the configured server',
        (await footer(other)).includes(CONFIGURED) && await chip(other) === null, await footer(other));
    check('a new browser tab sees the list', await other.locator('.connection-item').count() === 2);
    await other.close();

    await row(page, 'staging').getByRole('button', { name: /^Edit/ }).click();
    await field('Connection name').fill('renamed');
    await save();
    await row(page, 'renamed').waitFor();
    check('an edit replaces the connection', (await list(page)).map(c => c.name).join() === 'open,renamed');

    await row(page, 'open').getByRole('button', { name: /^Delete/ }).click();
    await dialog(page).getByRole('button', { name: 'Delete', exact: true }).click();
    await row(page, 'open').waitFor({ state: 'detached' });
    check('a delete removes it, also from the tab', (await list(page)).length === 1 && await chip(page) === null);

    await browser.close();
    finish();
});
