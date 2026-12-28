// The Synced lyrics widget's Lyric styles (Thread, Sing, Poster, Flash, Neon, Vinyl, Scroll) against the web demo's made-up song. A style needs a graphics
// chip and is never drawn with reduced motion, the e-ink theme or Graphics: Safe: those get the list, whatever the option says.
const { test, expect } = require('@playwright/test');
const fs = require('fs');
const path = require('path');

async function showLyrics(page, options, { display = {}, hw = '1', safe = false, size = { w: 12, h: 6 } } = {}) {
  await page.addInitScript(({ hw, safe }) => {
    try { localStorage.setItem('pb.hw', hw); } catch (_) { /* no storage */ }
    if (safe) document.addEventListener('DOMContentLoaded', () => document.documentElement.classList.add('safe-gfx'));
  }, { hw, safe });
  await page.goto('/panel/');
  await page.evaluate(({ options, display, size }) => {
    const cfg = JSON.parse(localStorage.getItem('pb-demo-config') || 'null') || {};
    localStorage.setItem('pb-demo-config', JSON.stringify({ ...cfg, night: { enabled: false }, display: { ...(cfg.display || {}), ...display },
      pages: [{ id: 'test', title: 'Test', icon: '', enabled: true, widgets: [{ id: 'l', type: 'lyrics', x: 0, y: 0, w: size.w, h: size.h, options: { lookup: true, ...options } }] }] }));
  }, { options, display, size });
  await page.reload();
  await expect(page.locator('.w-lyrics')).toHaveClass(/timed/);
}

const errorsOf = (page) => { const e = []; page.on('pageerror', (x) => e.push(String(x))); return e; };

for (const look of ['thread', 'sing', 'poster', 'flash', 'neon', 'vinyl', 'scroll']) {
  test(`${look}: the sung line is drawn by the style, its words light one by one and LRCLIB stays credited`, async ({ page }) => {
    const errors = errorsOf(page);
    await showLyrics(page, { style: look });
    const box = page.locator('.w-lyrics');
    await expect(box).toHaveClass(new RegExp(`staged.*lk-${look}|lk-${look}.*staged`));
    await expect(box.locator('.st')).toHaveCount(1);
    await expect(box.locator('.ly-line')).toHaveCount(0); // not the list
    // the demo song is part-way through a line: some words are sung, one is being sung
    await expect(box.locator('.st .past, .st .now').first()).toBeVisible();
    // the heading goes (the look draws the whole widget); the source line stays, in its corner
    await expect(box.locator('.w-title')).toBeHidden();
    await expect(box.locator('.ly-credit')).toBeVisible();
    await page.waitForTimeout(1500); // the clock moves on: the timer draws more words without errors
    expect(errors).toEqual([]);
  });
}

test('the list is the default, and a style the panel does not know stays the list', async ({ page }) => {
  await showLyrics(page, {});
  await expect(page.locator('.w-lyrics')).not.toHaveClass(/staged/);
  await expect(page.locator('.w-lyrics .ly-line')).toHaveCount(20);
  await showLyrics(page, { style: 'hologram' });
  await expect(page.locator('.w-lyrics')).not.toHaveClass(/staged/);
});

test('without a graphics chip the widget stays the list', async ({ page }) => {
  await showLyrics(page, { style: 'sing' }, { hw: '0' });
  await expect(page.locator('.w-lyrics')).not.toHaveClass(/staged/);
  await expect(page.locator('.w-lyrics .ly-line')).toHaveCount(20);
});

test('with Graphics: Safe the widget stays the list', async ({ page }) => {
  await showLyrics(page, { style: 'sing' }, { safe: true });
  await expect(page.locator('.w-lyrics')).not.toHaveClass(/staged/);
});

test('with the e-ink theme the widget stays the list', async ({ page }) => {
  await showLyrics(page, { style: 'sing' }, { display: { eInk: true } });
  await expect(page.locator('.w-lyrics')).not.toHaveClass(/staged/);
});

test('with reduced motion the widget stays the list', async ({ page }) => {
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await showLyrics(page, { style: 'sing' });
  await expect(page.locator('.w-lyrics')).not.toHaveClass(/staged/);
});

