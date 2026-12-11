// Fork patch: the Game Bar widget (record, screenshot, last 30 s, microphone) against the web demo's made-up captures folder.
const { test, expect } = require('@playwright/test');

async function show(page, options = {}) {
  await page.goto('/panel/style.css');
  await page.evaluate((options) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, rules: [], shortcuts: [],
      pages: [{ id: 'games', title: 'Games', icon: '', widgets: [{ id: 'gb', type: 'gamebar', x: 0, y: 4, w: 6, h: 2, options }] }],
      display: { idleReturnSec: 0, minDwellSec: 0, switchCountdownSec: 0, language: 'en' } }));
  }, options);
  await page.goto('/panel/');
  await expect(page.locator('.w-gamebar .gb-row')).toBeVisible();
}

test('shows the last capture and the four buttons', async ({ page }) => {
  await show(page);
  await expect(page.locator('.w-gamebar .gb-sub')).toContainText('Last capture');
  await expect(page.locator('.w-gamebar .gb-b')).toHaveCount(4);
  await expect(page.locator('.w-gamebar .gb-rec b')).toHaveText('Record');
});

test('record starts a timer and stop ends it', async ({ page }) => {
  await show(page);
  await page.locator('.w-gamebar .gb-rec').click();
  await expect(page.locator('.w-gamebar .gb-rec')).toHaveClass(/\bon\b/);
  await expect(page.locator('.w-gamebar .gb-rec b')).toHaveText(/^\d\d:\d\d$/);
  await expect(page.locator('.w-gamebar .gb-label')).toHaveText('Recording');
  await page.locator('.w-gamebar .gb-rec').click();
  await expect(page.locator('.w-gamebar .gb-rec')).not.toHaveClass(/\bon\b/);
  await expect(page.locator('.w-gamebar .gb-rec b')).toHaveText('Record');
});

test('a screenshot says it was saved once the capture shows up', async ({ page }) => {
  await show(page);
  await page.locator('.w-gamebar .gb-b').nth(1).click();
  await expect(page.locator('.w-gamebar .gb-b').nth(1)).toContainText('Saved!');
  await expect(page.locator('.w-gamebar .gb-sub')).toContainText('just now');
});

test('without the microphone button there are three, and keys off disables them', async ({ page }) => {
  await show(page, { mic: false, allow: false });
  await expect(page.locator('.w-gamebar .gb-b')).toHaveCount(3);
  await expect(page.locator('.w-gamebar .gb-rec')).toBeDisabled();
});
