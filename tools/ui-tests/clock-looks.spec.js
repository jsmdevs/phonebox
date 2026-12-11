// The Clock widget's Look: the hour over a bar of four quarters, or the digits as binary dots.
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

for (const look of ['hour', 'binary']) for (const layout of ['stacked', 'side']) for (const [w, h] of [[6, 4], [3, 2], [12, 3]]) {
  test(`${look}, ${layout}, ${w} by ${h}: stays inside its card`, async ({ page }) => {
    await open(page, [{ ...clock(look, { layout }), w, h }]);
    const out = await page.locator('[data-wid="w0"]').evaluate((el) => {
      const room = el.getBoundingClientRect();
      return [...el.querySelectorAll('.clock, .ck-bar, .ck-col, .date')].map((e) => [e.className, e.getBoundingClientRect()]).filter(([, r]) => r.height > 0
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