test('an Arabic line reads and fills from the right, with the looser type of a joining script', async ({ page }) => {
  await page.route('**/demo.js*', async (route) => {
    const res = await route.fetch();
    const lines = ['أحبك كثيرا يا قمر الليل', 'تحت سماء المدينة نغني', 'قلبي يعرف الطريق إليك', 'ما أجمل هذا المساء'];
    const arr = []; for (let i = 0; i < 20; i++) arr.push(`[${1 + i * 3}, ${JSON.stringify(lines[i % lines.length])}]`);
    await route.fulfill({ response: res, body: (await res.text()).replace(/const DEMO_LYRICS = \[[\s\S]*?\]\];/, `const DEMO_LYRICS = [${arr.join(',')}];`) });
  });
  await showLyrics(page, { style: 'sing' });
  const st = page.locator('.w-lyrics .st');
  await expect(st).toHaveAttribute('dir', 'rtl');
  await expect(st).toHaveClass(/cx/);
});

test('Scroll lists the whole song with the sung line in focus', async ({ page }) => {
  await showLyrics(page, { style: 'scroll' });
  await expect(page.locator('.w-lyrics .sc-l')).toHaveCount(21); // the title, then the 20 lines
  await expect(page.locator('.w-lyrics .sc-l.on')).toHaveCount(1);
});

test('Poster sets every row as large as the width allows, and the rows keep to the widget', async ({ page }) => {
  await showLyrics(page, { style: 'poster' });
  const rows = page.locator('.w-lyrics .po-rows.fit .po-row');
  await expect(rows.first()).toBeVisible();
  const sizes = await rows.evaluateAll((els) => els.map((e) => parseFloat(getComputedStyle(e).fontSize)));
  expect(sizes.length).toBeGreaterThan(0);
  for (const px of sizes) expect(px).not.toBe(60); // 60 is the size before the rows are fitted
  const fits = await page.evaluate(() => {
    const host = document.querySelector('.w-lyrics .st').getBoundingClientRect();
    return [...document.querySelectorAll('.w-lyrics .po-row')].every((r) => r.getBoundingClientRect().right <= host.right + 1);
  });
  expect(fits).toBe(true);
});

test('Flash shows one word at a time', async ({ page }) => {
  await showLyrics(page, { style: 'flash' });
  const box = page.locator('.w-lyrics');
  await expect(box.locator('.fl-word')).toHaveCount(1);
  const first = await box.locator('.fl-word').innerText();
  await expect(box.locator('.fl-word')).not.toHaveText(first, { timeout: 8000 }); // the next word replaces it
  await expect(box.locator('.fl-word')).toHaveCount(1);
});

test('Vinyl turns while the song plays, and the label is the cover', async ({ page }) => {
  await showLyrics(page, { style: 'vinyl' });
  await expect(page.locator('.w-lyrics .vy-label')).toBeVisible();
  const turning = await page.locator('.w-lyrics .vy-disc').evaluate((e) => getComputedStyle(e).animationPlayState);
  expect(turning).toBe('running');
});

