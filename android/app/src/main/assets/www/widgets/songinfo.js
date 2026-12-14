import { api, h, media, t } from '../main.js';
import { W } from '../registry.js';
import { onScreen, whenInView } from './in-view.js';

// fork: About the song. Genius's description of the song playing on the computer (translated by the agent when it is not
// already in the widget's language), or one Gemini wrote when Genius has none. It scrolls down by itself at the chosen
// speed and, with "Go back to the top" on (the default), starts again from the top. The credit names who wrote it and who
// translated it ("Genius · Gemini", "Genius", "Gemini"), like the Synced lyrics widget's.

/** Scroll speeds in text lines a second, so a larger widget (larger text) reads at the same pace. */
export const SPEEDS = { xslow: 0.2, slow: 0.32, normal: 0.45, fast: 0.65, xfast: 0.95 };
const NAMES = { genius: 'Genius', gemini: 'Gemini', google: 'Google', mymemory: 'MyMemory' };
const TOP_PAUSE = 3000, END_PAUSE = 4000, TOUCH_PAUSE = 6000;

/** The credit for an answer: who wrote it, then who translated it (when someone else did). */
export function creditOf(a) {
  const parts = [NAMES[a?.source]].filter(Boolean);
  if (a?.translatedBy && NAMES[a.translatedBy] && a.translatedBy !== a.source) parts.push(NAMES[a.translatedBy]);
  return parts.join(' · ');
}

const REASON_SOURCES = { ...NAMES, translator: null };

/** One reason line: "Gemini: saturado (error 503)" (the agent names the service and why; never a key or a song). */
export function reasonText(r) {
  if (!r || typeof r !== 'object') return '';
  const src = NAMES[r.source] || t('w.songinfo.r.translator');
  const code = String(r.code || 'refused');
  const key = r.source === 'genius' && code === 'badkey' ? 'w.songinfo.r.badtoken' : `w.songinfo.r.${code}`;
  let why = t(key, { status: r.status ?? '' });
  if (why === key) why = t('w.songinfo.r.refused', { status: r.status ?? '' });
  if (!r.status) why = why.replace(/\s*\([^)]*\)\s*$/, '');
  return `${src}: ${why}`;
}

/** "Reintenta en 2 min" for a wait in seconds. */
export function retryText(sec) {
  const n = Number(sec);
  if (!(n > 0)) return '';
  return t('w.songinfo.retry', { time: n < 60 ? `${Math.ceil(n)} s` : `${Math.ceil(n / 60)} min` });
}

/** The note under a short Genius description Gemini could not complete: why, without the length. */
export function fallbackNote(reasons) {
  const g = (Array.isArray(reasons) ? reasons : []).filter((r) => r?.source === 'gemini').pop();
  if (!g || g.code === 'unknown') return t('w.songinfo.fallback.unknown');
  return t('w.songinfo.fallback.failed', { reason: reasonText(g).replace(/^Gemini:\s*/, '') });
}

/** The description's paragraphs as elements; "*Album*" in italics, everything else as text. */
function paragraphs(text) {
  return String(text || '').split(/\n\s*\n+/).map((p) => p.trim()).filter(Boolean).map((p) => {
    const el = h('p', '');
    p.split(/(\*[^*\n]+\*)/).forEach((part) => {
      if (/^\*[^*\n]+\*$/.test(part)) el.append(h('em', '', part.slice(1, -1)));
      else if (part) el.append(document.createTextNode(part));
    });
    return el;
  });
}

