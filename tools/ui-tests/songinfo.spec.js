// fork: the About the song widget against the web demo's made-up songs (tools/pages/demo.js); Genius and Gemini are never asked.
const { test, expect } = require('@playwright/test');

async function showPage(page, widgets) {
  await page.goto('/panel/');
  await page.evaluate((widgets) => {
    const cfg = JSON.parse(localStorage.getItem('pb-demo-config') || 'null') || {};
    localStorage.setItem('pb-demo-config', JSON.stringify({ ...cfg, pages: [{ id: 'test', title: 'Test', icon: '', enabled: true, widgets }], shortcuts: cfg.shortcuts || [] }));
  }, widgets);
  await page.reload();
}

test('the description shows with its sources and scrolls by itself', async ({ page }) => {
  const errors = [];
  page.on('pageerror', (e) => errors.push(String(e)));
  await showPage(page, [{ id: 's', type: 'songinfo', x: 0, y: 0, w: 6, h: 4, options: { scrollSpeed: 'xfast' } }]);
  const w = page.locator('.w-songinfo');
  await expect(w).toHaveClass(/si-ok/);
  await expect(w.locator('.si-credit')).toHaveText('Genius · Gemini');
  await expect(w.locator('.si-song')).toHaveText('Midnight Circuit · Neon Harbor');
  await expect(w.locator('.si-body p')).toHaveCount(4);
  await expect(w.locator('.si-body em').first()).toHaveText('Low Tide Lights');
  // after the pause at the top it goes down
  await expect.poll(() => w.locator('.si-list').evaluate((l) => l.scrollTop), { timeout: 8000 }).toBeGreaterThan(5);
  expect(errors).toEqual([]);
});

test('the song line can be turned off and the lookup too', async ({ page }) => {
  await showPage(page, [
    { id: 'a', type: 'songinfo', x: 0, y: 0, w: 6, h: 6, options: { showSong: false } },
    { id: 'b', type: 'songinfo', x: 6, y: 0, w: 6, h: 6, options: { lookup: false } },
  ]);
  const [a, b] = [page.locator('.w-songinfo').nth(0), page.locator('.w-songinfo').nth(1)];
  await expect(a).toHaveClass(/si-ok/);
  await expect(a.locator('.si-song')).toBeHidden();
  await expect(b).not.toHaveClass(/si-ok/);
  await expect(b.locator('.si-note')).toContainText('Genius');
});

test('the credit names only who wrote it, and a small widget keeps the title readable', async ({ page }) => {
  await showPage(page, [{ id: 's', type: 'songinfo', x: 0, y: 0, w: 2, h: 2 }]);
  const w = page.locator('.w-songinfo');
  await expect(w).toHaveClass(/si-ok/);
  // title and credit do not overlap in the smallest size
  const [t, c] = await Promise.all([w.locator('.w-title').boundingBox(), w.locator('.si-credit').boundingBox()]);
  expect(t.y + t.height <= c.y + 1 || t.x + t.width <= c.x + 1).toBeTruthy();
  const out = await page.evaluate(async () => {
    const { creditOf } = await import('./widgets/songinfo.js');
    return [creditOf({ source: 'genius' }), creditOf({ source: 'gemini' }), creditOf({ source: 'genius', translatedBy: 'google' }), creditOf({ source: 'gemini', translatedBy: 'gemini' })];
  });
  expect(out).toEqual(['Genius', 'Gemini', 'Genius · Google', 'Gemini']);
});