test('no look takes its size from container units alone: a pixel size comes first, the container one only inside @supports', () => {
  // Chromium before 105 takes in a `cqw` size that has var() in it and drops it when it is computed, so the type would be the
  // widget's own: every such size needs a plain one before it (as the clock has).
  const css = fs.readFileSync(path.join(__dirname, '..', '..', 'android', 'app', 'src', 'main', 'assets', 'www', 'style.css'), 'utf8');
  let outside = '', depth = 0, i = 0;
  // take out the @supports (font-size: 1cqh) blocks, with their braces
  while (i < css.length) {
    const at = css.indexOf('@supports (font-size: 1cqh)', i);
    if (at < 0) { outside += css.slice(i); break; }
    outside += css.slice(i, at);
    let j = css.indexOf('{', at); depth = 1; j++;
    while (j < css.length && depth) { if (css[j] === '{') depth++; else if (css[j] === '}') depth--; j++; }
    i = j;
  }
  const bad = [];
  for (const rule of outside.split('\n').filter((l) => /\.w-lyrics\.staged/.test(l))) {
    for (const decl of rule.slice(rule.indexOf('{') + 1).split(';')) if (/[0-9]cq[a-z]+\b/.test(decl) && /var\(/.test(decl)) bad.push(decl.trim());
  }
  expect(bad).toEqual([]);
});

test('nothing is drawn while the app is idle, and it goes on when the app is back', async ({ page }) => {
  await showLyrics(page, { style: 'sing' });
  const box = page.locator('.w-lyrics');
  await expect(box).not.toHaveClass(/\brest\b/);
  await page.evaluate(() => window.onAppPause(true));
  await expect(box).toHaveClass(/\brest\b/, { timeout: 4000 });
  // the word that is filling waits where it is, and picks up from there when the app is back
  const states = await page.evaluate(() => [...document.querySelectorAll('.w-lyrics .st .now')].map((e) => getComputedStyle(e).animationPlayState));
  expect(states.length).toBeGreaterThan(0);
  expect(states.every((x) => x === 'paused')).toBe(true);
  // the stage is left alone: no word is lit and no line is drawn while nobody can see it
  const changes = await page.evaluate(() => new Promise((resolve) => {
    let n = 0;
    const mo = new MutationObserver((list) => { n += list.length; });
    mo.observe(document.querySelector('.w-lyrics .st'), { subtree: true, childList: true, attributes: true });
    setTimeout(() => { mo.disconnect(); resolve(n); }, 1500);
  }));
  expect(changes).toBe(0);
  await page.evaluate(() => window.onAppPause(false));
  await expect(box).not.toHaveClass(/\brest\b/, { timeout: 6000 });
});

test('a paused song stops the word that is filling, and it goes on from there when the song plays again', async ({ page }) => {
  await showLyrics(page, { style: 'sing' });
  const box = page.locator('.w-lyrics');
  const state = () => page.evaluate(() => [...document.querySelectorAll('.w-lyrics .st .sw.now')].map((e) => getComputedStyle(e).animationPlayState));
  await expect(box).not.toHaveClass(/\brest\b/);
  await page.evaluate(() => fetch('/agent/api/media/pause', { method: 'POST' }));
  await expect(box).toHaveClass(/\brest\b/, { timeout: 5000 });
  // the position stands still too, so the same word is still the one that is filling
  const word = await page.evaluate(() => document.querySelector('.w-lyrics .st .sw.now')?.textContent || '');
  expect(word).not.toBe(''); // a word is being sung, so the checks below look at something
  const paused = await state();
  expect(paused.length).toBeGreaterThan(0);
  expect(paused.every((x) => x === 'paused')).toBe(true);
  await page.waitForTimeout(1200);
  expect(await page.evaluate(() => document.querySelector('.w-lyrics .st .sw.now')?.textContent || '')).toBe(word);
  await page.evaluate(() => fetch('/agent/api/media/play', { method: 'POST' }));
  await expect(box).not.toHaveClass(/\brest\b/, { timeout: 6000 });
  await expect.poll(async () => { const s = await state(); return s.length > 0 && s.every((x) => x === 'running'); }, { timeout: 4000 }).toBe(true);
});

test('a lyrics widget on a sub page rests while the page is closed, and plays when it is open', async ({ page }) => {
  await page.addInitScript(() => localStorage.setItem('pb.hw', '1'));
  await page.goto('/panel/');
  await page.evaluate(() => {
    const cfg = JSON.parse(localStorage.getItem('pb-demo-config') || 'null') || {};
    localStorage.setItem('pb-demo-config', JSON.stringify({ ...cfg, night: { enabled: false }, shortcuts: [], rules: [], pages: [
      { id: 'one', title: 'One', icon: '', enabled: true, widgets: [{ id: 'n', type: 'note', x: 0, y: 0, w: 12, h: 6, options: { text: 'Page one' } }] },
      { id: 'lyr-sub', title: 'Lyrics', icon: '', enabled: true, subPage: true, widgets: [{ id: 'l', type: 'lyrics', x: 0, y: 0, w: 12, h: 6, options: { lookup: true, style: 'sing' } }] },
    ] }));
  });
  await page.reload();
  const box = page.locator('.w-lyrics');
  // the closed page keeps its place at the pager's edge, only hidden: it is not on screen all the same
  await expect(box).toHaveClass(/\bstaged\b/);
  await expect(box).toHaveClass(/\brest\b/, { timeout: 4000 });
  await page.evaluate(async () => (await import('/panel/main.js')).openSubPage('lyr-sub'));
  await expect(box).not.toHaveClass(/\brest\b/, { timeout: 4000 });
  await page.evaluate(async () => (await import('/panel/main.js')).leaveSubPage());
  await expect(box).toHaveClass(/\brest\b/, { timeout: 4000 });
});

test('a line drawn while the song is paused is whole, not stopped at the start of its entrance', async ({ page }) => {
  await showLyrics(page, { style: 'sing' });
  const box = page.locator('.w-lyrics');
  await page.evaluate(() => fetch('/agent/api/media/pause', { method: 'POST' }));
  await expect(box).toHaveClass(/\brest\b/, { timeout: 5000 });
  await page.evaluate(() => { window.__oldStage = document.querySelector('.w-lyrics .st'); });
  // two songs on, and round to the first one again (the demo has three): the stage is made again while the widget rests
  for (let i = 0; i < 3; i++) { await page.evaluate(() => fetch('/agent/api/media/next', { method: 'POST' })); await page.waitForTimeout(1200); }
  await expect.poll(() => page.evaluate(() => { const s = document.querySelector('.w-lyrics .st'); return !!s && s !== window.__oldStage; }), { timeout: 8000 }).toBe(true);
  await expect.poll(() => page.evaluate(() => Number(getComputedStyle(document.querySelector('.w-lyrics .st')).opacity)), { timeout: 3000 }).toBe(1);
  await expect(box).toHaveClass(/\brest\b/);
});

test('a seek inside the word that is filling starts its fill again from the new place', async ({ page }) => {
  await showLyrics(page, { style: 'sing' });
  const box = page.locator('.w-lyrics');
  await page.evaluate(() => fetch('/agent/api/media/pause', { method: 'POST' })); // the song stands still, so the numbers do too
  await expect(box).toHaveClass(/\brest\b/, { timeout: 5000 });
  const read = () => page.evaluate(() => {
    const e = document.querySelector('.w-lyrics .st .sw.now');
    return e && { word: e.textContent, el: parseFloat(e.style.getPropertyValue('--el')), dur: parseFloat(e.style.getPropertyValue('--dur')) };
  });
  // a place we know: a little into the third word of the first line (9 s in, "beneath"), where its fill has not finished
  await page.evaluate(() => fetch('/agent/api/media/seek?ms=9000', { method: 'POST' }));
  await expect.poll(async () => { const r = await read(); return !!r && r.word === 'beneath' && r.el > 100 && r.el < r.dur / 2; }, { timeout: 8000 }).toBe(true);
  const first = await read();
  // inside the same word: towards the end of it when it has just begun, towards its start when it is nearly over
  const shift = Math.round(first.el < first.dur / 2 ? (first.dur - first.el) * 0.85 : -first.el * 0.85);
  expect(Math.abs(shift)).toBeGreaterThan(360); // more than the widget lets a fill drift from the song
  await page.evaluate(async (shift) => {
    const m = await (await fetch('/agent/api/media')).json();
    await fetch('/agent/api/media/seek?ms=' + Math.round((m.posMs ?? m.media?.posMs) + shift), { method: 'POST' });
  }, shift);
  await expect.poll(async () => { const r = await read(); return r && r.word === first.word ? Math.abs(r.el - (first.el + shift)) < 200 : false; }, { timeout: 8000 }).toBe(true);
});

test('a fill that is done is not started again while the song goes on to the next line', async ({ page }) => {
  await showLyrics(page, { style: 'thread' });
  // the last word of a line is done long before the next line comes (the demo: "glow" is done by 10.8 s, the next line is at 14 s)
  await page.evaluate(() => fetch('/agent/api/media/seek?ms=10900', { method: 'POST' }));
  const word = page.locator('.w-lyrics .st .tw.now');
  await expect(word).toHaveText('glow', { timeout: 8000 });
  await page.waitForTimeout(400); // the seek is taken in (the player's answer comes a moment after it)
  // a restart takes `now` off the word and puts it back; the line moving on (the word becomes past) is not one, whenever it comes
  await page.evaluate(() => { window.__starts = 0; new MutationObserver((rs) => { for (const r of rs) {
    if (r.target.textContent === 'glow' && / now\b/.test(' ' + r.oldValue) && /\bnow\b/.test(r.target.className)) window.__starts++;
  } }).observe(document.querySelector('.w-lyrics .st'), { attributes: true, subtree: true, attributeFilter: ['class'], attributeOldValue: true }); });
  await page.waitForTimeout(1000);
  expect(await page.evaluate(() => window.__starts)).toBe(0);
});

test('a small seek inside the filling word starts its fill again too, even while the song is paused', async ({ page }) => {
  await showLyrics(page, { style: 'sing' });
  const box = page.locator('.w-lyrics');
  await page.evaluate(() => fetch('/agent/api/media/pause', { method: 'POST' }));
  await expect(box).toHaveClass(/\brest\b/, { timeout: 5000 });
  const read = () => page.evaluate(() => {
    const e = document.querySelector('.w-lyrics .st .sw.now');
    return e && { word: e.textContent, el: parseFloat(e.style.getPropertyValue('--el')), dur: parseFloat(e.style.getPropertyValue('--dur')) };
  });
  await page.evaluate(() => fetch('/agent/api/media/seek?ms=9000', { method: 'POST' }));
  await expect.poll(async () => { const r = await read(); return !!r && r.word === 'beneath' && r.el > 100 && r.el < r.dur / 2; }, { timeout: 8000 }).toBe(true);
  const first = await read();
  // 150 ms on: less than the widget lets a fill drift, so only the seek itself says the fill has to move
  await page.evaluate(async () => { const ms = 9150; (await import('/panel/main.js')).seekMedia(ms); await fetch('/agent/api/media/seek?ms=' + ms, { method: 'POST' }); });
  await expect.poll(async () => { const r = await read(); return !!r && r.word === first.word && Math.abs(r.el - (first.el + 150)) < 60; }, { timeout: 8000 }).toBe(true);
});

test('a small seek whose answer comes before the widget draws again still moves the fill', async ({ page }) => {
  await showLyrics(page, { style: 'sing' });
  const box = page.locator('.w-lyrics');
  await page.evaluate(() => fetch('/agent/api/media/pause', { method: 'POST' }));
  await expect(box).toHaveClass(/\brest\b/, { timeout: 5000 });
  const read = () => page.evaluate(() => {
    const e = document.querySelector('.w-lyrics .st .sw.now');
    return e && { word: e.textContent, el: parseFloat(e.style.getPropertyValue('--el')) };
  });
  await page.evaluate(() => fetch('/agent/api/media/seek?ms=9000', { method: 'POST' }));
  await expect.poll(async () => { const r = await read(); return !!r && r.word === 'beneath' && r.el > 100; }, { timeout: 8000 }).toBe(true);
  const first = await read();
  // the seek and the player's reading of it in one go, with no redraw between them
  await page.evaluate(async () => {
    const m = await import('/panel/main.js');
    fetch('/agent/api/media/seek?ms=9150', { method: 'POST' });
    m.seekMedia(9150);
    m.applyState({ ...m.D.state, ts: Date.now(), media: { ...m.D.state.media, posMs: 9150, ageMs: 0 } });
  });
  await expect.poll(async () => { const r = await read(); return !!r && r.word === first.word && Math.abs(r.el - (first.el + 150)) < 60; }, { timeout: 4000 }).toBe(true);
});

test('a live recording of the song is looked up again, an album that arrives late is not', async ({ page }) => {
  await showLyrics(page, { style: 'sing' });
  await page.evaluate(() => {
    window.__lookups = 0; window.__rec = null;
    const original = window.fetch;
    window.fetch = async (input, init) => {
      const url = String(input.url || input);
      if (url.includes('/api/lyrics')) window.__lookups++;
      const res = await original(input, init);
      if (!window.__rec || !/\/api\/state\b/.test(url)) return res;
      const body = await res.clone().json();
      if (body.media) Object.assign(body.media, window.__rec);
      return new Response(JSON.stringify(body), { status: res.status, headers: { 'Content-Type': 'application/json' } });
    };
  });
  const lookups = () => page.evaluate(() => window.__lookups);
  await page.waitForTimeout(1500);
  const base = await lookups();
  // the same song, its album and length not known yet (they come later): nothing is looked up again, the lyrics stay
  await page.evaluate(() => { window.__rec = { album: '', durMs: 0 }; });
  await page.waitForTimeout(2500);
  expect(await lookups()).toBe(base);
  await expect(page.locator('.w-lyrics')).toHaveClass(/\bstaged\b/);
  // an album and a length that differ from the ones the song had: another recording of it (live, say), with its own lyrics
  await page.evaluate(() => { window.__rec = { album: 'Live at the Harbour', durMs: 301000 }; });
  await expect.poll(lookups, { timeout: 8000 }).toBeGreaterThan(base);
});

test('a fill that was frozen while the widget was out of sight goes on with the song, not behind it', async ({ page }) => {
  await showLyrics(page, { style: 'sing' });
  const read = () => page.evaluate(() => {
    const e = document.querySelector('.w-lyrics .st .sw.now');
    return e && { word: e.textContent, el: parseFloat(e.style.getPropertyValue('--el')), dur: parseFloat(e.style.getPropertyValue('--dur')) };
  });
  // the song goes on from the start of the first line; a word of the line with plenty of its time left is the one to watch
  await page.evaluate(() => fetch('/agent/api/media/seek?ms=7600', { method: 'POST' }));
  await expect.poll(async () => { const r = await read(); return !!r && r.dur - r.el > 400; }, { timeout: 8000, intervals: [30] }).toBe(true); // a short window: look often
  const first = await read();
  await page.evaluate(() => window.onAppPause(true)); // out of sight: the fill is frozen
  await page.waitForTimeout(160); // (the word is 0.7 s long: the song is still inside it when the app is back)
  await page.evaluate(() => window.onAppPause(false));
  // back inside the same word: its fill starts again where the song is now, not where it was frozen
  await expect.poll(async () => { const r = await read(); return !!r && r.word === first.word && r.el > first.el + 100; }, { timeout: 4000, intervals: [30] }).toBe(true);
});

test('Vinyl lights the word that is being sung as well as the ones before it, and the record stays round in a narrow widget', async ({ page }) => {
  await showLyrics(page, { style: 'vinyl' }, { size: { w: 4, h: 6 } });
  // the song stands still at a known word in the middle of the first line ("beneath": two words are sung, the rest to come)
  await page.evaluate(() => fetch('/agent/api/media/pause', { method: 'POST' }));
  await page.evaluate(() => fetch('/agent/api/media/seek?ms=9000', { method: 'POST' }));
  await expect(page.locator('.w-lyrics .st .vw.now')).toHaveText('beneath', { timeout: 8000 });
  const colours = await page.evaluate(() => {
    const of = (s) => [...document.querySelectorAll('.w-lyrics .st ' + s)].map((e) => getComputedStyle(e).color);
    return { now: of('.vw.now'), past: of('.vw.past'), next: of('.vw.next') };
  }); // one read, so a line change cannot come between them
  const white = 'rgb(255, 255, 255)';
  expect(colours.now).toEqual([white]);
  expect(colours.past.length).toBeGreaterThan(0);
  expect(colours.past.every((c) => c === white)).toBe(true);
  expect(colours.next.length).toBeGreaterThan(0);
  expect(colours.next.every((c) => c !== white)).toBe(true);
  await expect(page.locator('.w-lyrics .st')).toHaveClass(/\btall\b/); // the narrow widget stacks the record above the words
  const rec = await page.locator('.w-lyrics .vy-rec').boundingBox();
  expect(Math.abs(rec.width - rec.height)).toBeLessThan(1.5);
});


// fork: the lyrics can be moved by hand to find a line and play the song from it
async function swipeUp(page, sel, px) {
  const b = await page.locator(sel).boundingBox();
  const x = b.x + b.width / 3, y = b.y + b.height * 0.75;
  const cdp = await page.context().newCDPSession(page);
  await cdp.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x, y }] });
  for (let i = 1; i <= 12; i++) {
    await cdp.send('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: [{ x, y: y - (px * i) / 12 }] });
    await page.waitForTimeout(16);
  }
  await page.waitForTimeout(100); // held still at the end: no roll
  await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
}

