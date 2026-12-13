// fork patch (widgets/service-logos.js): Now playing shows the streaming service's logo in its top corner, from the
// agent's "service" or the player's name; an unknown player shows none, and the widget option turns it off.
const { test, expect } = require('@playwright/test');

async function showMedia(page, options = {}) {
  await page.goto('/panel/style.css');
  await page.evaluate((options) => {
    localStorage.setItem('pb-demo-config', JSON.stringify({ display: { language: 'en' }, rules: [], shortcuts: [],
      pages: [{ id: 'm', title: 'Media', enabled: true, widgets: [{ id: 'np', type: 'media', x: 0, y: 0, w: 6, h: 4, options }] }] }));
  }, options);
  await page.goto('/panel/');
}

test('the demo Spotify player shows the Spotify logo in the corner', async ({ page }) => {
  await showMedia(page);
  const logo = page.locator('.w-media .m-service svg');
  await expect(logo).toHaveCount(1);
  await expect(logo).toHaveAttribute('aria-label', 'Spotify');
  const box = await page.locator('.w-media').boundingBox(), l = await logo.boundingBox();
  expect(l.x + l.width).toBeGreaterThan(box.x + box.width * 0.85); // top right
  expect(l.y).toBeLessThan(box.y + box.height * 0.2);
});

test('the option turns the logo off', async ({ page }) => {
  await showMedia(page, { serviceLogo: false });
  await expect(page.locator('.w-media .m-title')).not.toHaveText('');
  await expect(page.locator('.w-media .m-service svg')).toHaveCount(0);
});

test('the service comes from the agent, then from the player name; unknown players get none', async ({ page }) => {
  await page.goto('/panel/');
  const out = await page.evaluate(async () => {
    const { mediaService, serviceLogoSvg } = await import('./widgets/service-logos.js');
    return [mediaService({ app: 'Chrome', service: 'youtubemusic' }), mediaService({ app: 'TIDAL' }), mediaService({ app: 'Apple Music' }),
      mediaService({ app: 'Chrome' }), mediaService({ app: 'VLC' }), serviceLogoSvg({ app: 'Chrome' }), serviceLogoSvg({ service: 'qobuz' })];
  });
  expect(out).toEqual(['youtubemusic', 'tidal', 'applemusic', null, null, '', '']);
});

test('the logo keeps the widget margin: its top on the cover top, its end on the progress bar end', async ({ page }) => {
  await showMedia(page);
  const logo = await page.locator('.w-media .m-service svg').boundingBox();
  const art = await page.locator('.w-media .art-wrap').boundingBox(), bar = await page.locator('.w-media .bar').boundingBox();
  expect(Math.abs(logo.y - art.y)).toBeLessThan(1.5);
  expect(Math.abs(logo.x + logo.width - (bar.x + bar.width))).toBeLessThan(1.5);
});

test('SVGL logos come first, Simple Icons fill in for the rest', async ({ page }) => {
  await page.goto('/panel/');
  const out = await page.evaluate(async () => {
    const { serviceLogoSvg } = await import('./widgets/service-logos.js');
    return ['spotify', 'deezer'].map((service) => /<image /.test(serviceLogoSvg({ service })));
  });
  expect(out).toEqual([true, false]);
});
test('with the logo the player name above the title goes; without it the name stays', async ({ page }) => {
  await showMedia(page);
  await expect(page.locator('.w-media .m-service svg')).toHaveCount(1);
  await expect(page.locator('.w-media .m-app-name')).toBeHidden();
  await showMedia(page, { serviceLogo: false });
  await expect(page.locator('.w-media .m-app-name')).toBeVisible();
  await expect(page.locator('.w-media .m-app-name')).toHaveText(/spotify/i);
});
