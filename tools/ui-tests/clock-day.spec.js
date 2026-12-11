const { test, expect } = require('@playwright/test');

test.use({ timezoneId: 'UTC' });

// Fork: the clock's "Day line" design draws today's temperature under the time and keeps itself up to date: the dot and
// the solid (past) part of the line follow the minute, midnight brings the next day's hours, a new forecast redraws it.
function forecast(day, next) {
  const time = [], temp = [];
  for (const [d, base] of [[day, 16], [next, 15]]) for (let hr = 0; hr < 24; hr++) {
    time.push(`${d}T${String(hr).padStart(2, '0')}:00`);
    temp.push(base + 7 * (1 - Math.cos(((hr + 18) % 24) / 24 * 2 * Math.PI)) / 2); // coldest at 6, warmest at 18
  }
  return { current: { time: `${day}T22:00`, temperature_2m: 17, apparent_temperature: 18, weather_code: 0, is_day: 0 },
    hourly: { time, temperature_2m: temp, weather_code: time.map(() => 0), is_day: time.map(() => 1) },
    daily: { time: [day, next], temperature_2m_max: [23, 22], temperature_2m_min: [16, 15], weather_code: [0, 0],
      sunrise: [`${day}T05:50`, `${next}T05:51`], sunset: [`${day}T20:20`, `${next}T20:21`] } };
}

async function mount(page, iso, { width = 412, height = 192, style, day = iso.slice(0, 10) } = {}) {
  await page.clock.install({ time: new Date(iso) });
  await page.goto('/panel/');
  await page.clock.setFixedTime(new Date(iso));
  await page.evaluate(async ({ width, height, style, wx }) => {
    const main = await import('/panel/main.js');
    const { W } = await import('/panel/registry.js');
    main.D.weather = wx;
    const box = document.createElement('section');
    box.id = 'clock-fixture';
    box.className = 'w w-clock';
    box.style.cssText = `position: fixed; left: 0; top: 0; width: ${width}px; height: ${height}px; z-index: 99; background: #000`;
    document.body.append(box);
    const o = { status: false };
    if (style) o.style = style;
    const widget = W.clock.create(box, { o, page: { id: 'fixture' }, w: { id: 'clock' } });
    window.clockWidget = widget;
    widget.update('weather');
    widget.update('tick');
  }, { width, height, style, wx: forecast(day, '2026-12-11') });
  return page.locator('#clock-fixture');
}
const pastWidth = (box) => box.locator('.cd-past').evaluate((r) => Number(r.getAttribute('width')));

test('the day line is drawn by default and follows the minute', async ({ page }) => {
  const box = await mount(page, '2026-12-10T22:20:00Z');
  await expect(box.locator('.cd-line')).toBeVisible();
  await expect(box.locator('.cd-axis')).toContainText('05:50');
  await expect(box.locator('.cd-axis')).toContainText('20:20');
  expect(await pastWidth(box)).toBeCloseTo((22 + 20 / 60) / 24 * 1000, 0);
  const left = await box.locator('.cd-dot').evaluate((d) => d.style.left);
  await page.clock.setFixedTime(new Date('2026-12-10T23:20:00Z'));
  await page.evaluate(() => window.clockWidget.update('tick'));
  expect(await pastWidth(box)).toBeCloseTo((23 + 20 / 60) / 24 * 1000, 0);
  expect(await box.locator('.cd-dot').evaluate((d) => d.style.left)).not.toBe(left);
});

test('the marker is the sun by day and the moon at night', async ({ page }) => {
  const box = await mount(page, '2026-12-10T14:00:00Z');
  await expect(box.locator('.cd-dot')).toHaveClass(/\bday\b/);
  await box.screenshot({ path: '/tmp/mk/out/impl-day.png' });
  await page.clock.setFixedTime(new Date('2026-12-10T20:30:00Z'));
  await page.evaluate(() => window.clockWidget.update('tick'));
  await expect(box.locator('.cd-dot')).toHaveClass(/\bnight\b/);
});

test('midnight draws the next day', async ({ page }) => {
  const box = await mount(page, '2026-12-10T23:59:00Z');
  await page.clock.setFixedTime(new Date('2026-12-11T00:01:00Z'));
  await page.evaluate(() => window.clockWidget.update('tick'));
  await expect(box.locator('.cd-axis')).toContainText('05:51');
  expect(await pastWidth(box)).toBeLessThan(5);
});

test('without hours for today the line hides, and the classic design has none', async ({ page }) => {
  const box = await mount(page, '2026-12-12T10:00:00Z', { day: '2026-12-09' });
  await expect(box.locator('.cd-line')).toBeHidden();
  const classic = await mount(page, '2026-12-10T10:00:00Z', { style: 'classic' });
  await expect(classic.locator('.cd-line')).toHaveCount(0);
  await expect(classic).not.toHaveClass(/clock-day/);
});

for (const [w, hgt] of [[412, 192], [205, 235], [410, 150], [840, 110], [205, 114]]) {
  test(`day line fits ${w}x${hgt}`, async ({ page }) => {
    await page.setViewportSize({ width: 900, height: 400 });
    const box = await mount(page, '2026-12-10T22:20:00Z', { width: w, height: hgt });
    const over = await box.evaluate((el) => [...el.querySelectorAll('*')].filter((c) => {
      const r = c.getBoundingClientRect(), b = el.getBoundingClientRect();
      return c.offsetParent !== null && r.width > 0 && (r.right > b.right + 1 || r.bottom > b.bottom + 1 || r.left < b.left - 6);
    }).map((c) => { const r = c.getBoundingClientRect(); return `${c.className.baseVal ?? c.className} ${Math.round(r.left)},${Math.round(r.top)},${Math.round(r.right)},${Math.round(r.bottom)}`; }));
    await box.screenshot({ path: `/tmp/mk/out/impl-${w}x${hgt}.png` });
    expect(over, 'nothing spills out of the widget').toEqual([]);
  });
}
