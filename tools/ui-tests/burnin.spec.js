// OLED burn-in protection (Settings › Display): pixel shift and idle dim, against the web demo with a mocked clock.
const { test, expect } = require('@playwright/test');

async function show(page, display) {
  await page.clock.install({ time: new Date('2026-01-01T12:00:05Z') });
  await page.goto('/panel/style.css');
  await page.evaluate((display) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [], display: { idleReturnSec: 0, ...display },
      pages: [
        { id: 'one', title: 'One', widgets: [{ id: 'n1', type: 'note', x: 0, y: 0, w: 12, h: 6, options: { text: 'Page one' } }] },
        { id: 'two', title: 'Two', widgets: [{ id: 'n2', type: 'note', x: 0, y: 0, w: 12, h: 6, options: { text: 'Page two' } }] },
      ],
    }));
  }, display);
  await page.goto('/panel/');
  await expect(page.locator('.w-note').first()).toBeVisible();
  // Until the stored config arrives the panel runs on its defaults, whose night screen covers 00:30-07:30. Between
  // those hours (on the CI's UTC clock too) a tap would only wake that screen; the next tick clears it.
  await expect(page.locator('body')).not.toHaveClass(/night/);
}

test('burn-in fixture configuration survives delayed default initialization', async ({ page }) => {
  const { gatedLayout } = require('./layout-ordering');
  expect(await gatedLayout(page, p => show(p, {}))).toEqual(['one', 'two']);
});

const shift = (page) => page.evaluate(() => {
  const s = getComputedStyle(document.documentElement);
  return `${s.getPropertyValue('--shift-x').trim()} ${s.getPropertyValue('--shift-y').trim()}`;
});

test('pixel shift is off unless it is turned on', async ({ page }) => {
  await show(page, {});
  await page.clock.fastForward(130_000);
  await expect(page.locator('body')).not.toHaveClass(/shifted/);
  await expect(page.locator('body')).toHaveCSS('transform', 'none');
  await expect(page.locator('#pager .grid').first()).toHaveCSS('transform', 'none');
});

for (const distance of [undefined, 2]) {
  test(`the ${distance === 2 ? 'explicit' : 'default'} 2 px shift moves the whole panel with its original padding`, async ({ page }) => {
    await show(page, { pixelShift: true, pixelShiftDistance: distance });
    const body = page.locator('body');
    const dots = page.locator('#dots');
    await expect(body).toHaveClass(/shifted/);
    await expect(page.locator('#pager .page').first()).toHaveCSS('padding-bottom', '17px');
    await page.addStyleTag({ content: 'body.shifted { transition: none !important }' });
    const before = await dots.boundingBox();
    expect(await shift(page)).toBe('0px 0px');
    await page.clock.fastForward(121_000);
    await expect.poll(() => shift(page)).toBe('1px 0px');
    await page.clock.fastForward(120_000);
    await expect.poll(() => shift(page)).toBe('2px 1px');
    await expect(body).toHaveCSS('transform', 'matrix(1, 0, 0, 1, 2, 1)');
    await expect(page.locator('#pager .grid').first()).toHaveCSS('transform', 'none');
    const after = await dots.boundingBox();
    expect(after.x - before.x).toBe(2);
    expect(after.y - before.y).toBe(1);
  });
}

test('hidden page navigation keeps the usual padding with pixel shift enabled', async ({ page }) => {
  await show(page, { pixelShift: true, pixelShiftDistance: 8, pageBar: 'hidden' });
  await expect(page.locator('#dots')).toBeHidden();
  await expect(page.locator('#pager .page').first()).toHaveCSS('padding-bottom', '17px');
});

test('removing the last extra page releases the space reserved for navigation', async ({ page }) => {
  await show(page, { pixelShift: true, pixelShiftDistance: 8 });
  const panel = page.locator('#pager .page').first();
  await expect(page.locator('#dots')).toBeVisible();
  await expect(panel).toHaveCSS('padding-bottom', '38px');
  await page.evaluate(async () => {
    const { cfg, buildLayout } = await import('/panel/main.js');
    cfg.pages.pop();
    buildLayout();
  });
  await expect(page.locator('#dots')).toBeHidden();
  await expect(panel).toHaveCSS('padding-bottom', '17px');
});

