// fork patch: Now playing at a low height keeps the cover, the track, the bar and the buttons, all inside the card, and
// each part can be hidden in one widget alone, with the rest closing up.
const { test, expect } = require('@playwright/test');

async function show(page, widgets) {
  await page.setViewportSize({ width: 914, height: 411 });
  await page.goto('/panel/style.css');
  await page.evaluate((widgets) => {
    localStorage.setItem('pb-demo-config', JSON.stringify({ display: { language: 'en' }, rules: [], shortcuts: [],
      pages: [{ id: 'm', title: 'Media', enabled: true, widgets: widgets.map((w, i) => ({ id: 'np' + i, type: 'media', x: 0, y: 0, w: 6, h: 2, options: {}, ...w })) }] }));
  }, widgets);
  await page.goto('/panel/');
  await expect(page.locator('.w-media').first()).toHaveClass(/playing/);
}

const OFF = { title: { showTitle: false }, source: { showSource: false }, progress: { showProgress: false } };

/** The visible parts of a card that stick out of it or lie on each other. */
const faults = (card) => card.evaluate((w) => {
  const c = w.getBoundingClientRect(), out = [];
  const parts = ['.art-wrap', '.m-title', '.m-artist', '.m-progress .bar', '[data-media=prev]', '[data-media=playpause]', '[data-media=next]', '.mute', '.vol-slide', '.vol-val', '.m-service svg']
    .map((s) => [s, w.querySelector(s)?.getBoundingClientRect()]).filter(([, r]) => r && r.width > 0 && r.height > 0);
  for (const [s, r] of parts) if (r.left < c.left || r.top < c.top || r.right > c.right || r.bottom > c.bottom) out.push(s + ' sticks out');
  for (let i = 0; i < parts.length; i++) for (let j = i + 1; j < parts.length; j++) {
    const [a, p] = parts[i], [b, q] = parts[j];
    // text boxes run to the end of the row under the logo, which has its own padding there
    if (b === '.m-service svg' && a.startsWith('.m-')) continue;
    if (Math.min(p.right, q.right) - Math.max(p.left, q.left) > 1.5 && Math.min(p.bottom, q.bottom) - Math.max(p.top, q.top) > 1.5) out.push(a + ' on ' + b);
  }
  return out;
});

test('a low card shows the cover, the track, the bar, the buttons and the volume', async ({ page }) => {
  await show(page, [{}]);
  for (const s of ['.art-wrap', '.m-title', '.m-artist', '.m-progress .bar', '[data-media=playpause]', '.volr', '.m-service svg'])
    await expect(page.locator('.w-media ' + s)).toBeVisible();
  await expect(page.locator('.w-media .times')).toBeHidden();
  expect(await faults(page.locator('.w-media'))).toEqual([]);
});

test('a part hidden in one widget stays in the other', async ({ page }) => {
  await show(page, [{ options: { showArt: false, showAlbum: false } }, { x: 6 }]);
  const [a, b] = [page.locator('.w-media').nth(0), page.locator('.w-media').nth(1)];
  await expect(a.locator('.art-wrap')).toBeHidden();
  await expect(b.locator('.art-wrap')).toBeVisible();
  await expect(b.locator('.m-artist')).toHaveText(/ · /);
  await expect(a.locator('.m-artist')).not.toHaveText(/ · /);
});

test('each option hides its part', async ({ page }) => {
  await show(page, [{ h: 4, options: { ...OFF.title, ...OFF.source, ...OFF.progress, showArtist: false } }]);
  for (const s of ['.m-title', '.m-app-name', '.m-service', '.m-progress']) await expect(page.locator('.w-media ' + s)).toBeHidden();
  await expect(page.locator('.w-media .m-artist')).toBeVisible(); // the album
  await expect(page.locator('.w-media .m-artist')).not.toHaveText(/ · /);
});

for (const [w, h] of [[6, 2], [4, 2], [6, 1], [6, 3], [6, 4], [12, 6]])
  test(`every combination of parts fits a ${w}x${h} card`, async ({ page }) => {
    test.setTimeout(120_000);
    await show(page, [{ w, h }]);
    const card = page.locator('.w-media');
    const classes = { art: 'no-art', title: 'no-title', source: 'no-source', progress: 'no-progress', volume: 'no-volume', buttons: 'btn-none' };
    const wrong = [];
    for (let mask = 0; mask < 128; mask++) {
      const on = (i) => !!(mask & (1 << i));
      const off = { art: on(0), title: on(1), sub: on(2), source: on(3), progress: on(4), volume: on(5), buttons: on(6) };
      await card.evaluate((el, { off, classes }) => {
        for (const [k, c] of Object.entries(classes)) el.classList.toggle('media-' + c, off[k]);
        el.classList.toggle('media-no-sub', off.sub);
        el.classList.toggle('media-no-text', off.title && off.sub);
        el.classList.toggle('media-no-controls', off.volume && off.buttons);
        el.querySelector('.m-service').style.display = off.source ? 'none' : '';
      }, { off, classes });
      const f = await faults(card);
      if (f.length) wrong.push(Object.keys(off).filter((k) => off[k]).join('+') + ': ' + f.join(', '));
    }
    expect(wrong).toEqual([]);
  });
