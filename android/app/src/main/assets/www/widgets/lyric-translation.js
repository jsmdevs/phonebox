// Fork: the translation under a Lyric style (Synced lyrics, "Original with the translation below"): when each of its words lights,
// and the element that draws them.

/**
 * The words of a translated line, each with when it lights (a share of the time the line is sung, as lineWords gives them). The
 * original's words have times, the translation's do not: a word lights when the same share of the original has been sung, so the
 * translation waits where the singer waits. The two languages order their words differently, so inside a line it is approximate.
 * `ws`: the original's words with their times; `even`: the same words with even-handed times; `other`: the translation's words, even-handed.
 */
export function translatedWords(ws, even, other) {
  if (!ws.length || ws.length !== even.length) return other;
  const pts = ws.map((w, k) => [even[k].at, w.at]);
  pts.push([1, 1]);
  let k = 0;
  return other.map((w) => {
    while (k < pts.length - 2 && pts[k + 1][0] <= w.at) k++;
    const [x0, y0] = pts[k], [x1, y1] = pts[k + 1];
    return { text: w.text, glue: w.glue, at: x1 > x0 ? y0 + (y1 - y0) * Math.max(0, w.at - x0) / (x1 - x0) : y0 };
  });
}

/**
 * One translated line: { el, set(pos, rate, playing, again) }. `ws` null: plain text that does not fill. set() marks the words sung,
 * being sung and to come at `pos` (ms since the line began) and returns when the next one lights (Infinity after the last). The word
 * being sung fills by the styles' own CSS animation, started again only after a jump or when it drifted `drift` ms from the song.
 */
export function translatedLine(h, text, ws, span, { rtl = false, drift = 350 } = {}) {
  const el = h('div', 'ly-tl');
  el.dir = rtl ? 'rtl' : 'ltr';
  if (!ws) { el.append(text); return { el, set: () => Infinity }; }
  const spans = ws.map((w) => h('span', 'cw next', w.text));
  spans.forEach((s, i) => el.append(s, i < spans.length - 1 && !ws[i].glue ? ' ' : ''));
  let shown = 0, fill = null;
  return {
    el,
    set(pos, rate, playing, again) {
      let n = 0;
      for (const w of ws) if (pos >= w.at * span) n++;
      const next = n < ws.length ? ws[n].at * span : Infinity;
      const now = performance.now();
      if (n > 0) {
        const start = ws[n - 1].at * span;
        const dur = Math.max(150, Math.min(n < ws.length ? next : span, start + 1600) - start);
        const f = { dur: Math.round(dur / rate), el: Math.round(Math.max(0, Math.min(dur, pos - start)) / rate), t: now, playing };
        const s = spans[n - 1];
        const off = fill && Math.abs(f.el - Math.min(fill.dur, fill.el + (fill.playing ? now - fill.t : 0)));
        if (n !== shown || again || !fill || f.dur !== fill.dur || off > drift) {
          s.style.setProperty('--dur', f.dur + 'ms');
          s.style.setProperty('--el', f.el + 'ms');
          if (n === shown) { s.className = 'cw'; void s.offsetWidth; } // the same word again: its fill starts over from where it should be
          fill = f;
        } else if (fill.playing !== playing) fill = { ...f, el: Math.min(fill.dur, fill.el + (fill.playing ? now - fill.t : 0)) };
      } else fill = null;
      shown = n;
      spans.forEach((s, i) => { const c = 'cw ' + (i < n - 1 ? 'past' : i === n - 1 ? 'now' : 'next'); if (s.className !== c) s.className = c; });
      return next;
    },
  };
}
