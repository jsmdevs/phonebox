// Fork: new widgets carry a pill in the layout editor's list and have their own chip. A type this browser did not know
// is new by itself; it stops being new once it is on a page, or 14 days after the list first showed it.
const { test, expect } = require('@playwright/test');

const KEY = 'pb-new-widgets', DAY = 86400000;

async function open(page, { widgets = [], before = {}, language = 'en' } = {}) {
  await page.setViewportSize({ width: 1300, height: 2000 });
  await page.goto('/panel/style.css');
  await page.evaluate(({ widgets, before, language }) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ display: { language, theme: 'default', idleReturnSec: 0 }, pages: [{ id: 'p1', title: 'One', widgets }] }));
    for (const [k, v] of Object.entries(before)) localStorage.setItem(k, JSON.stringify(v));
  }, { widgets, before, language });
  await page.goto('/settings/#pages');
  await expect(page.locator('#palette .pal').first()).toBeVisible();
}

const row = (page, type) => page.locator(`#palette .pal[data-type="${type}"]:not([data-sect])`);
const pill = (page, type) => row(page, type).locator('.new-pill');
const chip = (page) => page.locator('#palChips .pal-chip', { hasText: /^(New|Nuevos)\s*\d+$/ });
const saved = (page) => page.evaluate((k) => JSON.parse(localStorage.getItem(k)), KEY);
/** What a browser that knows every widget but these has saved. */
async function knowing(page, missing, fresh = {}) {
  await open(page);
  const { known } = await saved(page);
  return { [KEY]: { known: known.filter((type) => !missing.includes(type)), fresh } };
}

test('the first visit marks the latest widgets, in the fork\'s colour or upstream\'s, and no others', async ({ page }) => {
  await open(page, { widgets: [{ id: 'g', type: 'games', x: 0, y: 0, w: 4, h: 3 }] });
  await expect(pill(page, 'gamebar')).toHaveClass(/fork/);
  await expect(pill(page, 'numpad')).toHaveText('New');
  await expect(pill(page, 'numpad')).not.toHaveClass(/fork/);
  await expect(pill(page, 'games')).toHaveCount(0); // already on a page
  await expect(pill(page, 'clock')).toHaveCount(0);
});

test('a pill that had already gone before does not come back', async ({ page }) => {
  await open(page, { before: { 'pb-new-seen': { binds: ['fork:widget:numpad'], slugs: [] } } });
  await expect(pill(page, 'numpad')).toHaveCount(0);
  await expect(pill(page, 'lights')).toHaveCount(1);
});

test('a widget type this browser did not know is new by itself, and the chip shows only the new ones', async ({ page }) => {
  await open(page, { before: await knowing(page, ['weather', 'clock']) });
  await expect(pill(page, 'weather')).toHaveCount(1);
  await expect(page.locator('#palette .new-pill')).toHaveCount(2);
  await expect(chip(page).locator('.pal-chip-n')).toHaveText('2');
  await chip(page).click();
  await expect(page.locator('#palette .pal')).toHaveCount(2);
});

test('adding it takes the pill away for good, and the chip goes with the last one', async ({ page }) => {
  await open(page, { before: await knowing(page, ['clock']) });
  await chip(page).click();
  await row(page, 'clock').click();
  await expect(chip(page)).toHaveCount(0);
  await expect(page.locator('#palette .new-pill')).toHaveCount(0);
  expect(await page.locator('#palette .pal').count()).toBeGreaterThan(50); // back to the whole list
  expect((await saved(page)).fresh).toEqual({});
});

test('it lasts 14 days from the first time the list shows it', async ({ page }) => {
  const before = await knowing(page, ['weather'], {});
  await open(page, { before });
  await expect.poll(async () => (await saved(page)).fresh.weather).toBeGreaterThan(0);
  const now = Date.now();
  before[KEY].known.push('weather');
  before[KEY].fresh = { weather: now - 15 * DAY, clock: now - 13 * DAY };
  await open(page, { before });
  await expect(pill(page, 'clock')).toHaveCount(1);
  await expect(pill(page, 'weather')).toHaveCount(0);
});

test('the pills stay when the settings redraw their own', async ({ page }) => {
  await open(page);
  await page.evaluate(() => renderNewBadges());
  await expect(pill(page, 'numpad')).toHaveCount(1);
});

test('Spanish', async ({ page }) => {
  await open(page, { language: 'es' });
  await expect(pill(page, 'numpad')).toHaveText('Nuevo');
  await expect(chip(page)).toContainText('Nuevos');
});
