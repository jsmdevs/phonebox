// After a cold start Android's WebView waits after every tap for a double tap (zoom), and two quick taps give no click.
// A desktop browser does not do that, so this only checks the rule that turns it off.
// Fork patch: the rule is on what is tapped, not on html. On an ancestor of a slider it makes the WebView send the touch
// events as not cancelable, and a held slider loses the finger to the page (seen on a phone; not in a desktop browser).
const { test, expect } = require('@playwright/test');

test('what is tapped turns the double tap that zooms off, the page itself does not', async ({ page }) => {
  await page.goto('/panel/');
  await expect(page.locator('.w-media [data-media=playpause]').first()).toHaveCSS('touch-action', 'manipulation');
  const plain = await page.evaluate(() => ['button', 'a', 'label', 'select', 'summary'].map((tag) => {
    const el = document.body.appendChild(document.createElement(tag));
    const value = getComputedStyle(el).touchAction;
    el.remove();
    return `${tag} ${value}`;
  }));
  expect(plain).toEqual(['button', 'a', 'label', 'select', 'summary'].map((tag) => `${tag} manipulation`));
  for (const root of ['html', 'body', '#pager']) await expect(page.locator(root)).not.toHaveCSS('touch-action', 'manipulation');
});

test('no slider cover has the rule on itself or around it', async ({ page }) => {
  await page.goto('/panel/');
  await expect(page.locator('.vol-guard').first()).toBeAttached();
  await page.evaluate(() => document.querySelector('.page').append(Object.assign(document.createElement('input'), { type: 'range' })));
  await expect(page.locator('.hold-slider-guard').first()).toBeAttached();
  const found = await page.evaluate(() => {
    const out = [];
    for (const cover of document.querySelectorAll('.vol-guard, .hold-slider-guard, .w-media .bar')) {
      for (let el = cover; el; el = el.parentElement) {
        if (/manipulation|pinch-zoom/.test(getComputedStyle(el).touchAction)) out.push(`${cover.className} < ${el.tagName}.${el.className}`);
      }
    }
    return out;
  });
  expect(found).toEqual([]);
});
