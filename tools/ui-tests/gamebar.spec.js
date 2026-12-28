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

// the agent reads "recording" from the captures folder, where the video was written until just now
test('stop stays stopped while the folder still says recording, and a new recording shows', async ({ page }) => {
  await show(page);
  const rec = page.locator('.w-gamebar .gb-rec');
  await rec.click();
  await expect(rec).toHaveClass(/\bon\b/);
  await rec.click();
  await expect(rec).not.toHaveClass(/\bon\b/);
  const until = Date.now() + 5500;
  while (Date.now() < until) { expect(await rec.getAttribute('class')).not.toMatch(/\bon\b/); await page.waitForTimeout(150); }
  await rec.click();
  await expect(rec).toHaveClass(/\bon\b/);
  await page.waitForTimeout(4000);
  await expect(rec).toHaveClass(/\bon\b/);
});

test('a recording that never stopped is shown again', async ({ page }) => {
  test.setTimeout(60_000);
  await show(page);
  const rec = page.locator('.w-gamebar .gb-rec');
  await rec.click();
  await expect(rec).toHaveClass(/\bon\b/);
  await rec.click();
  await expect(rec).not.toHaveClass(/\bon\b/);
  await page.evaluate(() => {
    const st = JSON.parse(localStorage.getItem('pb-demo-gamebar'));
    st.ended.until = Date.now() + 600_000;
    localStorage.setItem('pb-demo-gamebar', JSON.stringify(st));
  });
  await page.waitForTimeout(8000);
  await expect(rec).not.toHaveClass(/\bon\b/);
  await expect(rec).toHaveClass(/\bon\b/, { timeout: 20_000 });
});

test('the timer does not follow a PC clock that is off', async ({ page }) => {
  await show(page);
  await page.evaluate(() => {
    const demo = window.fetch;
    window.fetch = async (url, init) => String(url?.url || url).includes('/api/gamebar?')
      ? Response.json({ supported: true, allowed: true, last: null, recording: { since: Date.now() - 5_000, elapsed: 65_000 } }) // the PC is 60 s ahead
      : demo(url, init);
  });
  await expect(page.locator('.w-gamebar .gb-rec b')).toHaveText(/^01:/, { timeout: 8000 });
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
