// Fork patch: the computer's fans, each with its name, speed and share of its top speed, as bars or as fans that turn.
// The agent reads the mainboard's from HWiNFO's Gadget values and their top speeds from Armoury Crate (Fans.cs).
// A fan that stops, or a computer that goes away, runs down instead of freezing: slower and slower until it stands still.
import { D, LOCALE, PREVIEW, eInk, h, online, pulseShown, store, t } from '../main.js';
import { W } from '../registry.js';

const FRAME_MS = 33;       // 30 steps a second: an animation at the screen's own 120 Hz costs the phone far more (main.js, PULSING)
const SPEED = 6;           // degrees a second for each percent. The real speed would only be a blur
const SLOWEST = 50;        // a fan that turns at all is seen to turn
const TAU_UP = 0.6, TAU_DOWN = 1.3; // seconds: how fast a fan gets to its speed, and how slowly it runs down
const FULL = 95;           // from here on a fan counts as at full speed
const FORGET_MS = 60_000;  // a graphics card that is no longer there
const LAST = 'fans-last';
const R = 45, C = 2 * Math.PI * R;
const BLADE = 'M47 42C40 33 42 20 54 14C63 18 62 30 53 42Z';
const DIAL = `<svg viewBox="0 0 100 100" aria-hidden="true"><circle class="fansw-track" cx="50" cy="50" r="${R}"/><circle class="fansw-arc" cx="50" cy="50" r="${R}" stroke-dasharray="${C} ${C}"/></svg>`
  + `<svg class="fansw-blades" viewBox="0 0 100 100" aria-hidden="true">${Array.from({ length: 7 }, (_, i) => `<path transform="rotate(${(i * 360 / 7).toFixed(2)} 50 50)" d="${BLADE}"/>`).join('')}<circle cx="50" cy="50" r="8"/></svg>`;

const isGpu = (id) => id.startsWith('gpu:');
const num = (v) => Math.round(v).toLocaleString(LOCALE);
/** A fan's share of its top speed, 0 to 100: of the speed typed in Settings, else what the device itself reports, else of
 *  the one Armoury Crate measured. Null when there is nothing to compare with. */
export function fanShare(fan, ownMax) {
  const top = ownMax > 0 ? ownMax : null;
  if (fan.rpm != null && top) return Math.min(100, (fan.rpm / top) * 100);
  if (fan.pct != null) return Math.max(0, Math.min(100, fan.pct));
  return fan.rpm != null && fan.max > 0 ? Math.min(100, (fan.rpm / fan.max) * 100) : null;
}
/** One step of a fan's turning speed towards another, dt in seconds. It ends at a stand, not at ever smaller steps. */
export function fanStep(speed, target, dt) {
  const next = speed + (target - speed) * (1 - Math.exp(-dt / (target < speed ? TAU_DOWN : TAU_UP)));
  return target === 0 ? Math.max(0, next - dt * 5) : Math.abs(target - next) < 0.5 ? target : next;
}

