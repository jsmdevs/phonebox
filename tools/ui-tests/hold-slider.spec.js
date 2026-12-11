const { test, expect } = require('@playwright/test');

// fork patch (widgets/hold-slider.js): every slider on the panel waits for the same hold as the media position bar
// (#881): a quick sideways swipe that starts on it turns the page; holding still first makes it a drag; a tap sets it.
test.use({ hasTouch: true });

test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => {
    const config = JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [],
      pages: [
        { id: 'one', title: 'One', widgets: [{ id: 'clock', type: 'clock', x: 0, y: 0, w: 12, h: 6 }] },
        { id: 'two', title: 'Two', widgets: [{ id: 'clock2', type: 'clock', x: 0, y: 0, w: 12, h: 6 }] },
      ],
    });
    localStorage.setItem('cfg', config);
    localStorage.setItem('pb-demo-config', config);
  });
  await page.goto('/panel/');
  await expect(page.locator('[data-id="one"]')).toBeVisible();
  await page.evaluate(() => {
    window.onAppPause(true);
    const r = document.createElement('input');
    Object.assign(r, { type: 'range', min: 0, max: 100, step: 1, value: 50, className: 'test-slide' });
    const css = document.createElement('style'); // classes, as the widgets style their sliders: the cover takes them
    css.textContent = '.test-slide{position:fixed;left:100px;top:120px;width:500px;height:26px;z-index:50}';
    document.head.append(css);
    window.__ev = [];
    for (const t of ['pointerdown', 'input', 'change', 'pointerup', 'pointercancel']) r.addEventListener(t, () => window.__ev.push(t + ':' + r.value));
    document.querySelector('[data-id="one"]').append(r);
    window.__r = r;
  });
  await expect(page.locator('.hold-slider-guard')).toHaveCount(1);
});

async function touch(page, from, to, { holdMs = 0, steps = 8 } = {}) {
  const cdp = await page.context().newCDPSession(page);
  const pt = (p) => [{ x: Math.round(p.x), y: Math.round(p.y), id: 1 }];
  await cdp.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: pt(from) });
  if (holdMs) await page.waitForTimeout(holdMs);
  for (let i = 1; i <= steps; i++) {
    await cdp.send('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: pt({ x: from.x + (to.x - from.x) * i / steps, y: from.y + (to.y - from.y) * i / steps }) });
    await page.waitForTimeout(16);
  }
  await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
  await cdp.detach();
}
const value = (page) => page.evaluate(() => window.__r.value);
const events = (page) => page.evaluate(() => window.__ev);
const scrolled = (page) => page.evaluate(() => document.getElementById('pager').scrollLeft);

test('the slider keeps its size inside its cover', async ({ page }) => {
  const box = await page.locator('input.test-slide').boundingBox();
  expect(Math.round(box.width)).toBe(500);
  expect(Math.round(box.height)).toBe(26);
});

test('a quick swipe that starts on a slider turns the page and leaves it alone', async ({ page }) => {
  await page.clock.install(); // the hold never arms on this clock
  await touch(page, { x: 550, y: 133 }, { x: 30, y: 133 });
  await page.waitForTimeout(400);
  expect(await value(page)).toBe('50');
  expect(await events(page)).toEqual([]);
  await expect.poll(() => scrolled(page)).toBeGreaterThan(0);
});

test('holding a slider still, then moving, drags it', async ({ page }) => {
  await touch(page, { x: 350, y: 133 }, { x: 580, y: 133 }, { holdMs: 400 });
  await expect.poll(async () => Number(await value(page))).toBeGreaterThan(90);
  const ev = await events(page);
  expect(ev[0]).toBe('pointerdown:50');
  expect(ev.some((e) => e.startsWith('change:'))).toBe(true);
  expect(ev.at(-1)).toMatch(/^pointerup:/);
  expect(await scrolled(page)).toBe(0);
});

test('a tap on a slider sets it there', async ({ page }) => {
  await page.touchscreen.tap(475, 133);
  await expect.poll(async () => Number(await value(page))).toBeGreaterThan(70);
  expect(Number(await value(page))).toBeLessThan(80);
});

test('a disabled slider ignores a tap', async ({ page }) => {
  await page.evaluate(() => { window.__r.disabled = true; });
  await page.touchscreen.tap(475, 133);
  await page.waitForTimeout(300);
  expect(await value(page)).toBe('50');
  expect(await events(page)).toEqual([]);
});
