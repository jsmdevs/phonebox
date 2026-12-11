// The Clock widget's alternate looks.
const { test, expect } = require('@playwright/test');

test.use({ timezoneId: 'UTC' });

async function open(page, widgets, display = {}) {
  await page.setViewportSize({ width: 900, height: 420 });
  await page.clock.install({ time: new Date('2026-03-04T21:40:05Z') });
  await page.goto('/panel/style.css');
  await page.evaluate(([widgets, display]) => localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, rules: [],
    display: { idleReturnSec: 0, hour12: false, ...display }, pages: [{ id: 'p', title: 'P', enabled: true, widgets }] })), [widgets, display]);
  await page.goto('/panel/');
  await expect(page.locator('[data-wid="w0"] .clock')).toBeVisible();
}
const clock = (look, more = {}) => ({ id: 'w0', type: 'clock', x: 0, y: 0, w: 6, h: 4, options: { style: 'classic', look, ...more } }); // fork: the looks are the classic design's

test('hour: the quarters fill one after the other', async ({ page }) => {
  await open(page, [clock('hour')]);
  const face = page.locator('[data-wid="w0"] .clock');
  await expect(face.locator('.hh')).toHaveText('21');
  const fill = await face.locator('.ck-bar i').evaluateAll((all) => all.map((i) => Math.round(parseFloat(i.style.width))));
  expect(fill).toEqual([100, 100, 67, 0]);
  await expect(face).toHaveAttribute('aria-label', /21.40/);
});

test('binary: every column adds up to its digit, without seconds when they are off', async ({ page }) => {
  await open(page, [clock('binary')], { showSeconds: false });
  const digits = await page.locator('[data-wid="w0"] .ck-col').evaluateAll((all) => all.map((c) =>
    [[...c.querySelectorAll('i')].reduce((sum, dot, i) => sum + (dot.classList.contains('on') ? 8 >> i : 0), 0), +c.querySelector('small').textContent]));
  expect(digits).toEqual([[2, 2], [1, 1], [4, 4], [0, 0]]);
});

test('both digit faces fit the smallest card with seconds and a day period', async ({ page }) => {
  await open(page, ['flip', 'seven'].map((look, i) => ({
    ...clock(look, { weather: false, status: false, date: false, card: true, align: 'center' }),
    id: 'w' + i, x: i * 2, w: 2, h: 1,
  })), { hour12: true });
  for (const dir of ['ltr', 'rtl']) {
    await page.evaluate(value => { document.documentElement.dir = value; }, dir);
    for (const look of ['flip', 'seven']) {
      const face = page.locator('.clock-' + look);
      await expect(face.locator('.ap')).toHaveText(/pm/i);
      expect(await face.evaluate(el => {
        const card = el.closest('.w-clock').getBoundingClientRect();
        return [...el.querySelectorAll('.ck-digit, .sec, .ap')].every(child => {
          const r = child.getBoundingClientRect();
          return r.width > 0 && r.height > 0 && r.left >= card.left && r.right <= card.right && r.top >= card.top && r.bottom <= card.bottom;
        });
      })).toBe(true);
    }
  }
});

for (const theme of ['terminal', 'white']) {
  test(`seven-segment uses the ${theme === 'white' ? 'text' : 'accent'} colour in ${theme}`, async ({ page }) => {
    await open(page, [clock('seven')], { theme });
    await expect(page.locator('body')).toHaveAttribute('data-theme', theme);
    const face = page.locator('.clock-seven');
    await face.evaluate(el => {
      el.style.setProperty('--accent', '#dd8844');
      el.style.setProperty('--text', '#224466');
    });
    await expect(face.locator('.ck-digit i.on').first()).toHaveCSS('background-color',
      theme === 'white' ? 'rgb(34, 68, 102)' : 'rgb(221, 136, 68)');
  });
}

for (const look of ['flip', 'seven']) {
  test(`${look}: 12-hour time, seconds and accessible label agree`, async ({ page }) => {
    await open(page, [clock(look, { blinkColon: false })], { hour12: true });
    const face = page.locator('.clock-' + look);
    await expect(face.locator('.ap')).toHaveText(/pm/i);
    await expect(face.locator('.colon')).not.toHaveClass(/dim/);
    const digits = await face.locator('.ck-digit').evaluateAll(all => all.map(d => d.textContent ||
      [...d.children].reduce((mask, bar, i) => mask + (bar.classList.contains('on') ? 1 << i : 0), 0)));
    expect(digits).toEqual(look === 'flip' ? ['0', '9', '4', '0'] : [63, 111, 102, 63]);
    const [seconds, label] = await face.evaluate(el => [
      el.querySelector('.sec').textContent, el.getAttribute('aria-label').replace(/\D/g, ''),
    ]);
    expect(seconds).toMatch(/^\d\d$/);
    expect(label).toBe('0940' + seconds);
  });

  test(`${look}: updates across midnight without seconds`, async ({ page }) => {
    await open(page, [clock(look)], { showSeconds: false });
    const face = page.locator('.clock-' + look);
    await expect(face.locator('.ap')).toBeEmpty();
    await expect(face.locator('.sec')).toBeEmpty();
    await expect(face).toHaveAttribute('aria-label', /21:40/);
    await page.clock.fastForward('02:20:00');
    await expect(face).toHaveAttribute('aria-label', /^(00|24):00$/);
    if (look === 'flip') await expect(face.locator('.ck-digit')).toHaveText(['0', '0', '0', '0']);
    else await expect(face.locator('.ck-digit i.on')).toHaveCount(24);
  });
}

for (const look of ['hour', 'binary', 'flip', 'seven']) for (const layout of ['stacked', 'side']) for (const [w, h] of [[6, 4], [3, 2], [12, 3]]) {
  test(`${look}, ${layout}, ${w} by ${h}: stays inside its card`, async ({ page }) => {
    await open(page, [{ ...clock(look, { layout }), w, h }]);
    const out = await page.locator('[data-wid="w0"]').evaluate((el) => {
      const room = el.getBoundingClientRect();
      return [...el.querySelectorAll('.clock, .ck-bar, .ck-col, .ck-digit, .ck-extra, .date')].map((e) => [e.className, e.getBoundingClientRect()]).filter(([, r]) => r.height > 0
        && (r.left < room.left - 1 || r.right > room.right + 1 || r.top < room.top - 1 || r.bottom > room.bottom + 1)).map(([name]) => name);
    });
    expect(out).toEqual([]);
  });
}

test('binary with a 12-hour clock says which half of the day it is, and reads out what it shows', async ({ page }) => {
  await open(page, [{ ...clock('binary', { status: false }), w: 4 }], { hour12: true });
  const card = page.locator('[data-wid="w0"]'), face = card.locator('.clock');
  const [digits, said] = await face.evaluate((el) => [[...el.querySelectorAll('.ck-col small')].map((d) => d.textContent).join(''), el.getAttribute('aria-label')]);
  expect(digits).toMatch(/^0940\d\d$/);
  expect(said.replace(/\D/g, '')).toBe(digits);
  await expect(face.locator('.ap')).toHaveText(/pm/i);
  const [room, end] = [await card.boundingBox(), await face.locator('.ap').boundingBox()];
  expect(end.x + end.width).toBeLessThanOrEqual(room.x + room.width);
});