// fork: how the translation appears under a style, and a style for "Only the translation"
const seekTo = (page, i) => page.evaluate((i) => document.querySelectorAll('.w-lyrics .sc-l:not(.head)')[i].click(), i);

test('the translation is at the bottom unless told otherwise, also with a choice that is gone', async ({ page }) => {
  for (const extra of [{}, { translateLook: 'now' }]) {
    await showLyrics(page, { style: 'scroll', translate: 'both', ...extra });
    await expect(page.locator('.ly-under .ly-tl')).toHaveText(/^ES: /);
    await expect(page.locator('.ly-under .cw.now')).toHaveCount(1);
  }
});

test('without the song\'s timing the translation is lit whole, under the original and on its own', async ({ page }) => {
  const errors = errorsOf(page);
  await showLyrics(page, { style: 'scroll', translate: 'both', translateTimed: false });
  await expect(page.locator('.ly-under .ly-tl')).toHaveText(/^ES: /);
  await expect(page.locator('.ly-under .cw')).toHaveCount(0);
  for (const style of ['thread', 'sing', 'poster', 'neon', 'vinyl', 'scroll']) {
    await showLyrics(page, { style, translate: 'only', translateTimed: false });
    await expect(page.locator('.st')).toContainText(/ES:/i);
    await expect(page.locator('.st .past').first()).toBeVisible();
    await expect(page.locator('.st .now:not(.th-b), .st .next')).toHaveCount(0);
  }
  await seekTo(page, 14);
  await expect(page.locator('.sc-l.on')).toHaveText('ES: Echoes answer every time I call');
  await expect(page.locator('.sc-l.on .cw:not(.past)')).toHaveCount(0);
  expect(errors).toEqual([]);
});