for (const controls of [
  { controlsSide: 'none' },
  { controlsTop: true },
  { controlsTop: true, theme: 'neumorphism' },
  { controlsSide: 'left' },
  { controlsSide: 'right', appearance: { pagePadding: 0 } },
  { pageBar: 'bar', pageBarSide: 'bottom' },
  { pageBar: 'bar', pageBarSide: 'right', appearance: { pagePadding: 0 } },
]) {
  const navigation = controls.pageBarSide ? `${controls.pageBarSide} bar`
    : `${controls.controlsTop ? 'top' : controls.controlsSide === 'none' ? 'bottom' : controls.controlsSide} dots`;
  const theme = controls.theme ? ` with the ${controls.theme} theme` : '';
  test(`8 px leaves room for the ${navigation}${theme}`, async ({ page }) => {
    await show(page, { pixelShift: true, pixelShiftDistance: 8, ...controls });
    await expect(page.locator('body')).toHaveClass(/shifted-grid/);
    await expect(page.locator('body')).toHaveCSS('transform', 'none');
    // Older WebViews discard these selectors. Check the clearance with those rules removed.
    await page.evaluate(() => {
      const sheet = Array.from(document.styleSheets).find((s) => s.href?.endsWith('/panel/style.css'));
      for (let i = sheet.cssRules.length - 1; i >= 0; i--) {
        if (/:has\(|:not\([^)]*,/.test(sheet.cssRules[i].selectorText || '')) sheet.deleteRule(i);
      }
    });
    await page.addStyleTag({ content: '#pager > .page > .grid { transition: none !important }' });
    const bounds = () => page.evaluate(() => {
      const approval = document.querySelector('#approval');
      approval.hidden = false;
      const boxes = ['.w-note', '#dots', '#apAllow', '#apDeny'].map((selector) => {
        const { x, y, right, bottom } = document.querySelector(selector).getBoundingClientRect();
        return { x, y, right, bottom };
      });
      approval.hidden = true;
      return boxes;
    });
    const [initialTile, ...initialControls] = await bounds();
    const { width, height } = page.viewportSize();
    let farthest = 0;

    for (let step = 0; step < 10; step++) {
      const [tile, ...buttons] = await bounds();
      farthest = Math.max(farthest, Math.abs(tile.x - initialTile.x), Math.abs(tile.y - initialTile.y));
      expect(buttons).toEqual(initialControls);
      const [nav] = buttons;
      const overlapX = Math.min(tile.right, nav.right) - Math.max(tile.x, nav.x);
      const overlapY = Math.min(tile.bottom, nav.bottom) - Math.max(tile.y, nav.y);
      expect(Math.min(overlapX, overlapY), `navigation clearance at step ${step}`).toBeLessThanOrEqual(0);
      for (const { x, y, right, bottom } of [tile, ...buttons]) {
        expect(x).toBeGreaterThanOrEqual(0);
        expect(y).toBeGreaterThanOrEqual(0);
        expect(right).toBeLessThanOrEqual(width);
        expect(bottom).toBeLessThanOrEqual(height);
      }
      await page.clock.fastForward(120_000);
    }
    expect(farthest).toBe(8);
  });
}

test('changing the setting rescales the current step without changing the night clock offset', async ({ page }) => {
  await show(page, { pixelShift: true, pixelShiftDistance: 4 });
  await expect(page.locator('body')).toHaveClass(/shifted-grid/);
  await page.clock.fastForward(120_000);
  await expect.poll(() => shift(page)).toBe('2px 0px');
  const nightOffset = () => page.evaluate(() => document.documentElement.style.getPropertyValue('--night-x'));
  const before = await nightOffset();
  await page.evaluate(async () => {
    const { cfg, applyBurnIn } = await import('/panel/main.js');
    cfg.display.pixelShiftDistance = 8;
    applyBurnIn();
  });
  expect(await shift(page)).toBe('4px 0px');
  expect(await nightOffset()).toBe(before);
  await page.evaluate(async () => {
    const { cfg, applyBurnIn } = await import('/panel/main.js');
    cfg.display.pixelShiftDistance = 100;
    applyBurnIn();
  });
  expect(await shift(page)).toBe('1px 0px');
});

test('Settings saves the pixel shift distance as a number', async ({ page }) => {
  await page.goto('/settings/#s/device/oled');
  const distance = page.getByLabel('Pixel shift distance');
  await expect(distance).toHaveValue('2');
  await distance.selectOption('8');
  const save = page.locator('#save');
  await save.click();
  await expect(save).toBeDisabled();
  expect(await page.evaluate(async () => (await (await fetch('/api/settings')).json()).display.pixelShiftDistance)).toBe(8);
  await page.reload();
  await expect(distance).toHaveValue('8');
});

test('idle dim covers the panel, and the touch that wakes it presses nothing', async ({ page }) => {
  await show(page, { idleDimMin: 1 });
  await expect(page.locator('body')).not.toHaveClass(/dimmed/);
  await page.clock.fastForward(61_000);
  await expect(page.locator('body')).toHaveClass(/dimmed/);

  // a tap on the dots bar's overview button only brightens the panel ...
  const all = await page.locator('#dots .page-all').boundingBox();
  const tap = () => page.mouse.click(all.x + all.width / 2, all.y + all.height / 2);
  await tap();
  await expect(page.locator('body')).not.toHaveClass(/dimmed/);
  await page.clock.fastForward(1_000);
  await expect(page.locator('#overview')).toBeHidden();

  // ... and the next one works as usual
  await tap();
  await expect(page.locator('#overview')).toBeVisible();
});

test('a notification brightens a dimmed panel', async ({ page }) => {
  await show(page, { idleDimMin: 1 });
  await page.clock.fastForward(61_000);
  await expect(page.locator('body')).toHaveClass(/dimmed/);
  await page.evaluate(() => fetch('/api/notify', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ title: 'Build', text: 'done' }) }));
  await expect(page.locator('body')).not.toHaveClass(/dimmed/);
});

