const { test, expect } = require('@playwright/test');

// Wireless debugging uses the tunnel of a USB cable: the app says "usb" for both, and the agent's stream says which it is.
async function panel(page, route = 'usb') {
  await page.addInitScript((route) => {
    window.__demoUpdate = { latest: '9.9.9', app: true, agent: false, wifiApk: true };
    window.Android = { transport: () => route, version: () => '0.0.1', updateApp() {} };
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts: [],
      pages: [{ id: 'home', title: 'Home', enabled: true, widgets: [{ id: 'c', type: 'clock', x: 0, y: 0, w: 12, h: 6, options: {} }] }] }));
  }, route);
  await page.goto('/panel/');
  await expect(page.locator('.status')).toBeVisible();
}
const link = (page, via) => page.evaluate((via) => window.onAgentStream('link', JSON.stringify({ via })), via);

test('the status line says Wi-Fi for Wireless debugging and USB for a cable, as the agent says', async ({ page }) => {
  await panel(page);
  const status = page.locator('.status');
  await expect(status).toContainText('· USB');       // an older agent says nothing
  await link(page, 'wifi');
  await expect(status).toContainText('· Wi-Fi');
  await expect(status).not.toContainText('· USB');
  // the computer still updates the app over adb, so the notice asks for nothing
  await expect(page.locator('.status .upd')).not.toHaveClass(/tap/);
  await link(page, 'usb');
  await expect(status).toContainText('· USB');
});

test('a phone paired over Wi-Fi never says USB', async ({ page }) => {
  await panel(page, 'wifi');
  await link(page, 'usb');
  await expect(page.locator('.status')).toContainText('· Wi-Fi');
});

test('Open on phone still wakes a phone on Wireless debugging', async ({ page }) => {
  await page.goto('/settings/#pages');
  await page.waitForFunction(() => typeof cfg === 'object' && cfg && typeof refreshOpenPhonePick === 'function');
  await page.evaluate(() => {
    const original = window.fetch;
    window.__opened = 0;
    window.fetch = async (url, init) => {
      if (String(url) === '/api/phone/open') { window.__opened++; return new Response(); }
      const res = await original(url, init);
      return String(url) === '/api/info' ? Response.json({ ...await res.json(), connected: true, via: 'Wi-Fi', overAdb: true }) : res;
    };
  });
  await page.locator('#openPhone').click();
  await expect.poll(() => page.evaluate(() => window.__opened)).toBe(1);
});