test('softly at the bottom: room under it, its words light with the song, the old line fades out', async ({ page }) => {
  const errors = errorsOf(page);
  await showLyrics(page, { style: 'scroll', translate: 'both', translateLook: 'soft' });
  await expect(page.locator('.ly-under .ly-tl')).toHaveText(/^ES: /);
  await expect(page.locator('.ly-under .cw.now')).toHaveCount(1);
  await page.waitForTimeout(900);
  const room = await page.evaluate(() => document.querySelector('.w-lyrics').getBoundingClientRect().bottom - document.querySelector('.ly-under .ly-tl').getBoundingClientRect().bottom);
  expect(room).toBeGreaterThan(18);
  await seekTo(page, 14);
  await expect(page.locator('.ly-under .ly-tl.out')).toHaveCount(1);
  await expect(page.locator('.ly-under .ly-tl:not(.out)')).toHaveText('ES: Echoes answer every time I call');
  await expect(page.locator('.ly-under .ly-tl')).toHaveCount(1);
  expect(errors).toEqual([]);
});

test('softly under the sung line: it goes with its line, and the words can be left unlit', async ({ page }) => {
  const errors = errorsOf(page);
  await showLyrics(page, { style: 'scroll', translate: 'both', translateLook: 'line' });
  await expect(page.locator('.sc-l.on .ly-tl')).toHaveText(/^ES: /);
  await expect(page.locator('.ly-under')).toBeHidden();
  await expect(page.locator('.sc-l.on .ly-tl .cw.now')).toHaveCount(1);
  await seekTo(page, 14);
  await expect(page.locator('.sc-l.on .ly-tl')).toHaveText('ES: Echoes answer every time I call');
  await expect(page.locator('.ly-tl')).toHaveCount(1);
  await page.waitForTimeout(1000);
  const at = await page.evaluate(() => { const b = document.querySelector('.w-lyrics').getBoundingClientRect(), r = document.querySelector('.sc-l.on').getBoundingClientRect(); return (r.top + r.height / 2 - b.top) / b.height; });
  expect(Math.abs(at - 0.42)).toBeLessThan(0.06);
  await showLyrics(page, { style: 'scroll', translate: 'both', translateLook: 'line', translateTimed: false });
  await expect(page.locator('.sc-l.on .ly-tl')).toHaveText(/^ES: /);
  await expect(page.locator('.ly-tl .cw')).toHaveCount(0);
  await showLyrics(page, { style: 'sing', translate: 'both', translateLook: 'line' }); // no place of its own there: at the bottom
  await expect(page.locator('.ly-under .ly-tl')).toHaveText(/^ES: /);
  expect(errors).toEqual([]);
});

