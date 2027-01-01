const { test, expect } = require('@playwright/test');

// Fork patch: the Fans widget (widgets/fans.js), from pc.fans, and its list in Settings.
const BOARD = [{ id: 'Chasis1', name: 'Chasis1', rpm: 878, max: 1756 }, { id: 'CPU', name: 'CPU', rpm: 1915, max: 1915 }, { id: 'CPU_OPT', name: 'CPU_OPT', rpm: 700 }];
const GPU = { id: 'gpu:0', name: 'RTX 3050', rpm: 1429, pct: 30 };

async function open(page, options, path = '/panel/') {
  await page.addInitScript((fans) => { window.__demoFans = fans; }, { board: 'ok', list: [...BOARD, GPU] });
  await page.goto('/panel/style.css');
  await page.evaluate((options) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts: [], display: { language: 'en' },
      pages: [{ id: 'f', title: 'Fans', widgets: [{ id: 'a', type: 'fans', x: 0, y: 0, w: 8, h: 4, options }] }] }));
  }, options);
  await page.goto(path);
}
const texts = (page, part) => page.locator(`.fansw-i ${part}`).allTextContents();
const angle = (page, i) => page.locator('.fansw-blades').nth(i).evaluate((e) => parseFloat(e.style.transform.slice(7)));

for (const design of ['spin', 'bars']) {
  test(`${design}: every fan with its name, share and speed`, async ({ page }) => {
    await open(page, { design });
    await expect(page.locator('.fansw-n')).toHaveText(['Chasis 1', 'CPU', 'CPU_OPT', 'Graphics card']);
    expect(await texts(page, '.fansw-p')).toEqual(['50%', '100%', '–', '30%']);
    expect((await texts(page, '.fansw-r'))[0]).toBe('878 RPM');
    await expect(page.locator('.fansw .w-sub')).toHaveText('1 at full speed');
  });
}

test('a typed name and top speed win, and a hidden fan is left out', async ({ page }) => {
  await open(page, { fans: { Chasis1: { name: 'Front', max: 1000 }, CPU: { hide: true }, CPU_OPT: { max: 1400 } } });
  await expect(page.locator('.fansw-n')).toHaveText(['Front', 'CPU_OPT', 'Graphics card']);
  expect(await texts(page, '.fansw-p')).toEqual(['88%', '50%', '30%']);
});

test('a fan that stops runs down to a stand, the others keep turning', async ({ page }) => {
  await open(page, {});
  await expect.poll(() => angle(page, 0)).not.toBeNaN();
  await page.waitForTimeout(1500);
  await page.evaluate(() => { window.__demoFans.list[0].rpm = 0; });
  await expect(page.locator('.fansw-i').first()).toHaveClass(/off/);
  const half = await page.locator('.fansw-r').first().textContent();
  expect(half).toMatch(/RPM/); // still running down
  await expect(page.locator('.fansw-r').first()).toHaveText('stopped', { timeout: 10_000 });
  const [a, b] = [await angle(page, 0), await angle(page, 1)];
  await page.waitForTimeout(300);
  expect(await angle(page, 0)).toBe(a);
  expect(await angle(page, 1)).not.toBe(b);
});

test('without HWiNFO the board fans say so, the graphics card stays', async ({ page }) => {
  await open(page, {});
  await expect(page.locator('.fansw-i')).toHaveCount(4);
  await page.evaluate((gpu) => { window.__demoFans = { board: 'closed', list: [gpu] }; }, GPU);
  await expect(page.locator('.fansw .w-sub')).toHaveText('HWiNFO is closed');
  await expect(page.locator('.fansw-r')).toHaveText(['no data', 'no data', 'no data', '1,429 RPM']);
});

test('a lost computer runs every fan down', async ({ page }) => {
  await open(page, {});
  await page.waitForTimeout(1500);
  await page.evaluate(async () => { const m = await import('/panel/main.js'); window.fetch = () => Promise.reject(new TypeError('down')); m.setOnline(false); });
  await expect(page.locator('.fansw .w-sub')).toHaveText('PC not connected');
  const a = await angle(page, 0);
  await page.waitForTimeout(200);
  expect(await angle(page, 0)).not.toBe(a);
  await page.waitForTimeout(8000);
  const b = await angle(page, 0);
  await page.waitForTimeout(300);
  expect(await angle(page, 0)).toBe(b);
});

test('the settings list saves only what was changed', async ({ page }) => {
  await open(page, {}, '/settings/');
  await page.locator('#canvas .wb').first().click();
  await expect(page.locator('[data-fan]')).toHaveCount(4);
  await page.getByLabel('Top speed (RPM): Chasis1').fill('1800');
  await page.getByLabel('Name: CPU', { exact: true }).fill('Cooler');
  await page.getByLabel('Show: CPU_OPT').uncheck();
  const saved = () => page.evaluate(() => cfg.pages[0].widgets[0].options.fans);
  expect(await saved()).toEqual({ Chasis1: { max: 1800 }, CPU: { name: 'Cooler' }, CPU_OPT: { hide: true } });
  await page.getByLabel('Top speed (RPM): Chasis1').fill('');
  expect(await saved()).toEqual({ CPU: { name: 'Cooler' }, CPU_OPT: { hide: true } });
});