test('a page switch waiting behind the open overview does not keep the panel from dimming', async ({ page }) => {
  await show(page, { idleDimMin: 1, switchCountdownSec: 0 });
  await page.locator('#dots .page-all').click();
  await expect(page.locator('#overview')).toBeVisible();
  await page.evaluate(() => fetch('/api/notify', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ title: 'Build', text: 'done', page: 'two' }) }));
  await expect(page.locator('#navChip')).toHaveClass(/on/); // waits until the overview is closed
  await page.clock.fastForward(61_000);
  await expect(page.locator('body')).toHaveClass(/dimmed/);
});

// PC idle: the dimmed clock, then pure black. The demo agent reports no idle time, so it is added to its state answers.
async function showIdle(page, display) {
  await show(page, { idleClockMin: 5, blackoutMin: 3, ...display });
  await page.evaluate(() => {
    const real = window.fetch;
    window.__idle = 0;
    window.fetch = async (url, init) => {
      if (window.__down) throw new TypeError('the agent is not running');
      const res = await real(url, init);
      if (!/\/api\/state/.test(String(url?.url ?? url))) return res;
      return new Response(JSON.stringify({ ...await res.json(), idleSec: window.__idle }), { headers: { 'Content-Type': 'application/json' } });
    };
  });
  await page.clock.runFor(32_000); // past the 30 s a fresh panel stays lit
}
const idle = async (page, sec) => { await page.evaluate((s) => { window.__idle = s; }, sec); await page.clock.runFor(2_500); };
const body = async (page) => page.evaluate(() => ['night', 'blackout'].filter((c) => document.body.classList.contains(c)).join('+'));

test('an idle PC brings the dimmed clock, then black, and its input brings the panel back from either', async ({ page }) => {
  await showIdle(page, {});
  await idle(page, 299);
  expect(await body(page)).toBe('');
  await idle(page, 300);
  expect(await body(page)).toBe('night');
  await idle(page, 1);
  expect(await body(page)).toBe('');
  await idle(page, 479);
  expect(await body(page)).toBe('night');
  await idle(page, 480);
  expect(await body(page)).toBe('night+blackout');
  await idle(page, 1);
  expect(await body(page)).toBe('');
});

test('either idle step can be left out', async ({ page }) => {
  await showIdle(page, { idleClockMin: 0 });
  await idle(page, 180);
  expect(await body(page)).toBe('blackout');
  await showIdle(page, { blackoutMin: 0 });
  await idle(page, 9999);
  expect(await body(page)).toBe('night');
});

test('a touch lifts the idle screens for 30 seconds', async ({ page }) => {
  await showIdle(page, {});
  await idle(page, 900);
  expect(await body(page)).toBe('night+blackout');
  await page.mouse.click(300, 150);
  expect(await body(page)).toBe('');
  await page.clock.runFor(25_000);
  expect(await body(page)).toBe('');
  await page.clock.runFor(8_000);
  expect(await body(page)).toBe('night+blackout');
});

test('a PC that goes to sleep behind the clock does not light the panel', async ({ page }) => {
  await showIdle(page, { nightWhenUnreachable: true, unreachableNightDelayMin: 1 });
  await idle(page, 310);
  expect(await body(page)).toBe('night');
  await page.evaluate(() => { window.__down = true; });
  await page.clock.runFor(30_000);
  expect(await body(page)).toBe('night');
  await page.clock.runFor(35_000);
  expect(await body(page)).toContain('blackout');
  await page.evaluate(() => { window.__down = false; window.__idle = 0; });
  await page.clock.runFor(4_000);
  expect(await body(page)).toBe('');
});

test('without the unreachable setting an old state keeps no idle screen on', async ({ page }) => {
  await showIdle(page, {});
  await idle(page, 900);
  await page.evaluate(() => { window.__down = true; });
  await page.clock.runFor(5_000);
  expect(await body(page)).toBe('');
});