test('only the translation takes the style, its words lighting with the song; the list stays a list', async ({ page }) => {
  const errors = errorsOf(page);
  await showLyrics(page, { style: 'scroll', translate: 'only' });
  await expect(page.locator('.sc-l.on')).toHaveText(/^ES: /);
  await expect(page.locator('.sc-l.on .cw.now')).toHaveCount(1);
  await expect(page.locator('.sc-l', { hasText: 'Ooh, the line is open' })).toHaveText('Ooh, the line is open');
  await expect(page.locator('.ly-under')).toBeHidden();
  await seekTo(page, 14);
  await expect(page.locator('.sc-l.on')).toHaveText('ES: Echoes answer every time I call');
  await showLyrics(page, { style: 'list', translate: 'only' });
  await expect(page.locator('.w-lyrics')).not.toHaveClass(/staged/);
  await expect(page.locator('.ly-line.translated').first()).toHaveText(/^ES: /);
  expect(errors).toEqual([]);
});

test('a translated word lights when the same share of the original is sung', async ({ page }) => {
  await page.goto('/panel/');
  const at = await page.evaluate(async () => {
    const { translatedWords } = await import('/panel/widgets/lyric-translation.js');
    const w = (...a) => a.map((at) => ({ text: 'x', glue: false, at }));
    return [translatedWords(w(0, 0.8), w(0, 0.5), w(0, 0.25, 0.5, 0.75)).map((x) => x.at), translatedWords([], [], w(0, 0.5)).map((x) => x.at)];
  });
  expect(at[0].map((x) => +x.toFixed(3))).toEqual([0, 0.4, 0.8, 0.9]);
  expect(at[1]).toEqual([0, 0.5]);
});

