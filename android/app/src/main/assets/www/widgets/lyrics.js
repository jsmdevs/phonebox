import { API, D, api, cfg, coverGlowColours, eInk, h, haptic, icon, idle, media, mediaPosMs, mediaRate, nightOn, pulseShown, scrollBehavior, seekMedia, t } from '../main.js';
import { W } from '../registry.js';
import { emptyHider } from './helpers.js';
import { LOOKS, createStage, paintColours } from './lyric-styles.js';
import { onScreen, whenInView } from './in-view.js';
import { translatedLine, translatedWords } from './lyric-translation.js';

// ---------------------------------------------------------------- lyrics (LRCLIB, asked by the agent)

// a look is drawn this far ahead of the clock: the frame that shows a word comes a moment after the one that decides on it
const STAGE_LEAD_MS = 120;
const FILL_DRIFT_MS = 350; // the word that is filling is started again when the song's place is this far from where its fill has got to
const BROWSE_MS = 4000; // fork: lyrics moved by hand go back to the sung line this long after the last touch
const FALLBACK_COLOURS = ['#ff2fb3', '#8f3dff', '#ff5a7a']; // a song with no cover, or one that cannot be read

let gpu = null;
/**
 * Whether the page is drawn by a graphics chip. The Lyric styles move too much for software drawing (a web view without a GPU, a
 * browser with it switched off): there the widget stays the list. localStorage "pb.hw" = 1 or 0 decides it by hand (the UI tests, a
 * driver the check mistakes).
 */
export function hasGpu() {
  if (gpu !== null) return gpu;
  let forced = null;
  try { forced = localStorage.getItem('pb.hw'); } catch (_) { /* no storage */ }
  if (forced === '1' || forced === '0') return (gpu = forced === '1');
  gpu = false;
  try {
    const gl = document.createElement('canvas').getContext('webgl') || document.createElement('canvas').getContext('experimental-webgl');
    if (gl) {
      const info = gl.getExtension('WEBGL_debug_renderer_info');
      const name = info ? String(gl.getParameter(info.UNMASKED_RENDERER_WEBGL)) : '';
      gpu = !/swiftshader|llvmpipe|softpipe|software|basic render/i.test(name);
      const lose = gl.getExtension('WEBGL_lose_context');
      if (lose) lose.loseContext();
    }
  } catch (_) { /* no WebGL: no graphics chip to rely on */ }
  return gpu;
}

/**
 * Whether a Lyric style may be drawn at all: only with a graphics chip, and never with Graphics: Safe, the e-ink theme or reduced
 * motion (the looks are all movement). Otherwise the widget stays the list, whatever the option says.
 */
export function stylesAllowed() {
  // the cheap checks first, so a page that will not draw a look never tests for the graphics chip. E-ink is read from the settings
  // too: the page's own switch is thrown after the widgets are built
  if (eInk || cfg?.display?.eInk === true || document.documentElement.classList.contains('safe-gfx')) return false;
  try { if (matchMedia('(prefers-reduced-motion: reduce)').matches) return false; } catch (_) { /* no matchMedia: nothing to respect */ }
  return hasGpu();
}

// fork: "Background" (what is behind the words)
const BACKGROUNDS = ['cover', 'blur', 'black', 'panel', 'color', 'picture'];

/**
 * What a widget draws behind its words: one of BACKGROUNDS. Without a choice (or with one that has no picture yet) it is what each
 * Lyric style has always had: the cover in Scroll, the panel's own card in the others. The e-ink theme always keeps the card.
 */
export function backgroundOf(o, look) {
  if (eInk || cfg?.display?.eInk === true) return 'panel';
  const usual = look === 'scroll' ? 'cover' : 'panel';
  if (!BACKGROUNDS.includes(o.background) || (o.background === 'picture' && !ownPicture(o))) return usual;
  return o.background;
}

/** The widget's own picture (a data: address the settings page made), or '' when it has none or it is not a picture. */
export function ownPicture(o) {
  const s = String(o.backgroundPicture || '');
  return /^data:image\/(?:jpeg|png|webp);base64,[A-Za-z0-9+/=]+$/.test(s) ? s : '';
}

/** A colour for behind the words, which are white: one too light to read them on is darkened, its hue kept. */
export function wordsBackdrop(hex) {
  const m = /^#([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i.exec(String(hex || ''));
  if (!m) return '#1e293b';
  const lin = m.slice(1).map((x) => { const v = parseInt(x, 16) / 255; return v <= 0.04045 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; });
  const lum = 0.2126 * lin[0] + 0.7152 * lin[1] + 0.0722 * lin[2];
  const k = lum > 0.15 ? 0.15 / lum : 1;
  return '#' + lin.map((v) => { const l = v * k; return Math.round(255 * (l <= 0.0031308 ? l * 12.92 : 1.055 * l ** (1 / 2.4) - 0.055)).toString(16).padStart(2, '0'); }).join('');
}

/** A small, blurred copy of a cover: blurred once here, so the phone does not run a blur filter on every frame. '' when it can't be made. */
function blurredCopy(img) {
  try {
    const canvas = document.createElement('canvas'), n = 128, edge = 16;
    canvas.width = canvas.height = n;
    const c = canvas.getContext('2d');
    let from = img;
    if ('filter' in c) c.filter = 'blur(6px)';
    else { // an old web view: made tiny and enlarged again
      from = document.createElement('canvas');
      from.width = from.height = 10;
      from.getContext('2d').drawImage(img, 0, 0, 10, 10);
    }
    c.drawImage(from, -edge, -edge, n + 2 * edge, n + 2 * edge); // past the edges, where a blur fades out
    return canvas.toDataURL('image/jpeg', 0.92);
  } catch (_) { return ''; }
}

/** Timed lyrics in LRC form ("[01:02.50] words") as [{ ms, text }] in time order; lines without a time are left out. */
export function parseLrc(text) {
  const lines = [];
  for (const raw of String(text || '').split(/\r?\n/)) {
    const lead = raw.match(/^\s*(?:\[\d{1,3}:\d{1,2}(?:[.:]\d{1,3})?\]\s*)+/);
    if (!lead) continue;
    const stamps = [...lead[0].matchAll(/\[(\d{1,3}):(\d{1,2}(?:[.:]\d{1,3})?)\]/g)];
    const words = raw.slice(lead[0].length).trim();
    // a line sung twice carries two times: "[00:10.00][01:20.00] chorus"
    for (const m of stamps) lines.push({ ms: Math.round((+m[1] * 60 + parseFloat(m[2].replace(':', '.'))) * 1000), text: words });
  }
  return lines.sort((a, b) => a.ms - b.ms);
}

