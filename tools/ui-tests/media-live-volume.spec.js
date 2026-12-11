const { test, expect } = require('@playwright/test');

// fork patch: Settings > "Now playing: change the volume while sliding". On, a held volume drag sends the level while
// the finger moves (one each 100 ms at most); off (the default), only once the slider stops, as before.
test.use({ hasTouch: true });

async function setup(page, live) {
  await page.addInitScript((live) => { window.__live = live;
    const config = JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [], display: { liveVolume: window.__live === true },
      pages: [
        { id: 'media-test', title: 'Media', widgets: [{ id: 'media', type: 'media', x: 0, y: 0, w: 12, h: 6 }] },
        { id: 'other', title: 'Other', widgets: [{ id: 'clock', type: 'clock', x: 0, y: 0, w: 12, h: 6 }] },
      ],
    });
    localStorage.setItem('cfg', config);
    localStorage.setItem('pb-demo-config', config);
  }, live);
  await page.goto('/panel/');
  await expect(page.locator('[data-id="media-test"] .w-media')).toBeVisible();
  await page.evaluate(() => {
    window.onAppPause(true);
    window.__calls = [];
    const original = window.fetch;
    window.fetch = (url, opts = {}) => {
      const u = String(url);
      if (u.includes('/media/seek') || u.includes('/volume?level=')) {
        window.__calls.push(u);
        return Promise.resolve(new Response('{"ok":true}', { headers: { 'Content-Type': 'application/json' } }));
      }
      return original(url, opts);
    };
  });
  await page.evaluate(async () => {
    const main = await import('/panel/main.js');
    main.applyState({ ts: 9e12, evSeq: 0, media: { app: 'Spotify', title: 'T', artist: 'A', album: '', playing: true, posMs: 30000, durMs: 200000, canSeek: true, ageMs: 0 },
      audio: { volume: 40, muted: false, canControl: true } });
  });
}

const calls = (page, part) => page.evaluate((p) => window.__calls.filter((u) => u.includes(p)), part);
const center = async (locator, fx = 0.5) => { const b = await locator.boundingBox(); return { x: b.x + b.width * fx, y: b.y + b.height / 2 }; };

async function touch(page, from, to, { holdMs = 0, steps = 8, during = null } = {}) {
  const cdp = await page.context().newCDPSession(page);
  const pt = (p) => [{ x: Math.round(p.x), y: Math.round(p.y), id: 1 }];
  await cdp.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: pt(from) });
  if (during) await during();
  if (holdMs) await page.waitForTimeout(holdMs);
  for (let i = 1; i <= steps; i++) {
    await cdp.send('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: pt({ x: from.x + (to.x - from.x) * i / steps, y: from.y + (to.y - from.y) * i / steps }) });
    await page.waitForTimeout(16);
  }
  await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
  await cdp.detach();
}

const guard = (page) => page.locator('[data-id="media-test"] .w-media .vol-guard');
const levels = async (page) => (await calls(page, '/volume?level=')).map((u) => Number(new URL(u, 'http://x').searchParams.get('level')));
const slowDrag = async (page) => touch(page, await center(guard(page), 0.1), await center(guard(page), 0.9), { holdMs: 400, steps: 20 });

test('off: a slow held drag sends the level once the slider stops', async ({ page }) => {
  await setup(page, false);
  await slowDrag(page);
  await page.waitForTimeout(400);
  const l = await levels(page);
  expect(l).toHaveLength(1);
  expect(l[0]).toBeGreaterThan(80);
});

test('on: a slow held drag sends the level while the finger moves, ending where it lifted', async ({ page }) => {
  await setup(page, true);
  await slowDrag(page);
  await page.waitForTimeout(400);
  const l = await levels(page);
  expect(l.length).toBeGreaterThan(2);
  expect(l.at(-1)).toBeGreaterThan(80);
  expect(l[0]).toBeLessThan(l.at(-1));
});

test('turned on after a drag with it off, without reloading: still sends while moving, and a tap still works', async ({ page }) => {
  await setup(page, false);
  await slowDrag(page);
  await page.waitForTimeout(400);
  expect(await levels(page)).toHaveLength(1);
  await page.evaluate(async () => { const m = await import('/panel/main.js'); m.cfg.display = { ...m.cfg.display, liveVolume: true }; });
  await page.evaluate(() => { window.__calls = []; });
  await slowDrag(page);
  await page.waitForTimeout(400);
  expect((await levels(page)).length).toBeGreaterThan(2);
  await page.evaluate(() => { window.__calls = []; });
  await page.touchscreen.tap(...Object.values(await center(guard(page), 0.5)));
  await expect.poll(async () => (await levels(page)).length).toBe(1);
});