W.fans = {
  needs: ['state', 'tick'],
  create(box, { o }) {
    const spin = o.design !== 'bars';
    const own = o.fans && typeof o.fans === 'object' ? o.fans : {};
    const calm = matchMedia('(prefers-reduced-motion: reduce)');
    const side = h('span', 'w-sub'), list = h('div', 'fansw-list'), note = h('div', 'fansw-note');
    box.classList.add('fansw', spin ? 'fansw-spin' : 'fansw-bars');
    box.append(h('div', 'w-title', o.title || t('panel.fans.title'), side), list, note);
    // id -> the fan as drawn; state: on, off (it stands still) or lost (nobody says)
    const fans = new Map();
    let board = null, laidOut = '', timer = 0, last = 0, seen = true, gone = false;

    const nameOf = (f) => {
      const typed = String(own[f.id]?.name || '').trim();
      if (typed) return typed;
      if (!isGpu(f.id)) return f.name.replace(/(\p{L})(\d)/u, '$1 $2');
      return [...fans.keys()].filter(isGpu).length > 1 ? f.name : t('panel.fans.gpu');
    };
    const add = (id, name) => {
      const el = h('div', 'fansw-i off'), n = h('div', 'fansw-n'), r = h('div', 'fansw-r'), p = h('div', 'fansw-p');
      const f = { id, name, el, n, r, p, state: 'lost', speed: 0, from: 0, angle: Math.random() * 360, rpm: null, pct: null, lostAt: Date.now() };
      if (spin) {
        const dial = h('div', 'fansw-dial');
        dial.innerHTML = DIAL;
        f.blades = dial.lastElementChild; f.arc = dial.querySelector('.fansw-arc');
        el.append(dial, p, n, r);
      } else {
        f.bar = h('i');
        el.append(n, r, p, h('div', 'fansw-bar', f.bar));
      }
      fans.set(id, f);
      return f;
    };
    const target = (f) => (f.state !== 'on' ? 0 : Math.max(SLOWEST, SPEED * (f.pct ?? Math.min(100, (f.rpm || 0) / 18))));

    /** Takes in the newest reading. */
    const read = () => {
      const now = Date.now(), snap = D.state?.pc?.fans, here = online !== false;
      const listed = here && Array.isArray(snap?.list) ? snap.list.filter((x) => typeof x?.id === 'string' && typeof x.name === 'string') : [];
      board = here ? snap?.board ?? null : 'offline';
      const ids = new Set();
      for (const x of listed) {
        if (own[x.id]?.hide === true) continue;
        ids.add(x.id);
        const f = fans.get(x.id) || add(x.id, x.name);
        f.name = x.name;
        const turns = x.rpm != null ? x.rpm > 0 : x.pct > 0;
        if (turns) { f.rpm = x.rpm ?? null; f.pct = fanShare(x, +own[x.id]?.max); }
        else if (f.state === 'on') f.from = f.speed;
        f.state = turns ? 'on' : 'off';
      }
      for (const [id, f] of fans) {
        if (ids.has(id)) continue;
        if (f.state !== 'lost') { if (f.state === 'on') f.from = f.speed; f.state = 'lost'; f.lostAt = now; }
        // unticked in HWiNFO, or a graphics card taken out: gone for good. A source that is silent keeps its fans
        if (isGpu(id) ? here && snap && now - f.lostAt > FORGET_MS : board === 'ok') { f.el.remove(); fans.delete(id); }
      }
      if (board === 'ok' && !PREVIEW) {
        const keep = [...fans.values()].filter((f) => !isGpu(f.id)).map((f) => [f.id, f.name]);
        if (JSON.stringify(store.get(LAST, null)) !== JSON.stringify(keep)) store.set(LAST, keep);
      }
    };

    /** The sizes: as large as all fans fit, in the number of columns that suits the card. */
    const layout = () => {
      // the mainboard's first, in HWiNFO's order, then the graphics cards
      const order = [...fans.values()].sort((a, b) => isGpu(a.id) - isGpu(b.id));
      const width = list.clientWidth, height = list.clientHeight, key = [width, height, ...order.map((f) => f.id)].join('|');
      if (key === laidOut) return;
      if (order.some((f, i) => list.children[i] !== f.el)) list.replaceChildren(...order.map((f) => f.el));
      if (!order.length || !width || !height) return;
      laidOut = key;
      const count = order.length;
      let cols = 1, size = 0, level = 0;
      if (spin) {
        // the height of the text under a fan: share, name and speed; on a small card without the speed, then without the
        // name, then none; each goes only when the fans would get smaller than this with it
        for (const [i, [text, least]] of [[54, 40], [32, 30], [20, 24], [0, 0]].entries()) {
          const sizes = Array.from({ length: count }, (_, c) => {
            const rows = Math.ceil(count / (c + 1));
            return Math.min((width - 10 * c) / (c + 1), (height - 6 * (rows - 1)) / rows - text - 3);
          });
          const best = Math.max(...sizes);
          // fewer columns when the fans hardly get smaller for it: the names then have more room
          const at = sizes.findIndex((s) => s >= best * (best > 0 ? 0.8 : 1));
          size = sizes[at]; cols = at + 1; level = i;
          if (size >= least) break;
        }
        list.style.setProperty('--size', Math.max(16, Math.min(170, Math.floor(size))) + 'px');
      } else {
        const row = (c) => height / Math.ceil(count / c);
        cols = row(1) < 28 && width >= 220 ? 2 : 1;
        level = row(cols) < 28 ? 1 : 0;
        box.classList.toggle('slim', (width - 10 * (cols - 1)) / cols < 160);
      }
      for (const n of [1, 2, 3]) box.classList.toggle('small' + n, level >= n);
      list.style.gridTemplateColumns = `repeat(${cols}, minmax(0, 1fr))`;
    };

    const set = (el, text) => { if (el.textContent !== text) el.textContent = text; };
    /** Draws one fan: while it runs down its numbers and its ring go down with it. */
    const draw = (f) => {
      const on = f.state === 'on';
      const left = on ? 1 : f.speed > 0 && f.from > 0 ? Math.min(1, f.speed / f.from) : 0;
      const share = f.pct == null ? null : f.pct * left;
      f.el.className = 'fansw-i' + (on ? (share >= FULL ? ' max' : '') : ' off');
      set(f.n, nameOf(f));
      set(f.p, f.state === 'lost' || share == null ? '–' : Math.round(share) + '%');
      set(f.r, f.state === 'lost' ? t('panel.fans.noData') : !on && left === 0 ? t('panel.fans.stopped') : f.rpm == null ? '' : num(f.rpm * left) + ' RPM');
      if (spin) {
        f.arc.style.strokeDashoffset = String(C * (1 - (share || 0) / 100));
        f.arc.style.visibility = share > 0.5 ? 'visible' : 'hidden'; // a round end draws a dot at nothing
        f.blades.style.transform = `rotate(${f.angle.toFixed(1)}deg)`;
      } else f.bar.style.transform = `scaleX(${((share || 0) / 100).toFixed(4)})`;
    };
    const paint = () => {
      for (const f of fans.values()) draw(f);
      const all = [...fans.values()], full = all.filter((f) => f.state === 'on' && f.pct >= FULL).length, off = all.filter((f) => f.state === 'off').length;
      set(side, board === 'offline' ? t('panel.fans.offline') : board === 'closed' ? t('panel.fans.closed') : board === 'silent' || board === 'empty' ? t('panel.fans.silent')
        : full ? t(full > 1 ? 'panel.fans.fullN' : 'panel.fans.full1', { n: full }) : off ? t(off > 1 ? 'panel.fans.offN' : 'panel.fans.off1', { n: off }) : '');
      side.classList.toggle('warn', board === 'ok' && full > 0);
      set(note, fans.size ? '' : board && board !== 'ok' && board !== 'offline' ? t('panel.fans.setup') : board === 'ok' ? t('panel.fans.none') : '');
    };

    const still = () => eInk || calm.matches;
    const onScreen = () => seen && !document.hidden && !document.body.classList.contains('night') && !box.hidden;
    const moving = () => [...fans.values()].some((f) => (spin && f.speed > 0) || f.speed !== target(f));
    const stop = () => { clearInterval(timer); timer = 0; };
    const step = () => {
      if (gone || !onScreen() || !moving()) { stop(); return; }
      const now = performance.now(), dt = Math.min(0.1, (now - last) / 1000);
      last = now;
      for (const f of fans.values()) {
        const was = f.speed;
        f.speed = fanStep(f.speed, target(f), dt);
        if (spin) f.angle = (f.angle + f.speed * dt) % 360;
        if (was || f.speed) draw(f);
      }
    };
    const run = () => {
      if (still()) { stop(); for (const f of fans.values()) { f.speed = target(f); draw(f); } return; }
      if (!timer && onScreen() && moving()) { last = performance.now(); timer = setInterval(step, FRAME_MS); }
    };

    // after a start with HWiNFO closed the card still says which fans it is waiting for
    for (const x of PREVIEW ? [] : store.get(LAST, null) || []) if (Array.isArray(x) && typeof x[0] === 'string' && own[x[0]]?.hide !== true) add(x[0], String(x[1]));
    const sizes = new ResizeObserver(layout);
    sizes.observe(list);
    const eye = new IntersectionObserver((entries) => { seen = entries[entries.length - 1].isIntersecting; run(); });
    eye.observe(box);
    return {
      update(kind) {
        if (kind === 'state') { read(); paint(); layout(); }
        // a Smart Stack keeps its hidden cards in place, where the observer still sees them
        else if (seen && timer && !pulseShown(box)) { stop(); return; }
        if (kind !== 'tick' || timer || pulseShown(box)) run();
      },
      destroy() { gone = true; stop(); sizes.disconnect(); eye.disconnect(); },
    };
  },
};