/** The index of the line being sung at `ms` (the last one that has started), or -1 before the first. */
export function lyricAt(lines, ms) {
  let lo = 0, hi = lines.length - 1, at = -1;
  while (lo <= hi) {
    const mid = (lo + hi) >> 1;
    if (lines[mid].ms <= ms) { at = mid; lo = mid + 1; } else hi = mid - 1;
  }
  return at;
}

// Scripts that join, stack or carry marks above and below their letters (Arabic, Hebrew, the Indic scripts, Thai, Lao, Khmer,
// Myanmar, Tibetan): tight spacing and line height, capitals and outlines spoil them, so the styles ease off for a line in one
const COMPLEX = /[\u0590-\u109f\u1700-\u17ff\u1b00-\u1bff\ua800-\ua8ff\ua900-\ua97f\uaa00-\uaadf\ufb1d-\ufdff\ufe70-\ufeff]/;
const RTL = /[\u0590-\u08ff\ufb1d-\ufdff\ufe70-\ufeff]/;
const LETTER = /[A-Za-z\u00c0-\u024f\u0370-\u058f\u0590-\u08ff\u0900-\u1fff\u3040-\u9fff\uac00-\ud7af\ufb1d-\ufdff\ufe70-\ufeff]/;
// no spaces between words: each letter (Chinese, Japanese) or a few syllables (Thai, Lao, Myanmar, Khmer) are the "words"
const KANJI = /[\u3040-\u30ff\u3400-\u9fff\uf900-\ufaff]/;
const SPACELESS = /[\u3040-\u30ff\u3400-\u9fff\uf900-\ufaff\u0e00-\u0eff\u1000-\u109f\u1780-\u17ff]/;
const MARK = /^[\p{M}\u200c\ufe0f\u{1f3fb}-\u{1f3ff}]$/u;
const VIRAMA = /^[\u094d\u09cd\u0a4d\u0acd\u0b4d\u0bcd\u0c4d\u0ccd\u0d4d\u0dca\u1039\u17d2\u0e3a]$/;
const LEADING = /^[\u0e40-\u0e44\u0ec0-\u0ec4]$/;

/** { rtl, complex } for a line: whether it reads from the right (by its first letter) and whether it needs the gentler type. */
export function scriptOf(text) {
  const s = String(text || '');
  const first = s.match(LETTER);
  return { rtl: !!first && RTL.test(first[0]), complex: COMPLEX.test(s) };
}

/** What a reader sees as one letter: a base with its marks, a conjunct joined by a virama, an emoji with its modifiers. Never cut apart. */
export function clusters(text) {
  const chars = Array.from(String(text || '')), out = [];
  for (let i = 0; i < chars.length; i++) {
    let c = chars[i];
    if (LEADING.test(c) && chars[i + 1]) c += chars[++i];
    for (;;) {
      const next = chars[i + 1];
      if (next === undefined) break;
      if (MARK.test(next)) {
        c += next; i++;
        if (VIRAMA.test(next) && chars[i + 1] && !/\s/.test(chars[i + 1])) c += chars[++i];
        continue;
      }
      if (next === '\u200d' && chars[i + 2]) { c += next + chars[i + 2]; i += 2; continue; }
      break;
    }
    out.push(c);
  }
  return out;
}

// the words of a run with no spaces, by the browser's own dictionary (or null where it has none)
function wordsOf(run) {
  try {
    if (typeof Intl === 'undefined' || typeof Intl.Segmenter !== 'function') return null;
    const parts = Array.from(new Intl.Segmenter(undefined, { granularity: 'word' }).segment(run), (x) => x.segment);
    return parts.length > 1 ? parts : null;
  } catch (_) { return null; }
}

/**
 * The words of a line as [{ text, glue }]: split at spaces, and a run with none (Chinese, Japanese, Thai, Lao, Myanmar, Khmer)
 * into letters or syllables. `glue` is true where no space belongs between a word and the next (inside such a run).
 */
export function splitWords(text) {
  const out = [];
  const flush = (parts) => parts.forEach((p, i) => out.push({ text: p, glue: i < parts.length - 1 }));
  for (const part of String(text || '').trim().split(/\s+/)) {
    if (!part) continue;
    const mine = [];
    const add = (w) => mine.push(w);
    if (!SPACELESS.test(part)) { out.push({ text: part, glue: false }); continue; }
    for (const run of part.match(new RegExp(`(?:${SPACELESS.source})+|(?:(?!${SPACELESS.source})[\\s\\S])+`, 'gu')) || [part]) {
      if (!SPACELESS.test(run)) {
        // marks and stops (、。 ! ?) belong to the word before them
        if (mine.length && /^[\p{P}\p{S}]+$/u.test(run)) mine[mine.length - 1] += run; else add(run);
        continue;
      }
      const size = KANJI.test(run) ? 1 : 3, cs = clusters(run);
      // Thai, Lao, Khmer, Myanmar: where the browser knows the words (Intl.Segmenter has a dictionary for them), cut at word
      // ends, joining the short ones to three syllables or more; elsewhere every three syllables
      const known = size > 1 && wordsOf(run);
      if (known) {
        let buf = '';
        for (const w of known) { buf += w; if (clusters(buf).length >= 3) { add(buf); buf = ''; } }
        if (buf) { if (mine.length) mine[mine.length - 1] += buf; else add(buf); }
        continue;
      }
      for (let i = 0; i < cs.length; i += size) {
        const chunk = cs.slice(i, i + size).join('');
        // a lone last syllable goes with the one before it
        if (size > 1 && i > 0 && cs.length - i === 1 && mine.length) mine[mine.length - 1] += chunk; else add(chunk);
      }
    }
    flush(mine);
  }
  return out;
}

/**
 * The words of a timed line, each with when it lights as a share (0 up to, not including, 1) of the time the line is
 * sung: a longer word takes longer. LRCLIB times lines, not words, so this is an even-handed estimate.
 */
export function lineWords(text) {
  const parts = splitWords(text);
  if (!parts.length) return [];
  const weights = parts.map((w) => clusters(w.text).length + 1);
  const total = weights.reduce((a, b) => a + b, 0);
  let before = 0;
  return parts.map((w, i) => { const at = before / total; before += weights[i]; return { text: w.text, glue: w.glue, at }; });
}

/**
 * How long line `i` is sung, in ms. LRCLIB gives when a line starts, not when it ends, so the length is guessed from the words
 * (about a tenth of a second a letter, a quarter for a Chinese or Japanese one) and kept inside the gap to the next line: a line
 * before an instrumental break is finished in its own time instead of being stretched over the whole break.
 */