W.songinfo = {
  needs: ['state', 'media'],
  create(box, { o, page, w }) {
    const wq = 'widget=' + encodeURIComponent(`${page.id}/${w.id}`);
    const credit = h('div', 'si-credit');
    const head = h('div', 'si-head', h('div', 'w-title', o.title || t('w.songinfo.title')), credit);
    const song = h('div', 'si-song');
    const body = h('div', 'si-body');
    const list = h('div', 'si-list', body);
    const bar = h('div', 'si-bar', h('i'));
    const note = h('div', 'ly-note si-note');
    const why = h('div', 'si-reasons');
    const showSong = o.showSong !== false;
    song.hidden = true;
    box.append(head, song, list, bar, note, why);
    const speed = SPEEDS[o.scrollSpeed] || SPEEDS.normal;
    const loop = o.loop !== false;
    let track = '', gen = 0, retryAt = 0, status = '', deferred = false;
    // the scroll: its own position (fractions of a pixel add up even where scrollTop keeps whole pixels), paused at the top,
    // at the end and after a touch; it runs only while the widget is on screen
    let y = 0, last = 0, holdUntil = 0, phase = 'down', frame = 0, visible = true;
    const say = (text) => { note.textContent = text || ''; note.hidden = !text; };
    // fork: why it found nothing, one small line per service, and when it asks again
    const explain = (a) => {
      const lines = (Array.isArray(a?.reasons) ? a.reasons : []).map(reasonText).filter(Boolean);
      if (a?.status === 'error' && a.retryInSec) lines.push(retryText(a.retryInSec));
      why.replaceChildren(...[...new Set(lines)].map((l) => h('div', '', l)));
      why.hidden = !lines.length;
    };
    const lineHeight = () => parseFloat(getComputedStyle(body.firstElementChild || body).lineHeight) || 20;
    const paintBar = () => {
      const max = list.scrollHeight - list.clientHeight;
      bar.hidden = !(max > 1);
      if (bar.hidden) return;
      bar.style.top = `${list.offsetTop + 4}px`; // under the header, however many lines it takes at this size
      bar.firstChild.style.height = `${(list.clientHeight / list.scrollHeight) * 100}%`;
      bar.firstChild.style.top = `${(list.scrollTop / list.scrollHeight) * 100}%`;
    };
    const tick = (now) => {
      frame = 0;
      const dt = Math.min(100, now - (last || now));
      last = now;
      const max = list.scrollHeight - list.clientHeight;
      if (max > 1 && now >= holdUntil) {
        if (phase === 'down') {
          y = Math.min(max, y + (speed * lineHeight() * dt) / 1000);
          list.scrollTop = y;
          if (y >= max) { phase = 'end'; holdUntil = now + END_PAUSE; }
        } else if (phase === 'end' && loop) {
          // back to the top in one smooth move, then the pause before going down again
          list.scrollTo?.({ top: 0, behavior: 'smooth' });
          if (!list.scrollTo) list.scrollTop = 0;
          y = 0; phase = 'down'; holdUntil = now + TOP_PAUSE + 600;
        }
      }
      paintBar();
      if (visible && status === 'ok') frame = requestAnimationFrame(tick);
    };
    const run = () => { if (!frame && visible && status === 'ok') { last = 0; frame = requestAnimationFrame(tick); } };
    const stop = () => { if (frame) cancelAnimationFrame(frame); frame = 0; };
    const restart = () => { y = 0; phase = 'down'; list.scrollTop = 0; holdUntil = performance.now() + TOP_PAUSE; };
    // a finger takes over: the scroll waits, then goes on from where the finger left it
    const touched = () => { holdUntil = performance.now() + TOUCH_PAUSE; phase = 'down'; };
    list.addEventListener('touchstart', touched, { passive: true });
    list.addEventListener('wheel', touched, { passive: true });
    list.addEventListener('scroll', () => { if (performance.now() < holdUntil && phase === 'down') y = list.scrollTop; paintBar(); }, { passive: true });
    if (typeof IntersectionObserver === 'function') {
      new IntersectionObserver((entries) => {
        visible = entries.some((e) => e.isIntersecting);
        if (visible) run(); else stop();
      }).observe(box);
    }
    const show = (a) => {
      status = a?.status || 'error';
      box.classList.toggle('si-ok', status === 'ok');
      explain(status === 'none' || status === 'error' ? a : null);
      if (status !== 'ok') {
        stop(); body.replaceChildren(); credit.textContent = ''; bar.hidden = true;
        if (status === 'loading') song.hidden = !showSong || !song.textContent;
        say(status === 'loading' ? t('w.songinfo.loading') : status === 'off' ? t('w.songinfo.off') : status === 'idle' ? t('w.songinfo.idle') : status === 'notstreaming' ? t('w.streamingOnly')
          : a?.setup ? t('w.songinfo.setup') : status === 'none' ? t('w.songinfo.none') : t('w.songinfo.error'));
        return;
      }
      say('');
      credit.textContent = creditOf(a);
      body.replaceChildren(...paragraphs(a.text));
      if (a.shortFallback) body.append(h('p', 'si-fallback-note', fallbackNote(a.reasons)));
      restart();
      run();
    };
    const trackKey = (m) => (m?.title && !m.phone ? [m.app, m.title, m.artist, !!m.service].join('\n') : '');
    const load = async (key) => {
      const mine = ++gen;
      deferred = false;
      if (o.lookup === false) { show({ status: 'off' }); return; }
      song.textContent = [media?.title, media?.artist].filter(Boolean).join(' · ');
      song.hidden = !showSong || !song.textContent;
      show({ status: 'loading' });
      let a;
      const ahead = typeof IntersectionObserver === 'function' && !onScreen(box);
      try { a = await api(`/songinfo?${wq}${ahead ? '&prefetch=1' : ''}`, 'GET', 45_000); } catch (_) { a = { status: 'error' }; }
      if (mine === gen && key === track && a?.status === 'deferred') { // still "loading" until in view
        deferred = true;
        if (onScreen(box)) load(key); // it came into view while the agent answered
        return;
      }
      if (mine !== gen || key !== track) return; // another song since
      if (!a || typeof a !== 'object') a = { status: 'error' };
      if (a.status === 'ok' && (a.title || a.artist)) song.textContent = [a.title, a.artist].filter(Boolean).join(' · ');
      if (a.status === 'error') retryAt = Date.now() + Math.max(30, Number(a.retryInSec) || 0) * 1000;
      show(a);
    };
    show({ status: o.lookup === false ? 'off' : 'idle' });
    whenInView(box, () => { if (deferred && track) load(track); });
    return {
      update() {
        const key = trackKey(media);
        if (key !== track) {
          track = key;
          if (key) load(key);
          else { gen++; song.hidden = true; song.textContent = ''; show({ status: o.lookup === false ? 'off' : 'idle' }); }
          return;
        }
        if (key && status === 'error' && Date.now() > retryAt) load(key);
      },
      destroy() { stop(); },
    };
  },
};
