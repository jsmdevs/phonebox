const { test, expect } = require('@playwright/test');

// Settings › Now playing (#1826): which of the computer's apps Now playing follows. The apps offered come from the agent
// (GET /api/media-apps, answered on the local port only; the demo's are Spotify and Chrome); the choice is one for the
// agent, shown next to a Now playing widget's Source.
async function openCard(page, mediaApps) {
  await page.goto('/panel/style.css');
  await page.evaluate((m) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ display: { language: 'en', theme: 'default' }, pages: [], ...(m ? { mediaApps: m } : {}) }));
  }, mediaApps);
  await page.goto('/settings/#s/data/mediaArtwork');
  await expect(page.locator('#mediaArtworkCard')).toBeVisible();
}

// fork: every app met so far is listed with a switch, on while Now playing takes it, instead of upstream's checkboxes
const flip = (page, i) => page.locator('#mediaAppsList label.switch').nth(i).click();

test('each source has a switch: off leaves it out, back on takes it again', async ({ page }) => {
  await openCard(page);
  await expect(page.locator('#mediaAppsMode')).toHaveValue('all');
  await expect(page.locator('#mediaAppsChoose')).toBeHidden();
  const boxes = page.locator('#mediaAppsList input[type=checkbox]');
  await expect(boxes).toHaveCount(2);
  await expect(page.locator('#mediaAppsList')).toContainText('Spotify');
  await expect(boxes.first()).toBeChecked();
  await flip(page, 0);
  expect(await page.evaluate(() => cfg.mediaApps)).toEqual({ mode: 'except', apps: ['Spotify.exe'] });
  await expect(page.locator('#mediaAppsMode')).toHaveValue('except');
  await expect(boxes.first()).not.toBeChecked();
  await expect(boxes.nth(1)).toBeChecked();
  await flip(page, 0);
  expect(await page.evaluate(() => cfg.mediaApps)).toEqual({ mode: 'all', apps: [] });
  await expect(boxes.first()).toBeChecked();
});

test('with "only", a switch puts its source on the list and takes it off', async ({ page }) => {
  await openCard(page, { mode: 'only', apps: ['chrome'] });
  const boxes = page.locator('#mediaAppsList input[type=checkbox]');
  await expect(boxes).toHaveCount(2);
  await expect(boxes.nth(0)).not.toBeChecked();
  await expect(boxes.nth(1)).toBeChecked();
  await flip(page, 0);
  expect(await page.evaluate(() => cfg.mediaApps.apps)).toEqual(['chrome', 'Spotify.exe']);
  await flip(page, 1);
  expect(await page.evaluate(() => cfg.mediaApps)).toEqual({ mode: 'only', apps: ['Spotify.exe'] });
});

test('a source that is closed stays in the list, with the day it was last seen', async ({ page }) => {
  await page.addInitScript(() => {
    const own = Object.getOwnPropertyDescriptor(window, 'fetch')?.value;
    let real = own;
    const wrap = (f) => (url, init) => String(url).endsWith('/api/media/apps')
      ? Promise.resolve(new Response(JSON.stringify({ apps: [{ key: 'chrome', name: 'Chrome', now: true }, { key: 'Spotify.exe', name: 'Spotify', now: false, last: 1798000000000 }] }), { headers: { 'Content-Type': 'application/json' } }))
      : f.call(window, url, init);
    Object.defineProperty(window, 'fetch', { configurable: true, get: () => wrap(real), set: (f) => { real = f; } });
  });
  await openCard(page);
  const rows = page.locator('#mediaAppsList .row');
  await expect(rows).toHaveCount(2);
  await expect(rows.nth(0)).toContainText('open now');
  await expect(rows.nth(1)).toContainText('last seen on');
});

test('"only" with nothing checked says every app counts, and an app can be added by name', async ({ page }) => {
  await openCard(page, { mode: 'only', apps: [] });
  await expect(page.locator('#mediaAppsEmpty')).toBeVisible();
  await page.fill('#mediaAppsName', '  VLC  ');
  await page.click('#mediaAppsAdd');
  await expect(page.locator('#mediaAppsEmpty')).toBeHidden();
  expect(await page.evaluate(() => cfg.mediaApps.apps)).toEqual(['VLC']);
  // one already listed, whatever its case, is not listed twice; an app chosen earlier stays offered while it isn't running
  await page.fill('#mediaAppsName', 'vlc');
  await page.press('#mediaAppsName', 'Enter');
  expect(await page.evaluate(() => cfg.mediaApps.apps)).toEqual(['VLC']);
  await expect(page.locator('#mediaAppsList input[type=checkbox]')).toHaveCount(3);
});

test('an app started while the choice is open shows up in it', async ({ page }) => {
  await openCard(page, { mode: 'except', apps: [] });
  await expect(page.locator('#mediaAppsList input[type=checkbox]')).toHaveCount(2);
  await page.evaluate(() => {
    const fetch = window.fetch;
    window.fetch = (url, init) => String(url).endsWith('/api/media-apps')
      ? Promise.resolve(new Response(JSON.stringify({ apps: [{ key: 'Spotify.exe', name: 'Spotify' }, { key: 'chrome', name: 'Chrome' }, { key: 'vlc', name: 'VLC' }] }), { headers: { 'Content-Type': 'application/json' } }))
      : fetch(url, init);
  });
  await expect(page.locator('#mediaAppsList input[type=checkbox]')).toHaveCount(3, { timeout: 10_000 });
});