export function lineSpanMs(lines, i) {
  const line = lines[i], next = lines[i + 1];
  const gap = next ? next.ms - line.ms : 4000;
  let est = 400;
  for (const c of clusters(line.text)) if (!/\s/.test(c)) est += KANJI.test(c) ? 240 : 95;
  return Math.min(Math.max(500, Math.min(est, 7000)), gap * 0.9);
}

/**
 * The words of line `i` with their own times, from the word times of the user's .lrc file: { ws, span } as the estimate gives them
 * (lineWords and lineSpanMs), or null when the line has none that fit it. The line is cut into words as always, and a word starts where
 * its first letter stands in the file's pieces, so a file may time syllables, words or several words at once.
 */
export function timedWords(lines, i) {
  const line = lines[i], next = lines[i + 1], pieces = line.pieces;
  if (!Array.isArray(pieces) || pieces.map((p) => p.text).join('').trim() !== line.text) return null;
  const ws = splitWords(line.text), sung = pieces.filter((p) => p.text), closing = pieces[pieces.length - 1];
  if (!ws.length || !sung.length) return null;
  const last = sung[sung.length - 1];
  // the file's own end, or a guess for the last piece alone, inside the gap to the next line
  const end = closing.text ? Math.min(last.at + lineSpanMs([{ ms: 0, text: last.text }], 0), next ? next.ms : Infinity) : closing.at;
  const span = Math.max(1, end - line.ms);
  let from = 0, p = 0, before = 0; // the place in the text; the piece there and the letters before it
  return { span, ws: ws.map((w) => {
    const at = Math.max(from, line.text.indexOf(w.text, from));
    from = at + w.text.length;
    while (p < sung.length - 1 && at >= before + sung[p].text.length) before += sung[p++].text.length;
    const till = p < sung.length - 1 ? sung[p + 1].at : end;
    const ms = sung[p].at + Math.max(0, till - sung[p].at) * (at - before) / sung[p].text.length;
    return { text: w.text, glue: w.glue, at: Math.max(0, ms - line.ms) / span };
  }) };
}

/**
 * Gives the timed lines the word times that came with them (the agent's `words`), each by its start and text. Lines alike in
 * both can't be told apart, and the agent may have left one of them out, so they are estimated.
 */
export function addWordTimes(lines, words) {
  if (!Array.isArray(words)) return lines;
  // by start, then by text: a long text that many lines share is not copied for each
  const rows = new Map();
  const row = (ms, text) => {
    let texts = rows.get(ms);
    if (!texts) rows.set(ms, texts = new Map());
    let r = texts.get(text);
    if (!r) texts.set(text, r = { count: 0, pieces: undefined });
    return r;
  };
  for (const l of lines) row(l.ms, l.text).count++;
  for (const w of words) if (w && Array.isArray(w.pieces)) {
    const r = row(w.at, w.pieces.map((p) => p.text).join('').trim());
    if (!r.pieces) r.pieces = w.pieces;
  }
  for (const l of lines) { const r = row(l.ms, l.text); l.pieces = r.count === 1 ? r.pieces : undefined; }
  return lines;
}

/** Per-player timing offsets from lines like "Apple Music=1000" (ms) as a Map of lower-case player name → clamped ms. */
export function parsePlayerOffsets(list) {
  const map = new Map();
  for (const raw of Array.isArray(list) ? list : []) {
    const at = String(raw).lastIndexOf('=');
    const value = String(raw).slice(at + 1).trim();
    const ms = Number(value);
    // "Spotify=" (no value) is skipped, not read as 0: Number('') is 0 and would replace the general offset
    if (at < 1 || value === '' || !Number.isFinite(ms)) continue;
    map.set(String(raw).slice(0, at).trim().toLowerCase(), Math.max(-5000, Math.min(5000, Math.round(ms))));
  }
  return map;
}

/** A song's identity for lyric purposes (the agent only knows the computer's songs): app, title, artist, album, length. */
export function lyricKeyOf(m) {
  return (m?.title && !m.phone ? [m.app, m.title, m.artist, m.album, m.durMs, !!m.service].join('\n') : '');
}

/**
 * One widget's LRCLIB asking, shared by the Synced lyrics widget and the media widget's lyric line: the
 * track-key dedupe, the newest-request guard and the retry pause after a failure live here, once. `load(m)`
 * resolves to a snapshot { status, lines (timed), plain, instrumental, attempted }; when a newer load (or
 * invalidate()) supersedes it, the snapshot is whatever the fetcher holds then and `attempted` is false.
 */
export function createLyricFetcher(wq, lookupOn) {
  let track = '', gen = 0, loading = false, done = false, retryAt = 0, inflight = null;
  let status = 'idle', lines = [], words = null, plain = '', instrumental = false, source = null;
  const snapshot = (attempted) => ({ status, lines, words, plain, instrumental, source, attempted });
  const load = async (m) => {
    const key = lyricKeyOf(m);
    // the same song already being asked: await that one answer instead of returning the loading snapshot
    if (key && key === track && loading && inflight) return inflight;
    if (key === track && (done || Date.now() < retryAt)) return snapshot(false);
    track = key; lines = []; words = null; plain = ''; instrumental = false; done = false;
    if (!key) {   // no (computer) track any more: supersede a pending answer, it must not paint on the next track
      gen++; loading = false; retryAt = 0; inflight = null; status = 'idle';
      return snapshot(false);
    }
    if (!(typeof lookupOn === 'function' ? lookupOn() : lookupOn)) { status = 'off'; done = true; return snapshot(false); }
    const g = ++gen;
    loading = true; status = 'loading';
    inflight = (async () => {
      let res = null;
      try { res = await api(`/lyrics?${wq}`, 'GET', 20_000); } catch (_) { res = null; }
      if (g !== gen) return snapshot(false);   // a newer load (or invalidate) superseded this one
      loading = false; inflight = null;
      if (!res || typeof res !== 'object' || res.status === 'error') {
        status = 'error'; retryAt = Date.now() + 30_000;
        return snapshot(true);
      }
      status = res.status;
      instrumental = !!res.instrumental;
      plain = res.plain || '';
      source = res.source || null; // 'file': the user's own .lrc file (#669)
      lines = res.synced ? parseLrc(res.synced) : [];
      words = res.words; // placed only by a style that lights the words (addWordTimes)
      done = true;
      return snapshot(true);
    })();
    return inflight;
  };
  return {
    load,
    invalidate: () => { gen++; loading = false; inflight = null; },
    reset: () => {
      gen++; track = ''; loading = false; done = false; retryAt = 0; inflight = null;
      status = 'idle'; lines = []; words = null; plain = ''; instrumental = false;
    },
  };
}