test.describe('moved by hand', () => {
  test.use({ hasTouch: true, isMobile: true });
  // where the lit line's middle is, as a share of the box
  const litAt = (page, line) => page.evaluate((line) => {
    const box = document.querySelector('.w-lyrics').getBoundingClientRect(), r = document.querySelector(line).getBoundingClientRect();
    return (r.top + r.height / 2 - box.top) / box.height;
  }, line);

  for (const [style, line, lit, scroller, translateLook = 'soft'] of [['scroll', '.sc-l', '.sc-l.on', '.sc'], ['list', '.ly-line', '.ly-line.now', '.ly-list'], ['scroll', '.sc-l', '.sc-l.on', '.sc', 'line']]) {
    test(`${style}, translation ${translateLook}: a swipe moves the lyrics, they wait, a tapped line plays from there, and untouched they go back`, async ({ page }) => {
      const errors = errorsOf(page);
      await showLyrics(page, { style, translate: 'both', translateLook, background: 'cover' });
      await page.waitForTimeout(1500);
      const home = await litAt(page, lit);
      const top = () => page.locator(scroller).evaluate((e) => e.scrollTop);
      const before = await top();
      await swipeUp(page, '.w-lyrics', 150);
      const moved = await top();
      expect(moved).toBeGreaterThan(before + 100);
      await page.waitForTimeout(2500);
      expect(Math.abs((await top()) - moved)).toBeLessThan(3); // it waits, whatever line is sung meanwhile
      // left alone: back to the sung line
      await expect.poll(async () => Math.abs((await litAt(page, lit)) - home) < 0.12, { timeout: 6000 }).toBe(true);
      // moved again, and the last line that is in sight tapped
      await swipeUp(page, '.w-lyrics', 150);
      const target = await page.evaluate(({ line, scroller }) => {
        const s = document.querySelector(scroller).getBoundingClientRect();
        const all = [...document.querySelectorAll(line)];
        const i = all.map((e) => { const r = e.getBoundingClientRect(); return !/gap|head/.test(e.className) && r.top > s.top + s.height * 0.4 && r.bottom < s.top + s.height * 0.8; }).lastIndexOf(true);
        const r = all[i].getBoundingClientRect();
        return { i, x: r.left + 40, y: r.top + r.height / 2 };
      }, { line, scroller });
      await page.touchscreen.tap(target.x, target.y);
      await expect(page.locator(line).nth(target.i)).toHaveClass(/\b(on|now)\b/, { timeout: 1500 });
      await expect.poll(async () => Math.abs((await litAt(page, lit)) - home) < 0.12, { timeout: 2500 }).toBe(true);
      expect(errors).toEqual([]);
    });
  }
});