test('a mode written in another case is read as the agent reads it', async ({ page }) => {
  await openCard(page, { mode: ' ONLY ', apps: ['VLC'] });
  await expect(page.locator('#mediaAppsMode')).toHaveValue('only');
  await expect(page.locator('#mediaAppsChoose')).toBeVisible();
});

test('the list stops at 40 apps', async ({ page }) => {
  await openCard(page, { mode: 'except', apps: Array.from({ length: 40 }, (_, i) => `app${i}`) });
  await expect(page.locator('#mediaAppsFull')).toBeVisible();
  await expect(page.locator('#mediaAppsAdd')).toBeDisabled();
});

test('a Now playing widget says next to Source which apps count, with the way to the card', async ({ page }) => {
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ display: { language: 'en', theme: 'default' }, mediaApps: { mode: 'except', apps: ['chrome', 'MSEdge'] },
      pages: [{ id: 'p1', title: 'Music', enabled: true, widgets: [{ id: 'w1', type: 'media', x: 0, y: 0, w: 6, h: 4, options: { source: 'auto' } }] }] }));
  });
  await page.goto('/settings/#pages');
  await page.waitForFunction(() => cfg?.pages?.length); // the page has read its config
  await page.evaluate(() => { selPage = 0; selWidget = 0; renderInspector(); });
  const line = page.locator('#inspector p.hint', { hasText: 'Apps on this computer' });
  await expect(line).toContainText('all but the chosen ones (2)');
  await line.locator('a').click();
  await expect(page.locator('#mediaArtworkCard')).toBeVisible();
});

test('Kodi: the fields come with the switch, and the saved password belongs to its address', async ({ page }) => {
  await openCard(page);
  await expect(page.locator('#kodiFields')).toBeHidden();
  await page.locator('label.switch', { has: page.locator('[data-bind="kodi.enabled"]') }).click();
  await expect(page.locator('#kodiFields')).toBeVisible();
  await expect(page.locator('#kodiPort')).toHaveValue('8080');
  await page.fill('#kodiHost', 'http://kodi');
  await page.click('#kodiTest');
  await expect(page.locator('#kodiState')).toHaveText('Enter the name or the address of a computer on your local network, without http://');
  await page.fill('#kodiHost', '192.168.1.20');
  await expect(page.locator('#kodiState')).toHaveText('');
  await page.click('#kodiTest');
  await expect(page.locator('#kodiState')).toHaveText('Kodi answers.');
  await page.fill('#kodiUser', 'kodi');
  await page.fill('#kodiPassword', 'demo-word');
  await page.click('#save');
  await expect.poll(() => page.evaluate(() => JSON.parse(localStorage.getItem('pb-demo-config')).kodi?.password)).toBe('demo-word');

  await page.reload();
  await expect(page.locator('#kodiPassword')).toHaveValue('');
  await expect(page.locator('#kodiPassword')).toHaveAttribute('placeholder', '••••••••');
  await expect(page.locator('#kodiPasswordAgain')).toBeHidden();
  await page.fill('#kodiHost', '192.168.1.21');
  await expect(page.locator('#kodiPasswordAgain')).toBeVisible();
  await page.fill('#kodiHost', '192.168.1.20');
  await expect(page.locator('#kodiPasswordAgain')).toBeHidden();
  await page.click('#kodiPasswordRemove');
  expect(await page.evaluate(() => cfg.kodi.password)).toBe('');
});

test('Sonos: the address comes with the switch, and Test says what is wrong with it', async ({ page }) => {
  await openCard(page);
  await expect(page.locator('#sonosFields')).toBeHidden();
  await page.locator('label.switch', { has: page.locator('[data-bind="sonos.enabled"]') }).click();
  await expect(page.locator('#sonosFields')).toBeVisible();
  const says = async (host, text) => {
    await page.fill('#sonosHost', host);
    await expect(page.locator('#sonosState')).toHaveText(''); // an answer for another address is gone
    await page.click('#sonosTest');
    await expect(page.locator('#sonosState')).toHaveText(text);
  };
  await says('http://sonos', 'Enter the name or the address of a speaker on your local network, without http://');
  await says('sonos-kitchen.local', 'This speaker follows another one in a group. Enter the address of the speaker that leads the group.');
  await says('192.168.1.40', 'The speaker answers.');
  await page.click('#save');
  await expect.poll(() => page.evaluate(() => JSON.parse(localStorage.getItem('pb-demo-config')).sonos)).toEqual({ enabled: true, host: '192.168.1.40' });
  await says('192.168.1.41', 'The speaker answers.');
  await page.click('#revert');
  await expect(page.locator('#sonosHost')).toHaveValue('192.168.1.40');
  await expect(page.locator('#sonosState')).toHaveText(''); // that answer was about the other address
});