/** The offset for the player named `app`: its own line when it has one, else the widget's general offset. */
export function offsetFor(perPlayer, app, general) {
  const own = perPlayer.get(String(app || '').trim().toLowerCase());
  return own === undefined ? general : own;
}

// Synced lyrics: the words of the song playing on the computer, the line being sung lit and kept in the middle. Timed
// lyrics follow the position; plain ones are shown as a page, and so are timed ones when the player reports no position
// (a note says why). The agent asks LRCLIB (free, no account) once per song, and only for a widget whose own "Look up
// lyrics on LRCLIB" is turned on (off by default): the phone names the widget, and the agent checks that widget's option.
W.lyrics = {
  needs: ['state', 'fast', 'media'],
  create(box, ctx) {
    const { o, page, w } = ctx;
    const hideWhenEmpty = emptyHider(ctx);
    const wq = 'widget=' + encodeURIComponent(`${page.id}/${w.id}`);
    const list = h('div', 'ly-list');
    const note = h('div', 'ly-note');
    // fork: "Translate the lyrics" (off by default): only the translation, or the original with the translation below it
    const trMode = o.translate === 'only' || o.translate === 'both' ? o.translate : null;
    // fork: the credit names who translated the song (Gemini, Google or MyMemory) once the agent says so
    const credit = h('div', 'ly-credit', 'LRCLIB');
    const TR_SOURCES = { gemini: 'Gemini', google: 'Google', mymemory: 'MyMemory' };
    const showCredit = (source) => { credit.textContent = [result?.source === 'lyricsplus' ? 'LyricsPlus' : 'LRCLIB', trMode && TR_SOURCES[source]].filter(Boolean).join(' · '); };
    // fork: with a Lyric style the translation of the sung line stands below the stage
    const under = h('div', 'ly-under');
    under.hidden = true;
    box.append(h('div', 'w-title', o.title || t('w.lyrics.title')), list, under, note, credit);
    const offset = Math.max(-5000, Math.min(5000, Number(o.offset) || 0)); // ms: a positive value shows the lines earlier
    const perPlayer = parsePlayerOffsets(o.playerOffsets); // a lead that depends on the player (Apple Music needs one, others don't)
    const plainToo = o.plain !== false;
    // Lyric style: the whole song as a list (as it always was), or one line at a time, or a stack of bubbles, with the sung
    // line's words landing one by one. Only timed lyrics with a position take a style; others stay a list or a page.
    // fork: where the original's translation is shown under a style: at the bottom ('soft', the default), or under the sung line
    // itself ('line', which only Scroll has a place for: 'soft' in the others)
    const trLook = trMode !== 'both' ? '' : o.translateLook === 'line' && o.style === 'scroll' ? 'line' : 'soft';
    const trTimed = o.translateTimed !== false; // fork: whether the translation's words light with the song, or its line is lit whole
    // fork: the style draws `view`: the song's lines, or with "Only the translation" the translated ones at the same times
    let view = [];
    let trCur = null; // fork: the sung line's translation: { i, text, el, set() } (translatedLine)
    let look = LOOKS.includes(o.style) && stylesAllowed() ? o.style : 'list';
    const noCover = () => ({ id: '', url: '', colours: null, state: 'none' }); // state: wait (looking for it), ok, none
    let cover = noCover();
    let stage = null, stageAt = -2, stageN = 0, stageFill = null, sizeW = 0, sizeH = 0, tickTimer = 0, haze = null, hazeKey = '';
    let destroyed = false, lastPos = -1, seekSeenAt = null, jumped = false, frozenFill = false, unseen = false, posLostAt = 0, coverTimer = 0, songNow = '', songAlbum = '', songDur = 0;
    let track = '', result = null, lines = [], words = null, rows = [], shown = -2, loading = false, retryAt = 0, timedShown = null, requestGen = 0;
    // fork: the translations by original line (only lines whose translation says something new), and the answer's status
    let tr = null, trStatus = '', trRetryAt = 0, trGen = 0, trFails = 0, trSlow = false;
    const trOf = (text) => (trMode && tr && text ? tr[text.trim()] || null : null);
    // one lyric line: as it is, its translation in its place, or the original with the translation below
    const lineEl = (cls, text, empty) => {
      if (!text) return h('div', cls, empty);
      const other = trOf(text);
      if (!other) return h('div', cls, text);
      if (trMode === 'only') return h('div', cls + ' translated', other);
      const el = h('div', cls + ' dual', h('span', 'ly-orig', text));
      el.append(h('div', 'ly-tr', other));
      return el;
    };
    const trackKey = (m) => (m?.title && !m.phone ? [m.app, m.title, m.artist, m.album, m.durMs, !!m.service].join('\n') : ''); // the agent only knows the computer's songs
    // the same recording: an album or length that was not known yet is filled in later, one that is known and differs is another recording (live, studio)
    const sameRecording = (m) => {
      const album = m.album || '', dur = Number(m.durMs) || 0;
      return (!songAlbum || !album || songAlbum === album) && (!songDur || !dur || Math.abs(songDur - dur) < 3000);
    };
    const songKey = (m) => (m?.title && !m.phone ? [m.app, m.title, m.artist].join('\n') : ''); // the song itself: a length or album that arrives late is not a new song
    // a player that reports no timeline (no length) gives no position to follow, unless the agent says that it is right all the same
    const hasPosition = () => Number(media?.durMs) > 0 || media?.posKnown === true;
    const say = (text) => { note.textContent = text; note.hidden = !text; };
    const asPage = (texts) => texts.map((l) => lineEl('ly-line' + (l.trim() ? '' : ' gap'), l.trim(), ' '));
    // no words to show (nothing playing, no lyrics found, instrumental, lookup off): settled answers only, so a song that is
    // still being looked up keeps the card as it was
    const settle = () => {
      if (track && (loading || !result)) return;
      const words = !!track && result?.status === 'ok' && (lines.length > 0 || (plainToo && !!result.plain));
      hideWhenEmpty(!words);
    };
    const trNote = () => (trMode && trStatus === 'loading' && trSlow && !tr ? t('w.lyrics.translating') : trMode && trStatus === 'error' && trFails > 1 ? t('w.lyrics.trError') : '');
    // fork: the sung line's translation under a style's stage. Its place is kept through the whole song (a line without one is
    // empty), so the big line does not jump; a song that needs no translation gives it none
    const paintUnder = () => {
      const on = !!(stage && trMode === 'both' && trLook !== 'line' && tr && Object.keys(tr).length);
      if (under.hidden === on) { under.hidden = !on; box.classList.toggle('with-tr', on); sizeW = 0; } // the stage has another height now: it is measured again
      if (trLook === 'soft') softUnder(on ? stageAt : -1);
      say(trNote());
    };
    // fork: the sung line's translation as an element whose words light with the song (null: it has none)
    const trLine = (i) => {
      const l = i >= 0 ? lines[i] : null, text = l && trLook ? trOf(l.text) : null;
      if (!text) { trCur = null; return null; }
      if (trCur && trCur.i === i && trCur.text === text) return trCur.el;
      const { ws, span } = timingOf(i);
      trCur = { i, text, ...translatedLine(h, text, trTimed ? translatedWords(ws, lineWords(l.text), lineWords(text)) : null, span, { rtl: scriptOf(text).rtl, drift: FILL_DRIFT_MS }) };
      return trCur.el;
    };
    // fork: the old translation fades out while the new one comes in
    const softUnder = (i) => {
      const el = trLine(i);
      if (el && el.parentNode === under) return;
      for (const old of Array.from(under.children)) if (!old.classList.contains('out')) { old.classList.add('out'); setTimeout(() => old.remove(), 300); }
      if (el) under.append(el);
    };
    // fork: a swipe (or the wheel) through timed lyrics holds them still, so a line can be found and tapped; left alone for a
    // while they go back to the line being sung. The list and Scroll have the whole song to move through, the other styles do not.
    let browsing = false, browseTimer = 0, touching = false;
    const scroller = () => (stage ? stage.scroller() : rows.length ? list : null);
    const endBrowse = (back) => {
      clearTimeout(browseTimer);
      if (!browsing) return;
      browsing = false;
      if (stage) stage.setBrowsing(false); else if (back) follow(true);
    };
    const browse = () => {
      const el = scroller();
      if (!el || el.scrollHeight <= el.clientHeight + 1) return;
      if (!browsing) { browsing = true; if (stage) stage.setBrowsing(true); }
      clearTimeout(browseTimer);
      browseTimer = setTimeout(() => { if (touching) browse(); else endBrowse(true); }, BROWSE_MS);
    };
    list.addEventListener('touchstart', (e) => {
      const at = e.touches[0], x = at.clientX, y = at.clientY, on = e.target;
      touching = true;
      if (browsing) browse();
      const move = (ev) => {
        const dx = Math.abs(ev.touches[0].clientX - x), dy = Math.abs(ev.touches[0].clientY - y);
        if (browsing || (dy > 8 && dy > dx)) browse(); // a sideways swipe turns the page
      };
      const end = () => {
        touching = false;
        if (browsing) browse(); // the wait counts from here
        on.removeEventListener('touchmove', move); on.removeEventListener('touchend', end); on.removeEventListener('touchcancel', end);
      };
      // on the touched element itself: its line may be drawn again under the finger, and its events would not reach the list then
      on.addEventListener('touchmove', move, { passive: true }); on.addEventListener('touchend', end); on.addEventListener('touchcancel', end);
    }, { passive: true });
    list.addEventListener('wheel', (e) => { if (Math.abs(e.deltaY) > Math.abs(e.deltaX)) browse(); }, { passive: true });
    list.addEventListener('scroll', () => { if (browsing) browse(); }, { capture: true, passive: true }); // still rolling after the finger left
    const paintWords = () => {
      endBrowse(false);
      rows = []; shown = -2; timedShown = null; seekable = null;
      stage = null; stageAt = -2; stageN = 0; stageFill = null; sizeW = 0; sizeH = 0; lastPos = -1;
      trCur = null; if (trLook === 'soft') under.replaceChildren();
      if (tickTimer) { clearTimeout(tickTimer); tickTimer = 0; }
      credit.hidden = o.lookup !== true || (!!result?.source && result.source !== 'lyricsplus'); // the user's own files or their own server
      under.hidden = true;
      box.classList.remove('with-tr', 'timed', 'plain', 'staged', ...LOOKS.map((l) => 'lk-' + l));
      if (!track) { list.replaceChildren(); say(t('w.lyrics.idle')); return; }
      if (loading || !result) { list.replaceChildren(); say(t('w.lyrics.loading')); return; }
      const s = result.status;
      if (s === 'off') { list.replaceChildren(); say(t('w.lyrics.off')); return; }
      // the agent found nothing to look up (a title that is all "(Official Video)", say): as with nothing playing
      if (s === 'idle') { list.replaceChildren(); say(t('w.lyrics.idle')); return; }
      // fork: not from a streaming service (plain YouTube, a local player): nothing was looked up
      if (s === 'notstreaming') { list.replaceChildren(); say(t('w.streamingOnly')); return; }
      // an error, or a status this version of the panel does not know
      if (s !== 'ok' && s !== 'notfound') { list.replaceChildren(); say(t('w.lyrics.error')); return; }
      if (s === 'notfound' || (s === 'ok' && !result.instrumental && !lines.length && !(plainToo && result.plain))) {
        list.replaceChildren(); say(t('w.lyrics.notFound')); return;
      }
      if (result.instrumental && !lines.length) { list.replaceChildren(); say(t('w.lyrics.instrumental')); return; }
      if (lines.length && hasPosition() && look !== 'list') {
        box.classList.add('timed', 'staged', 'lk-' + look);
        timedShown = true;
        // the cover's picture and colours are part of the first drawing: waiting a moment for them is better than drawing twice
        if (cover.state === 'wait') { list.replaceChildren(); say(t('w.lyrics.loading')); return; }
        paintColours(box, cover.colours);
        view = trMode === 'only' && tr ? lines.map((l) => { const text = trOf(l.text); return text ? { ...l, text } : l; }) : lines;
        box.classList.toggle('tr-soft', trLook === 'soft'); box.classList.toggle('tr-line', trLook === 'line');
        stage = createStage(look, {
          h, lines: view, translation: trLook === 'line' ? trLine : null, center: look !== 'thread' && look !== 'scroll',
          scriptOf: (i) => scriptOf(view[i]?.text),
          wordsOf: (i) => { const l = lines[i], { ws, span } = viewTiming(i); return ws.map((w) => ({ t: l.ms + w.at * span, text: w.text, glue: w.glue })); },
          colours: () => cover.colours || FALLBACK_COLOURS,
          art: () => cover.url, title: () => media?.title || '', artist: () => media?.artist || '',
          seek: (i) => seekLine(i), // does nothing while the player cannot be moved
        });
        stage.setSeekable(canSeek());
        list.replaceChildren(stage.el);
        paintUnder();
        follow(true);
        return;
      }
      if (lines.length && hasPosition()) {
        box.classList.add('timed');
        timedShown = true;
        rows = lines.map((l) => lineEl('ly-line' + (l.text ? '' : ' gap'), l.text, icon('music')));
        list.replaceChildren(...rows);
        // a first failure is retried in a few seconds without a word (the backup translator can take a moment the first time)
        say(trNote());
        follow(true);
        return;
      }
      box.classList.add('plain');
      if (lines.length) {
        // timed lyrics, but nothing to time them with: the words as a page, and why they don't move
        timedShown = false;
        list.replaceChildren(...asPage(lines.map((l) => l.text)));
        say(t('w.lyrics.noPosition'));
      } else {
        list.replaceChildren(...asPage(String(result.plain).split(/\r?\n/)));
        say(t('w.lyrics.plain'));
      }
      list.scrollTop = 0;
    };
    // settle() first: a hidden widget has no layout, so the lines would be scrolled to the current one before it is on screen
    // and follow() would then remember that line as already shown
    const paint = () => { settle(); paintWords(); paintBackdrop(); };
    // Behind the words: the cover (dimmed and drifting slowly), the cover blurred, black, a colour or a picture of the user's own; 'panel'
    // is the card as it is. The cover stands behind words only, the others also behind a note ("Nothing playing").
    const paintBackdrop = () => {
      let kind = backgroundOf(o, look);
      const ofCover = kind === 'cover' || kind === 'blur';
      if (ofCover && (cover.state === 'wait' || !(box.classList.contains('timed') || box.classList.contains('plain')))) kind = 'panel';
      const key = kind === 'panel' ? '' : [kind, ofCover ? cover.url || track : ''].join('\n');
      if (key === hazeKey) return; // the same one stays: drawn again it would fade in again
      hazeKey = key;
      if (haze) { haze.remove(); haze = null; }
      box.classList.toggle('on-bg', !!key);
      if (!key) return;
      const solid = kind === 'black' || kind === 'color';
      if (kind === 'blur' && cover.img && cover.soft === undefined) cover.soft = blurredCopy(cover.img); // once a cover
      const el = haze = h('div', 'haze' + (solid ? ' solid' : ''), h('i')), st = el.firstChild.style;
      if (kind === 'black') st.background = '#000';
      else if (kind === 'color') st.background = wordsBackdrop(o.backgroundColor);
      else if (kind === 'picture') st.backgroundImage = `url("${ownPicture(o)}")`;
      else if (cover.url) st.backgroundImage = `url("${(kind === 'blur' && cover.soft) || cover.url}")`;
      else st.background = `linear-gradient(120deg, ${(cover.colours || FALLBACK_COLOURS).join(', ')})`;
      box.insertBefore(el, list);
      requestAnimationFrame(() => el.classList.add('on'));
    };
    const needsCover = () => look !== 'list' || ['cover', 'blur'].includes(backgroundOf(o, look));
    // the list has only its background to draw again when the cover is there; a style is drawn with the cover's colours
    const coverSettled = () => { if (look === 'list') paintBackdrop(); else paint(); };
    // a tap on a line plays the song from that line (#744), when the computer's player lets the agent move its position
    const canSeek = () => !!(media && !media.phone && media.canSeek && Number(media.durMs) > 0 && trackKey(media) === track);
    const seekTo = (row) => seekLine(rows.indexOf(row));
    const seekLine = (i) => {
      if (i < 0 || !canSeek()) return;
      // the line is lit when the position plus the offset reaches it, so the song goes to its time minus the offset
      const ms = Math.round(Math.max(0, Math.min(Number(media.durMs), lines[i].ms - offsetFor(perPlayer, media.app, offset))));
      haptic();
      // like the media bar: the new position stays until the agent's next samples have caught up with it
      endBrowse(false);
      seekMedia(ms);
      api('/media/seek?ms=' + ms, 'POST').catch(() => {});
      follow(true);
    };
    list.addEventListener('click', (e) => seekTo(e.target.closest('.ly-line')));
    // a keyboard reaches the lines too: each is a button while the player can be moved
    list.addEventListener('keydown', (e) => {
      if ((e.key === 'Enter' || e.key === ' ') && e.target.classList?.contains('ly-line')) { e.preventDefault(); seekTo(e.target); }
    });
    let seekable = null;
    const markSeekable = () => {
      const on = canSeek();
      if (on === seekable) return;
      seekable = on;
      box.classList.toggle('seekable', on);
      if (stage) stage.setSeekable(on);
      // a line without words (a music gap) stays a tap target only: as a button it would have nothing to say
      for (const r of rows) {
        if (on && !r.classList.contains('gap')) { r.tabIndex = 0; r.setAttribute('role', 'button'); } else { r.removeAttribute('tabindex'); r.removeAttribute('role'); }
      }
    };
    // The cover of the computer's song, loaded here (a lyrics widget with no Now playing beside it has none on the page): read as a blob,
    // which the page may read for its colours wherever the agent is. The styles take its picture and colours.
    const settleCover = (mine) => { if (mine !== cover || mine.state !== 'wait') return; mine.state = 'none'; clearTimeout(coverTimer); coverSettled(); };
    const resetCover = () => {
      if (cover.url) URL.revokeObjectURL(cover.url);
      clearTimeout(coverTimer);
      cover = noCover();
    };
    const loadCover = () => {
      if (!needsCover() || !media || media.phone || !trackKey(media)) return;
      const id = media.artId ? String(media.artId) : '';
      // a player that drops its picture for a moment keeps the one on screen; a new song starts over (resetCover)
      if (!id) {
        // the picture can arrive a moment after the title: wait for it, but not for long
        if (!cover.id && cover.state === 'none' && !cover.asked) { cover.asked = true; cover.state = 'wait'; const mine = cover; coverTimer = setTimeout(() => settleCover(mine), 1200); }
        return;
      }
      if (id === cover.id) return;
      if (cover.url) URL.revokeObjectURL(cover.url);
      clearTimeout(coverTimer);
      const mine = cover = { id, url: '', colours: null, state: 'wait', asked: true };
      coverTimer = setTimeout(() => settleCover(mine), 3500);
      fetch(`${API}/art?id=${encodeURIComponent(id)}`).then((r) => (r.ok ? r.blob() : null)).then((blob) => {
        if (destroyed || mine !== cover) return;
        if (!blob) { settleCover(mine); return; }
        mine.url = URL.createObjectURL(blob);
        const img = new Image();
        img.onload = () => {
          if (destroyed || mine !== cover) return;
          mine.colours = coverGlowColours(img); mine.img = img; mine.state = 'ok';
          clearTimeout(coverTimer);
          coverSettled();
        };
        img.onerror = () => settleCover(mine);
        img.src = mine.url;
      }).catch(() => settleCover(mine));
    };
    // ---- Lyric style: the stage draws the sung line, this timer tells it which line and which word. It wakes only when something
    // changes (the next word or line, or about eight times a second to breathe), never once a frame: the word's fill is a CSS animation.
    const timing = new WeakMap(); // per line: its words and how long it is sung, worked out once
    const timingOf = (i) => {
      if (words) { addWordTimes(lines, words); words = null; } // once a song
      const l = lines[i];
      let t = timing.get(l);
      if (!t) timing.set(l, t = timedWords(lines, i) || { ws: lineWords(l.text), span: lineSpanMs(lines, i) });
      return t;
    };
    // fork: with "Only the translation" the translated line's words, by the original's times
    const viewTiming = (i) => {
      const l = lines[i], v = view[i], t = timingOf(i);
      if (!v || v === l) return t;
      let own = timing.get(v);
      if (!own) timing.set(v, own = { ws: translatedWords(t.ws, lineWords(l.text), lineWords(v.text)), span: t.span });
      return own;
    };
    const wordsAtLine = (i, pos) => {
      const l = lines[i], { ws, span } = viewTiming(i);
      // fork: "Only the translation" without the song's timing: the whole line is sung from its start (Flash is one word at a time: it needs it)
      if (!trTimed && trMode === 'only' && tr && look !== 'flash') return { n: ws.length + 1, ws, span };
      let n = 0;
      ws.forEach((w) => { if (pos >= l.ms + w.at * span) n++; });
      return { n, ws, span };
    };
    // the player's position is an estimate that can wobble back a little: a line, once reached, is not given up for that
    const position = () => {
      let pos = mediaPosMs(media) + offsetFor(perPlayer, media.app, offset) + STAGE_LEAD_MS;
      // a seek, from here or from another widget, is a jump: the hold on the position (below) must not keep the old line
      if (media.seek && media.seek.at !== seekSeenAt) { seekSeenAt = media.seek.at; lastPos = -1; jumped = true; }
      if (media.playing && pos < lastPos && lastPos - pos < 1500) pos = lastPos;
      lastPos = pos;
      return pos;
    };
    const schedule = (ms) => { if (tickTimer) clearTimeout(tickTimer); tickTimer = setTimeout(tick, ms); };
    const tick = () => {
      tickTimer = 0;
      if (!stage || !media || !box.isConnected) return;
      // Nothing is drawn while nothing can be seen, the way the panel's other pulses rest: the screen is off or the app is behind
      // another (idle), the night screen is up, the widget is on another page (the pages sit side by side) or in a Smart Stack card that
      // is not the one on top. Its endless animations stop too (the rest class), as does the word that is filling while the song is paused.
      const seen = !idle() && !nightOn && pulseShown(box);
      box.classList.toggle('rest', !seen || !media.playing);
      if (!seen) unseen = true; else if (unseen) { unseen = false; stage.resize(); } // fork: a scroller that was not laid out lost its place
      if (!seen) { if (stageFill && stageFill.playing) frozenFill = true; if (media.playing && !idle() && !nightOn) schedule(1000); return; } // looked at again in a second, or at the next update
      const pos = position();
      const at = lyricAt(lines, pos);
      let n = 0, fill = null, nextAt = lines[at + 1] ? lines[at + 1].ms : Infinity;
      if (at >= 0 && lines[at].text) {
        const w = wordsAtLine(at, pos), l = lines[at];
        n = w.n;
        if (n > 0 && n <= w.ws.length) {
          const start = l.ms + w.ws[n - 1].at * w.span;
          const end = n < w.ws.length ? l.ms + w.ws[n].at * w.span : l.ms + w.span;
          const dur = Math.max(150, Math.min(end, start + 1600) - start);
          // the fill runs on the wall clock, the lines on the song's: at twice the speed a word is sung in half the time
          const rate = mediaRate(media);
          fill = { dur: Math.round(dur / rate), el: Math.round(Math.max(0, Math.min(dur, pos - start)) / rate) };
        }
        if (n < w.ws.length) nextAt = l.ms + w.ws[n].at * w.span;
      }
      markSeekable();
      // the fill runs by itself once started: a seek or a change of speed inside the word that is filling has to start it again
      const now = performance.now();
      const moved = !!(fill && stageFill && (jumped || frozenFill || fill.dur !== stageFill.dur
        || Math.abs(fill.el - Math.min(stageFill.dur, stageFill.el + (stageFill.playing ? now - stageFill.t : 0))) > FILL_DRIFT_MS)); // a fill that is done stays done
      const again = jumped || frozenFill;
      jumped = frozenFill = false; // (a seek is a jump, however small: the fill starts again at its new place; so is the first look after the fill was frozen off screen)
      let started = true;
      if (at !== stageAt) { stageAt = at; stageN = n; stage.build(at, n, fill); if (trMode) paintUnder(); }
      else if (n !== stageN) { stageN = n; stage.setSung(n, fill); }
      else if (moved) stage.setSung(n, fill, true);
      else started = !stageFill;
      if (!fill) stageFill = null; else if (started) stageFill = { ...fill, t: now, playing: !!media.playing };
      // fork: the translation's words, which light at times of their own
      if (trCur && trCur.i === at) nextAt = Math.min(nextAt, lines[at].ms + trCur.set(pos - lines[at].ms, mediaRate(media), !!media.playing, again));
      if (media.playing && !document.hidden) schedule(Math.max(4, Math.min(120, (nextAt - pos) / mediaRate(media)))); // wakes at the word, not a tick after it
    };
    const onVisible = () => { if (!document.hidden && stage && !tickTimer) schedule(0); };
    document.addEventListener('visibilitychange', onVisible);
    const followStage = (jump) => {
      if (!media || !stage) return;
      if (jump) stageAt = -2;
      // the styles are drawn for a big screen: a smaller widget scales its type down
      const bw = box.clientWidth, bh = box.clientHeight;
      if (bw !== sizeW || bh !== sizeH) {
        sizeW = bw; sizeH = bh;
        const ls = Math.max(0.5, Math.min(1, bw / 480, bh / 260)).toFixed(2);
        box.style.setProperty('--ls', ls); box.style.setProperty('--lsb', ls);
        stage.el.classList.toggle('tall', bw < bh || bw < 520); // a box higher than it is wide: Vinyl puts the record above the words
        stage.resize();
      }
      schedule(0);
    };
    const follow = (jump = false) => {
      if (stage) { followStage(jump); return; }
      if (!rows.length || !media) return;
      markSeekable();
      const pos = mediaPosMs(media) + offsetFor(perPlayer, media.app, offset);
      const at = lyricAt(lines, pos);
      if (at === shown && !jump) return;
      shown = at;
      rows.forEach((r, i) => { r.classList.toggle('now', i === at); r.classList.toggle('past', i < at); });
      if (browsing) return; // fork: the line is lit, but the list stays where the user moved it
      const el = rows[Math.max(0, at)];
      const top = el.offsetTop - list.clientHeight / 2 + el.offsetHeight / 2;
      if (jump) list.scrollTop = top; else list.scrollTo?.({ top, behavior: scrollBehavior() });
    };
    // LRCLIB is asked only with this widget's own option; the computer's lyrics folder (#669) needs none
    const mayAsk = () => o.lookup === true || cfg.lyrics?.files === true;
    const fetcher = createLyricFetcher(wq, mayAsk);
    const fetchFor = async (key) => {
      // only the newest request counts: after A → B → A, the first request for A must not overwrite the second's answer
      const gen = ++requestGen;
      // each widget keeps to its own option, even when another one on the page has the lookup on
      if (!mayAsk()) { loading = false; result = { status: 'off' }; lines = []; words = null; paint(); return; }
      loading = true; result = null; lines = []; words = null; paint();
      const snap = await fetcher.load(media);
      if (gen !== requestGen || key !== track) return; // a newer request (or another song) is under way
      loading = false;
      result = { status: snap.status, plain: snap.plain, instrumental: snap.instrumental, source: snap.source };
      if (snap.status === 'error' && snap.attempted) retryAt = Date.now() + 30_000;
      lines = snap.lines;
      words = snap.words;
      tr = null; trStatus = ''; showCredit(null); trFails = 0;
      paint();
      if (trMode && result.status === 'ok' && (lines.length || result.plain)) fetchTranslation(key);
    };
    // fork: the agent translates the song it found (once per song and language) and answers with the changed lines
    const fetchTranslation = async (key) => {
      const gen = ++trGen;
      trStatus = 'loading';
      // fork: "Translating…" only when it takes a while (a song already in the language answers at once)
      trSlow = false;
      setTimeout(() => { if (gen === trGen && trStatus === 'loading') { trSlow = true; if (timedShown || stage) say(t('w.lyrics.translating')); } }, 1000);
      let answer;
      const ahead = typeof IntersectionObserver === 'function' && !onScreen(box);
      try { answer = await api(`/lyrics/translation?${wq}${ahead ? '&prefetch=1' : ''}`, 'GET', 30_000); }
      catch (_) { answer = { status: 'error' }; }
      if (gen !== trGen || key !== track) return;
      trStatus = answer && typeof answer === 'object' ? String(answer.status || 'error') : 'error';
      tr = trStatus === 'ok' && answer.lines && typeof answer.lines === 'object' ? answer.lines : null;
      // fork: a translator is credited only when it translated something (a song already in the language is not)
      showCredit(trStatus === 'ok' ? answer.source : null);
      // retried after 10 s, then 30 s, then every minute
      if (trStatus === 'deferred' && onScreen(box)) { fetchTranslation(key); return; } // it came into view meanwhile
      if (trStatus === 'error') { trFails++; trRetryAt = Date.now() + ([10_000, 30_000][trFails - 1] || 60_000); } else trFails = 0;
      // a stage goes on: drawing it again would start the line anew. Fork: but "Only the translation" has other lines to draw
      if (stage && !(trMode === 'only' && tr)) { paintUnder(); stage.retranslate(); follow(); } else paint();
    };
    // fork: a translation left for Gemini while the page was off screen is asked for once it comes into view
    whenInView(box, () => { if (track && trMode && trStatus === 'deferred' && result?.status === 'ok') fetchTranslation(track); });
    paint(); // nothing playing yet: the idle note until the first update brings a track
    let files = cfg.lyrics?.files === true;
    return {
      update(kind) {
        // a setting that came after the widget was built (Reduced motion, the e-ink theme, Graphics: Safe) takes the look away: the list
        if (look !== 'list' && !stylesAllowed()) { look = 'list'; resetCover(); paint(); return; }
        if (hazeKey && backgroundOf(o, look) === 'panel') paintBackdrop(); // the e-ink theme came on
        const key = trackKey(media);
        // a lyrics folder was chosen or removed in Settings: this song is asked again
        if (files !== (cfg.lyrics?.files === true)) { files = !files; fetcher.reset(); if (key && key === track) { fetchFor(key); return; } }
        if (key !== track) {
          // the same song with a length or album that arrived late: the lyrics on screen stay (a new fetch would blank them for a moment)
          if (look !== 'list' && key && track && songKey(media) === songNow && sameRecording(media) && result?.status === 'ok') {
            track = key; songAlbum = songAlbum || media.album || ''; songDur = songDur || Number(media.durMs) || 0; loadCover();
            if (timedShown !== true && hasPosition()) paint(); else follow(); // a position that came late turns the page into the timed look at once; one that is lost keeps the look
            return;
          }
          track = key; songNow = songKey(media); songAlbum = media?.album || ''; songDur = Number(media?.durMs) || 0;
          resetCover();
          loadCover();
          // clear the previous song's lines before awaiting this song's lookup (fetchFor clears again, for its
          // retry path): while the answer is in flight nothing of the old song may be repainted at the new position
          result = null; lines = []; words = null; loading = false;
          // reset the fetcher on idle so the same track coming back later (e.g. after the miss window) is looked up again
          if (!key) { requestGen++; retryAt = 0; fetcher.reset(); }
          paint();
          if (key) fetchFor(key);
          return;
        }
        loadCover();
        if (key && result?.status === 'error' && !loading && Date.now() > retryAt) { fetchFor(key); return; }
        if (key && trMode && trStatus === 'error' && result?.status === 'ok' && Date.now() > trRetryAt) fetchTranslation(key);
        // the player started or stopped reporting a position: follow the lines, or show them as a page. A look that is drawn keeps
        // going through a moment without one (a player's length can flicker), so it does not flash between the two
        if (timedShown !== null && timedShown !== hasPosition()) {
          if (timedShown === true && stage) {
            if (!posLostAt) posLostAt = Date.now();
            if (Date.now() - posLostAt < 4000) { follow(); return; }
          }
          posLostAt = 0; paint(); return;
        }
        posLostAt = 0;
        if (kind === 'fast' || kind === 'state') follow();
      },
      destroy() { destroyed = true; clearTimeout(browseTimer); if (tickTimer) clearTimeout(tickTimer); tickTimer = 0; document.removeEventListener('visibilitychange', onVisible); resetCover(); },
    };
  },
};
