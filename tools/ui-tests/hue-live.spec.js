const { test, expect } = require('@playwright/test');

// fork patch: Settings > Philips Hue > "Change the brightness while sliding". On, a held brightness slider sends the
// level while it moves (spaced out); off (the default), only one command when the finger lifts, as before.
test.use({ hasTouch: true });

async function open(page, live) {
  await page.addInitScript((live) => {
    const config = JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [], ...(live === null ? {} : { hue: { liveBrightness: live } }),
      pages: [{ id: 'hue', title: 'Hue', widgets: [{ id: 'h', type: 'hue', x: 0, y: 0, w: 12, h: 6, options: { show: 'lights', colours: false } }] }],
    });
    localStorage.setItem('cfg', config);
    localStorage.setItem('pb-demo-config', config);
  }, live);
  await page.goto('/panel/');
  await expect(page.locator('input.huew-slide').first()).toBeVisible();
  await page.evaluate(() => {
    window.onAppPause(true);
    window.__sets = [];
    const original = window.fetch;
    window.fetch = (url, opts) => { if (String(url).includes('/hue/set')) window.__sets.push(String(url)); window.__at = (window.__at || []).concat(performance.now()); return original(url, opts); };
  });
}

async function holdDrag(page, from, to, steps = 20) {
  const cdp = await page.context().newCDPSession(page);
  const pt = (p) => [{ x: Math.round(p.x), y: Math.round(p.y), id: 1 }];
  await cdp.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: pt(from) });
  await page.waitForTimeout(400);
  for (let i = 1; i <= steps; i++) {
    await cdp.send('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: pt({ x: from.x + (to.x - from.x) * i / steps, y: from.y }) });
    await page.waitForTimeout(60);
  }
  await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
  await cdp.detach();
}
const sets = (page) => page.evaluate(() => window.__sets);

async function drag(page) {
  const b = await page.locator('input.huew-slide').first().boundingBox();
  await holdDrag(page, { x: b.x + b.width * 0.2, y: b.y + b.height / 2 }, { x: b.x + b.width * 0.9, y: b.y + b.height / 2 });
  await page.waitForTimeout(800);
}

for (const live of [null, false]) {
  test(`off (${live === null ? 'not set' : 'unticked'}): one command, when the finger lifts`, async ({ page }) => {
    await open(page, live);
    await drag(page);
    const s = await sets(page);
    expect(s).toHaveLength(1);
    expect(Number(new URL(s[0], 'http://x').searchParams.get('bri'))).toBeGreaterThan(80);
  });
}

test('on: the level goes while the finger moves, spaced out, and the last one is where it lifted', async ({ page }) => {
  await open(page, true);
  await drag(page);
  const s = await sets(page);
  expect(s.length).toBeGreaterThan(2);
  // while moving: no closer than one each 200 ms (the lift's own command may follow sooner)
  const at = await page.evaluate(() => window.__at);
  for (let i = 1; i < at.length - 1; i++) expect(at[i] - at[i - 1]).toBeGreaterThan(190);
  expect(Number(new URL(s.at(-1), 'http://x').searchParams.get('bri'))).toBeGreaterThan(80);
});
