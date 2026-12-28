// The ways the Synced lyrics widget can draw the sung line (Lyric style). Each style gets the same facts (the lines, which one
// is being sung, how many of its words have landed, the cover's colours) and draws them its own way; the word being sung fills
// with light by a CSS animation the widget starts part-way in (--dur, --el), so no frame loop is needed.
//
// The looks and the way of drawing them are adapted from backlit (https://github.com/VedSoni-dev/backlit), MIT licence,
// Copyright (c) 2026 VedSoni-dev. Rebuilt for this panel: plain DOM instead of React, container units instead of the
// viewport's, colours as r, g, b triplets (so no colour-mix()) and system fonts only.

export const LOOKS = ['thread', 'sing', 'poster', 'flash', 'neon', 'vinyl', 'scroll'];

/** A small seeded random, so a line's tilts and colours stay put whenever it is drawn. */
function rnd(seed) {
  let a = seed >>> 0;
  return () => {
    a |= 0; a = (a + 0x6d2b79f5) | 0;
    let t = Math.imul(a ^ (a >>> 15), 1 | a);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}
const hashStr = (s) => { let x = 2166136261; for (let i = 0; i < s.length; i++) x = Math.imul(x ^ s.charCodeAt(i), 16777619); return x >>> 0; };

const hexRgb = (hex) => { const n = parseInt(String(hex).slice(1), 16); return [(n >> 16) & 255, (n >> 8) & 255, n & 255]; };
const lum = (hex) => { const [r, g, b] = hexRgb(hex); return (0.299 * r + 0.587 * g + 0.114 * b) / 255; };
const mix = (a, b, k) => { const x = hexRgb(a), y = hexRgb(b); return x.map((v, i) => Math.round(v * k + y[i] * (1 - k))).join(', '); };

/** The colours the styles use, as custom properties on the box: --c0..--c3 and, for translucent uses, --c0-rgb.. */
export function paintColours(box, colours) {
  const c = colours && colours.length ? colours : ['#ff2fb3', '#8f3dff', '#ff5a7a'];
  const at = (i) => c[i] || c[Math.min(i, c.length - 1)] || c[0];
  const st = box.style;
  for (let i = 0; i < 4; i++) {
    st.setProperty('--c' + i, at(i));
    st.setProperty('--c' + i + '-rgb', hexRgb(at(i)).join(', '));
  }
  st.setProperty('--on-c0', lum(at(0)) > 0.55 ? '#141414' : '#fff');
  st.setProperty('--sung', 'rgb(' + mix('#ffffff', at(0), 0.86) + ')'); // a sung word: white, a little warmed by the cover
  st.setProperty('--c0-lit', 'rgb(' + mix(at(0), '#ffffff', 0.22) + ')');
}

/**
 * One style's stage. env: { h, lines, wordsOf(i) -> [{ t, text, glue }], colours(), art(), title(), artist(), seek(i) | null,
 * scriptOf(i) -> { rtl, complex }, center, translation(i) -> element | null (fork: Scroll draws it under the sung line) }. Returns { el, build(index, sung, fill), setSung(sung, fill), resize(), destroy() }:
 * build() draws the sung line (a new line animates in), setSung() only moves the words' past / now / next marks (again = true: the word being sung fills from a new place).
 */
export function createStage(look, env) {
  const { h, lines } = env;
  const root = h('div', `st st-${look} ${env.center ? 'center' : 'left'}`);
  root.setAttribute('aria-live', 'polite');
  let spans = [], index = -2, sung = 0, fill = null, extra = null, seekable = false, browsing = false;
  const shell = {}; // what a style keeps from one line to the next, so its list keeps gliding

  const dots = () => h('span', 'ly-dots', h('i'), h('i'), h('i'));
  const textLine = (from, dir) => { for (let i = from; i >= 0 && i < lines.length; i += dir) if (lines[i].text) return lines[i]; return null; };
  const groupsOf = (i) => (i >= 0 && lines[i] && lines[i].text ? env.wordsOf(i).map((w, k) => ({ text: w.text, first: k, last: k, glue: !!w.glue })) : []);
  const stOf = (g) => (sung - 1 > g.last ? 'past' : sung - 1 >= g.first ? 'now' : 'next');
  /** The word being sung fills with light over the time it is sung: a CSS animation started part-way in. */
  const markNow = (el) => { if (fill) { el.style.setProperty('--dur', fill.dur + 'ms'); el.style.setProperty('--el', fill.el + 'ms'); } };
  const introGroups = () => { const t = env.title(); return t ? t.split(/\s+/).map((w, k) => ({ text: w, first: k, last: k })) : []; };
  const nowGroup = (gs) => { let k = -1; gs.forEach((g, i) => { if (sung - 1 >= g.first) k = i; }); return k; };
  const joinWords = (gs) => gs.map((g, i) => g.text + (i < gs.length - 1 && !g.glue ? ' ' : '')).join('');
  const setVars = (el, vars) => { for (const k in vars) el.style.setProperty(k, vars[k]); };
  /** The words of a line as spans with their state: sung, being sung, still to come. */
  const words = (gs, cls) => {
    const frag = document.createDocumentFragment();
    gs.forEach((g, i) => {
      const st = stOf(g);
      const el = h('span', `${cls} ${st}`, g.text);
      if (st === 'now') markNow(el);
      spans.push({ el, g, cls });
      frag.append(el, i < gs.length - 1 && !g.glue ? ' ' : '');
    });
    return frag;
  };

  /** A line is a button while the player can be moved (the widget says when), as the list's lines are. */
  const markSeekable = () => {
    const S = shell.scroll;
    if (!S) return;
    S.lis.forEach((li, i) => {
      if (seekable && env.seek && lines[i].text) { li.tabIndex = 0; li.setAttribute('role', 'button'); } else { li.removeAttribute('tabindex'); li.removeAttribute('role'); }
    });
  };

  const BUILD = {
    // ---- Thread: a conversation, one bubble a line, the words typing themselves in
    thread() {
      const side = (i) => (Math.floor(i / 2) % 2 ? 'r' : 'l');
      if (!shell.thread) {
        const art = env.art();
        const av = h('span', 'th-av');
        if (art) av.style.backgroundImage = `url("${art}")`;
        const list = h('div', 'th-list');
        shell.thread = { rows: new Map(), list, typing: null, root: h('div', 'th', h('header', 'th-head', av, h('span', '', h('b', '', env.title()), h('small', '', env.artist()))), list) };
      }
      const T = shell.thread;
      const shown = [];
      for (let i = index; i >= 0 && shown.length < 7; i--) if (lines[i].text || i === index) shown.unshift(i);
      for (const [i, row] of T.rows) if (!shown.includes(i)) { row.remove(); T.rows.delete(i); }
      if (index < 0 && !T.typing) { T.typing = h('div', 'th-row', h('div', 'th-in', h('div', 'th-b l tail typing', dots()))); T.list.append(T.typing); }
      if (index >= 0 && T.typing) { T.typing.remove(); T.typing = null; }
      shown.forEach((i, k) => {
        const l = lines[i], age = shown.length - 1 - k, s2 = side(i);
        const nx = shown[k + 1];
        const tail = nx === undefined || side(nx) !== s2;
        let row = T.rows.get(i);
        if (!row) { row = h('div', 'th-row', h('div', 'th-in', h('div', 'th-b'))); T.rows.set(i, row); }
        row.className = 'th-row' + (s2 === 'r' ? ' r' : '');
        row.dataset.age = String(Math.min(age, 6));
        const b = row.firstChild.firstChild;
        b.className = `th-b ${s2}${tail ? ' tail' : ''}${age === 0 ? ' now' : ''}`;
        const live = age === 0 && !!l.text;
        if (live && !b.dataset.live) { b.replaceChildren(words(groupsOf(i), 'tw')); b.dataset.live = '1'; }
        else if (!live && (b.dataset.live || !b.firstChild)) { delete b.dataset.live; b.replaceChildren(...(l.text ? [l.text] : [dots()])); }
      });
      // in lyric order: a row still there stays where it is (moving one would play its entrance again), a new one goes before the
      // row that follows it, so after a seek back the sung line is still the last bubble
      let after = null;
      for (let k = shown.length - 1; k >= 0; k--) {
        const row = T.rows.get(shown[k]);
        if (row.parentNode !== T.list || row.nextSibling !== after) T.list.insertBefore(row, after);
        after = row;
      }
      return T.root;
    },
    // ---- Sing: one big line, each word filling with light as it is sung
    sing() {
      if (index < 0) return h('div', 'sg', h('p', 'sg-cur intro', env.title()), h('p', 'sg-next', env.artist()));
      const prev = textLine(index - 1, -1), next = textLine(index + 1, 1);
      const cur = h('p', 'sg-cur');
      if (lines[index].text) cur.append(words(groupsOf(index), 'sw')); else cur.append(dots());
      return h('div', 'sg', h('p', 'sg-prev', prev ? prev.text : ''), cur, h('p', 'sg-next', next ? next.text : ''));
    },
    // ---- Poster: the line set in big condensed type, every row filling the width, words inking in
    poster() {
      const intro = index < 0;
      const gs = intro ? introGroups() : groupsOf(index);
      const total = gs.reduce((a, g) => a + g.text.length + 1, 0);
      const n = Math.min(6, Math.max(1, Math.round(total / 9))), target = total / n;
      const rows = []; let row = [], len = 0;
      for (const g of gs) {
        if (row.length && len + g.text.length > target * 1.3 && rows.length < 5) { rows.push(row); row = []; len = 0; }
        row.push(g); len += g.text.length + 1;
      }
      if (row.length) rows.push(row);
      const c = env.colours();
      const measure = h('div', 'po-measure', ...rows.map((r) => h('span', '', joinWords(r))));
      measure.setAttribute('aria-hidden', 'true');
      const box = h('div', 'po', measure, h('div', 'po-tag', h('span', '', env.artist()), h('span', '', env.title())));
      const holder = h('div', 'po-rows');
      if (!intro && lines[index] && !lines[index].text) {
        const gap = h('p', 'po-row gap', '\u266a'); gap.style.fontSize = '160px'; holder.append(gap);
      } else rows.forEach((r, ri) => {
        const ink = ri % 2 ? c[(ri >> 1) % c.length] || '#fff' : '#fff';
        const p = h('p', 'po-row');
        setVars(p, { '--ink': ink, '--ink-rgb': hexRgb(ink).join(', ') });
        p.style.fontSize = '60px';
        if (intro) p.append(h('span', 'pw past', joinWords(r))); else p.append(words(r, 'pw'));
        holder.append(p);
      });
      box.append(holder);
      // sized once it is on screen: every row as large as the width allows
      extra = () => {
        const host = root.getBoundingClientRect();
        if (!host.width) return;
        const tag = box.querySelector('.po-tag').offsetHeight || 20;
        const W = Math.min(host.width * 0.92, 1100), H = (host.height - tag) * 0.86;
        const ms = [...measure.children].map((s) => s.getBoundingClientRect().width || 1);
        let fs = ms.map((w) => (100 * W) / w);
        const lh = root.classList.contains('cx') ? 1.42 : 0.9; // the row height as a share of its type size (looser for scripts with marks)
        const sum = fs.reduce((a, f) => a + f * lh, 0);
        if (sum > H) fs = fs.map((f) => (f * H) / sum);
        [...holder.children].forEach((p, i) => { if (fs[i]) p.style.fontSize = Math.min(fs[i], H * 0.62) + 'px'; });
        holder.classList.add('fit');
      };
      return box;
    },
    // ---- Flash: one word at a time, filling the box
    flash() {
      const gs = groupsOf(index);
      const k = nowGroup(gs);
      const cur = index >= 0 ? lines[index] : null;
      const word = index < 0 ? env.title() : !cur || !cur.text ? '' : k >= 0 ? gs[k].text : '';
      let prev = '';
      if (k > 0) prev = gs[k - 1].text;
      else { const pl = textLine(index - 1, -1); if (pl) { const pg = env.wordsOf(lines.indexOf(pl)); prev = pg.length ? pg[pg.length - 1].text : ''; } }
      const seed = hashStr(`${index}:${k}`), r = rnd(seed), c = env.colours();
      const color = ['#fff', c[0], '#fff', c[1] || c[0], c[2] || '#fff'][seed % 5];
      const box = h('div', 'fl');
      if (prev) {
        const g = h('span', 'fl-ghost', prev);
        g.style.setProperty('--len', String(Math.max(3, Array.from(prev).length)));
        box.append(g);
      }
      if (word) {
        const w = h('span', 'fl-word', h('span', '', word));
        setVars(w, { '--len': String(Math.max(3, Array.from(word).length)), '--rot': (r() * 8 - 4).toFixed(1) + 'deg', '--fc-rgb': hexRgb(color).join(', ') });
        w.style.color = color;
        box.append(w);
      } else box.append(dots());
      const line = h('p', 'fl-line');
      if (index < 0) line.append(env.artist()); else if (cur && cur.text) line.append(words(gs, 'fw'));
      box.append(line);
      return box;
    },
    // ---- Neon: the line as glass tubes that buzz on word by word
    neon() {
      const c = env.colours();
      const nc = c[Math.max(0, index) % Math.max(1, c.length)] || '#ff3fae';
      const next = textLine(index + 1, 1);
      const line = h('p', 'ne-line');
      if (index < 0) line.append(h('span', 'nw past', env.title()));
      else if (lines[index].text) line.append(words(groupsOf(index), 'nw'));
      else line.append(dots());
      const box = h('div', 'ne', line, h('p', 'ne-next', index < 0 ? env.artist() : next ? next.text : ''));
      box.style.setProperty('--nc', nc);
      box.style.setProperty('--nc-rgb', hexRgb(nc).join(', '));
      box.style.setProperty('--nc-lit', 'rgb(' + mix(nc, '#ffffff', 0.22) + ')');
      return box;
    },
    // ---- Vinyl: the record turning, its label the cover, the words beside it
    vinyl() {
      if (!shell.vinyl) {
        const ring = `${env.title()} \u00b7 ${env.artist()} \u00b7 `.toLocaleUpperCase(document.documentElement.lang || undefined);
        const art = env.art();
        const NS = 'http://www.w3.org/2000/svg', XLINK = 'http://www.w3.org/1999/xlink';
        const svg = document.createElementNS(NS, 'svg');
        svg.setAttribute('class', 'vy-ring'); svg.setAttribute('viewBox', '0 0 100 100'); svg.setAttribute('aria-hidden', 'true');
        const defs = document.createElementNS(NS, 'defs');
        const path = document.createElementNS(NS, 'path');
        path.setAttribute('id', 'vy-path'); path.setAttribute('d', 'M50,50 m-21.5,0 a21.5,21.5 0 1,1 43,0 a21.5,21.5 0 1,1 -43,0');
        defs.append(path);
        const text = document.createElementNS(NS, 'text');
        const tp = document.createElementNS(NS, 'textPath');
        tp.setAttribute('href', '#vy-path'); tp.setAttributeNS(XLINK, 'xlink:href', '#vy-path'); // the second for an older web view
        tp.setAttribute('textLength', '134'); tp.setAttribute('lengthAdjust', 'spacing');
        tp.textContent = ring.repeat(Math.max(1, Math.round(60 / ring.length)));
        text.append(tp); svg.append(defs, text);
        const label = h('div', 'vy-label', h('i'));
        if (art) label.style.backgroundImage = `url("${art}")`;
        const rec = h('div', 'vy-rec', h('div', 'vy-disc', svg, label), h('div', 'vy-sheen'), h('div', 'vy-arm', h('i')));
        const wordsEl = h('div', 'vy-words');
        shell.vinyl = { rec, wordsEl, root: h('div', 'vy', rec, wordsEl) };
      }
      const V = shell.vinyl;
      const cur = index >= 0 ? lines[index] : null;
      const prev = textLine(index - 1, -1), next = textLine(index + 1, 1);
      const cw = h('p', 'vy-cur');
      if (index < 0) cw.append(h('span', 'vw past', env.title())); else if (cur && cur.text) cw.append(words(groupsOf(index), 'vw')); else cw.append(dots());
      V.wordsEl.replaceChildren(h('p', 'vy-prev', prev ? prev.text : ''), cw, h('p', 'vy-next', index < 0 ? env.artist() : next ? next.text : ''));
      return V.root;
    },
    // ---- Scroll: the whole song, gliding so the line being sung sits in focus
    scroll() {
      if (!shell.scroll) {
        const ol = h('ol', 'sc-list');
        const head = h('li', 'sc-l head', h('b', '', env.title()), h('small', '', env.artist()));
        ol.append(head);
        const lis = lines.map((l, i) => {
          const li = h('li', 'sc-l' + (l.text ? '' : ' gap'));
          if (!l.text) li.append(dots()); else li.append(l.text);
          if (env.seek && l.text) {
            li.addEventListener('click', () => env.seek(i));
            li.addEventListener('keydown', (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); env.seek(i); } });
          }
          ol.append(li);
          return li;
        });
        shell.scroll = { ol, head, lis, live: -1, root: h('div', 'sc', ol) };
        markSeekable();
      }
      const S = shell.scroll;
      // fork: where the lines near the sung one are before anything changes: with a translation under it they do not all move by the same way
      const near = env.translation && !browsing ? S.lis.filter((_, i) => Math.abs(i - index) < 6) : [];
      let before = near.map((li) => li.getBoundingClientRect().top);
      S.head.className = 'sc-l head' + (index < 0 ? ' on' : '');
      S.head.style.setProperty('--d', String(Math.min(6, index + 1)));
      S.lis.forEach((li, i) => {
        const on = i === index;
        li.className = 'sc-l' + (on ? ' on' : '') + (lines[i].text ? '' : ' gap') + (Math.abs(i - index) > 3 ? ' far' : '');
        li.style.setProperty('--d', String(Math.min(6, Math.abs(i - index))));
        // the sung line is made again whenever the stage is built again (a tap on it, say): build() has cleared the word records
        if (lines[i].text && (on || S.live === i)) {
          // fork: its translation stays where it is until the next one takes over (put back in, its animations would start again)
          for (const n of Array.from(li.childNodes)) if (n !== S.tr) n.remove();
          li.prepend(on ? words(groupsOf(i), 'cw') : lines[i].text);
        }
      });
      S.place = () => { // fork: the translation goes to the sung line, and fades where it was
        if (!env.translation || browsing) return;
        const el = env.translation(index), old = S.tr;
        if (el === old) return;
        if (old && old.parentNode) {
          old.style.top = old.offsetTop + 'px';
          old.classList.add('out');
          setTimeout(() => old.remove(), 300);
        }
        if (el) S.lis[index].append(el);
        S.tr = el;
      };
      S.place();
      S.live = index >= 0 && lines[index] && lines[index].text ? index : -1;
      // fork: the song is a real scroller, so a finger can move it. The sung line's place is set at once and the list then glides
      // there by a transform, from where it was on screen; while the user browses it stays where they left it.
      extra = () => {
        const H = S.root.clientHeight, li = S.ol.children[index + 1];
        if (!H || !li || browsing) return;
        const was = before; before = null; // fork: only for the glide to this line, not for a later change of size
        if (S.height !== H) { // room above and below, so the first and the last line reach the sung line's place too
          S.height = H;
          S.ol.style.paddingTop = Math.round(H * 0.42) + 'px'; S.ol.style.paddingBottom = Math.round(H * 0.58) + 'px';
        }
        const m = /^matrix\((.+)\)$/.exec(getComputedStyle(S.ol).transform);
        const from = S.root.scrollTop, moved = m ? parseFloat(m[1].split(',')[5]) || 0 : 0; // a glide still under way goes on from its place
        S.root.scrollTop = Math.round(li.offsetTop + li.offsetHeight / 2 - H * 0.42);
        const by = S.root.scrollTop - from + moved;
        S.ol.style.transition = 'none';
        if (was && near.length && 'translate' in S.ol.style) { // fork: each line glides from where it was (an older web view glides them as one)
          S.ol.style.transform = 'none';
          for (const l of near) { l.style.transition = 'none'; l.style.translate = '0 0'; }
          const at = near.map((l) => l.getBoundingClientRect().top);
          near.forEach((l, k) => { l.style.translate = `0 ${was[k] - at[k]}px`; });
          void S.ol.offsetWidth;
          for (const l of near) { l.style.transition = ''; l.style.translate = '0 0'; }
          return;
        }
        S.ol.style.transform = `translateY(${by}px)`;
        void S.ol.offsetWidth; // the start of the glide
        S.ol.style.transition = '';
        S.ol.style.transform = 'translateY(0)';
      };
      return S.root;
    },
  };

  return {
    el: root,
    build(i, n, f) {
      index = i; sung = n; fill = f || null; spans = []; extra = null;
      // a line in Arabic, Hebrew, Persian or Urdu reads and fills from the right; one in a script that joins or stacks its letters
      // (those and the Indic scripts, Thai, Khmer, Myanmar) gets looser type: no tight spacing or line height, no capitals
      const sc = (i >= 0 && env.scriptOf && env.scriptOf(i)) || {};
      root.classList.toggle('cx', !!sc.complex);
      // set both ways: an English line in a right-to-left interface must not inherit the interface's direction (the title card, with no line, does)
      if (i < 0) root.removeAttribute('dir'); else root.setAttribute('dir', sc.rtl ? 'rtl' : 'ltr');
      const el = BUILD[look]();
      if (root.firstChild !== el) root.replaceChildren(el); // the same element is not taken out and put back: its animations would start again
      // sizes that need the layout are worked out once it is attached
      if (extra) requestAnimationFrame(() => { if (root.isConnected && extra) extra(); });
    },
    setSung(n, f, again) {
      if (n === sung && !again) return;
      sung = n; fill = f || null;
      if (look === 'flash') { this.build(index, n, f); return; } // one word at a time: a new word is a new drawing
      for (const s of spans) {
        const st = stOf(s.g);
        if (st === 'now') markNow(s.el); // the vars first, then the class that starts the animation
        if (again && st === 'now') { s.el.className = s.cls; void s.el.offsetWidth; } // the same word again: its fill starts over from where it should be
        s.el.className = `${s.cls} ${st}`;
      }
    },
    /** The player can be moved, or cannot (any more): Scroll's lines are buttons, or not. */
    setSeekable(on) {
      if (on === seekable) return;
      seekable = on;
      markSeekable();
    },
    /** fork: the element a finger scrolls through the song, or null in a style that shows only the sung line. */
    scroller() { return shell.scroll ? shell.scroll.root : null; },
    /** fork: the user is looking through the song (every line readable, nothing pulls it back), or is done (back to the sung line). */
    setBrowsing(on) {
      if (on === browsing) return;
      browsing = on;
      root.classList.toggle('browsing', on);
      if (!on && shell.scroll && shell.scroll.place) shell.scroll.place();
      if (!on && extra) extra();
    },
    /** fork: the translation arrived: under the sung line, if this style has it there. */
    retranslate() { if (shell.scroll && shell.scroll.place) { shell.scroll.place(); if (extra) extra(); } },
    /** The box changed size: Poster sets its rows again, Scroll finds its line again. */
    resize() { if (extra) extra(); },
  };
}
