// Fork patch: the remote controls. Three separate widgets: the air conditioner (infrared, through the agent's BroadLink
// remote), the room sensor (Smart Life) and the Philips Hue lights. Their settings are in Settings › General.
import { API, LOCALE, PANEL_HEADERS, ago, api, cfg, clockPeriod, fmtClock, h, haptic, icon, online, store, t, toast } from '../main.js';
import { W } from '../registry.js';
import { every } from './helpers.js';

const POWER = '<svg class="pcp-ico" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><path d="M12 3v8"/><path d="M6.4 6.6a8 8 0 1 0 11.2 0"/></svg>';
const R = 44, C = 2 * Math.PI * R;
const RING = `<svg class="pcp-ring" viewBox="0 0 100 100"><circle class="pcp-track" cx="50" cy="50" r="${R}"/><circle class="pcp-arc" cx="50" cy="50" r="${R}" stroke-dasharray="${C} ${C}"/></svg>`;

const timeOf = (ms) => {
  const d = new Date(ms), time = fmtClock(d.getHours(), d.getMinutes(), clockPeriod(d));
  return d.toDateString() === new Date().toDateString() ? time : `${d.toLocaleDateString(LOCALE, { weekday: 'short', day: 'numeric' })} ${time}`;
};
/** Posts to the agent; null when it worked, else the text to show. */
async function post(path) {
  try {
    const r = await fetch(API + path, { method: 'POST', cache: 'no-store', headers: { ...PANEL_HEADERS, 'X-PhoneBox-Timeout': '15000' } });
    if (r.ok) return null;
    const j = await r.json().catch(() => ({}));
    const key = 'panel.rem.err.' + j.code;
    const text = j.code ? t(key) : '';
    return text && text !== key ? text : j.error || 'HTTP ' + r.status;
  } catch (_) { return t('panel.pcNoAnswer'); }
}

// ---------------------------------------------------------------- air conditioner
// Infrared only goes one way: what shows is the last order sent from here, and the widget says so. A provider that does
// know the unit's state sets "reported". Through a Smart Life remote the last order can also come from the Smart Life app
// (last.via "app"), or have gone out without Smart Life seeing it (last.via "local").
W.aircon = {
  needs: ['tick'],
  create(box, { o }) {
    box.classList.add('pcp', 'acw');
    const btn = h('button', 'pcp-btn'); btn.type = 'button';
    btn.innerHTML = RING + `<span class="pcp-icon">${POWER}</span>`;
    const arc = btn.querySelector('.pcp-arc');
    const state = h('div', 'pcp-state'), sub = h('div', 'pcp-sub'), hint = h('div', 'pcp-hint');
    const plus = h('button', 'acw-key', '+'), minus = h('button', 'acw-key', '−'), modeBtn = h('button', 'acw-key acw-mode');
    for (const b of [plus, minus, modeBtn]) b.type = 'button';
    plus.setAttribute('aria-label', t('panel.ac.warmer')); minus.setAttribute('aria-label', t('panel.ac.colder'));
    const keys = h('div', 'acw-keys', plus, minus, modeBtn);
    // full control: one chip for each thing the unit has
    const chip = (key, next) => {
      const b = h('button', 'acw-chip', h('span', null, t('panel.ac.k.' + key)), h('b')); b.type = 'button';
      b.onclick = () => { const c = chosen(); if (c) pick(whole({ ...c, ...next(c) })); };
      return b;
    };
    const after = (list, x) => list[(list.indexOf(x) + 1) % list.length];
    const chips = {
      mode: chip('mode', (c) => ({ mode: after(data.full.modes, c.mode) })),
      fan: chip('fan', (c) => ({ fan: after(fansOf(c.mode), c.fan) })),
      eco: chip('eco', (c) => ({ eco: !c.eco })),
      swingV: chip('swingV', (c) => ({ swingV: !c.swingV })),
      swingH: chip('swingH', (c) => ({ swingH: !c.swingH })),
    };
    const chipRow = h('div', 'acw-chips', ...Object.values(chips));
    box.append(h('div', 'w-title', o.title || t('panel.ac.title'), h('span', 'w-sub', t('panel.ac.oneWay'))),
      h('div', 'pcp-body', btn, h('div', 'pcp-txt', state, sub, hint), keys), chipRow);
    const side = box.querySelector('.w-sub');

    let data = null, failed = false, sending = false, picked = null, timer = 0, gone = false;
    let degrees = store.get('ac-last', null)?.temp ?? 24; // what a mode with no temperature goes back to
    const heats = (mode) => mode === 'cool' || mode === 'heat';
    // a Smart Life remote's fan mode has no auto speed (noAutoFan)
    const fansOf = (mode) => data.full.fans.filter((f) => (heats(mode) || f !== 'turbo') && !(f === 'auto' && data.full.noAutoFan?.includes(mode)));
    const has = (extra) => !data.full.extras || data.full.extras.includes(extra);
    /** A whole state the unit can be in, for a TCL (Tcl112.cs tidies it the same way). */
    const whole = (s) => {
      if (s.temp != null) degrees = Math.min(data.full.max, Math.max(data.full.min, s.temp));
      const warm = heats(s.mode);
      const fans = fansOf(s.mode), fan = s.mode === 'dry' ? 'low' : !warm && s.fan === 'turbo' ? 'high' : s.fan || 'auto';
      const x = { mode: s.mode, temp: warm ? degrees : null, fan: s.mode === 'dry' || fans.includes(fan) ? fan : fans[0], eco: warm && has('eco') && !!s.eco, swingV: has('swingV') && !!s.swingV, swingH: has('swingH') && !!s.swingH };
      return { ...x, id: JSON.stringify(x) };
    };
    const orders = () => (data?.codes || []).filter((c) => c.mode !== 'off');
    const isOn = () => !!data?.last && data.last.mode !== 'off';
    const sameMode = (mode) => orders().filter((c) => c.mode === mode).sort((a, b) => (a.temp ?? 0) - (b.temp ?? 0));
    const nearest = (mode, temp) => sameMode(mode).reduce((best, c) => (!best || Math.abs((c.temp ?? 0) - (temp ?? 24)) < Math.abs((best.temp ?? 0) - (temp ?? 24)) ? c : best), null);
    /** The state shown as chosen: one just picked with the keys, the one running, or the one that ran last. */
    const chosen = () => {
      if (picked) return picked;
      const want = isOn() ? data.last : store.get('ac-last', null);
      if (data.full) return whole(want && data.full.modes.includes(want.mode) ? want : { mode: 'cool', temp: 24 });
      return (want && orders().find((c) => c.mode === want.mode && (c.temp ?? null) === (want.temp ?? null))) || nearest('cool', 24) || orders()[0] || null;
    };
    const label = (c) => t('panel.ac.mode.' + c.mode) + (c.temp != null ? ` ${c.temp}°` : '');

    const load = async () => {
      const was = sending;
      try { const d = await api('/aircon'); if (!was && !sending) data = d; failed = false; } catch (_) { failed = true; }
      render();
    };
    const send = async (c) => {
      clearTimeout(timer);
      if (sending) return;
      sending = true; render();
      const { id, ...all } = c;
      const query = data.full ? new URLSearchParams(Object.entries(all).filter(([, v]) => v != null)) : 'id=' + encodeURIComponent(id);
      const error = await post('/aircon/send?' + query);
      sending = false;
      if (error) toast(error, 'err', '', 5);
      else { data.last = { ...all, at: Date.now() }; if (c.mode !== 'off') store.set('ac-last', all); }
      // keys pressed meanwhile: the newest choice goes out too
      if (picked && picked.id !== c.id && !error && isOn()) later(picked); else if (isOn() || error) picked = null;
      if (!gone) render();
    };
    // a few presses in a row send only the last state
    const later = (c) => { clearTimeout(timer); timer = setTimeout(() => { if (!sending) send(c); }, 900); };
    const pick = (c) => { if (!c) return; haptic(); picked = c; if (isOn()) later(c); render(); };
    const step = (d) => {
      const c = chosen(); if (!c) return;
      if (data.full) { if (heats(c.mode) && c.temp + d >= data.full.min && c.temp + d <= data.full.max) pick(whole({ ...c, temp: c.temp + d })); return; }
      const list = sameMode(c.mode), at = list.findIndex((x) => x.id === c.id);
      pick(list[at + d]);
    };
    plus.onclick = () => step(1);
    minus.onclick = () => step(-1);
    modeBtn.onclick = () => {
      const c = chosen(), modes = [...new Set(orders().map((x) => x.mode))];
      if (c) pick(nearest(modes[(modes.indexOf(c.mode) + 1) % modes.length], c.temp));
    };
    btn.onclick = () => {
      haptic();
      if (!isOn()) { const c = chosen(); if (c) send(c); return; }
      const off = data.full ? { id: 'off', mode: 'off' } : data.codes.find((c) => c.mode === 'off');
      if (off) { picked = null; send(off); } else toast(t('panel.ac.noOff'), 'err', '', 5);
    };

    function render() {
      const ready = !!data?.configured, c = ready ? chosen() : null, on = ready && isOn();
      const dead = failed || online === false;
      box.dataset.pcp = sending ? 'starting' : on ? 'on' : 'off';
      box.dataset.ac = on && c ? c.mode : 'off';
      btn.disabled = !ready || dead || sending;
      arc.style.strokeDashoffset = String(sending ? C * 0.72 : on ? 0 : C);
      keys.hidden = !ready;
      const list = c ? sameMode(c.mode) : [], at = c ? list.findIndex((x) => x.id === c.id) : -1;
      const full = ready && !!data.full;
      box.classList.toggle('acw-full', full);
      chipRow.hidden = !full;
      if (full) {
        const look = (key, text, lit, usable = true) => { const b = chips[key]; b.lastChild.textContent = text; b.classList.toggle('on', lit); b.disabled = dead || !usable; };
        look('mode', t('panel.ac.mode.' + c.mode), true);
        look('fan', t('panel.ac.fan.' + c.fan), c.fan !== 'auto', c.mode !== 'dry');
        look('eco', t(c.eco ? 'panel.ac.on' : 'panel.ac.no'), c.eco, heats(c.mode));
        for (const k of ['swingV', 'swingH']) look(k, t(c[k] ? 'panel.ac.moving' : 'panel.ac.fixed'), c[k]);
        for (const k of ['eco', 'swingV', 'swingH']) chips[k].hidden = !has(k);
        plus.hidden = minus.hidden = !heats(c.mode);
        plus.disabled = dead || c.temp >= data.full.max;
        minus.disabled = dead || c.temp <= data.full.min;
        modeBtn.hidden = true;
      } else {
        plus.disabled = dead || at < 0 || at >= list.length - 1;
        minus.disabled = dead || at <= 0;
        plus.hidden = minus.hidden = list.length < 2;
        modeBtn.hidden = new Set(orders().map((x) => x.mode)).size < 2;
        modeBtn.disabled = dead;
        modeBtn.textContent = c ? t('panel.ac.mode.' + c.mode) : '';
      }
      side.hidden = !ready || data.reported;
      state.textContent = !data ? t(failed ? 'panel.pcp.nc' : 'panel.pcp.checking') : !ready ? t('panel.pcp.unset') : on && c ? label(c) : data.last ? t('panel.ac.off') : t('panel.ac.none');
      sub.textContent = !data ? '' : !ready ? t('panel.ac.unsetHint') : dead ? t('panel.pcp.nc')
        : sending ? t('panel.ac.sending') : data.last ? t(data.reported ? 'panel.ac.reported' : data.last.via === 'app' ? 'panel.ac.lastApp' : data.last.via === 'local' ? 'panel.ac.lastLocal' : 'panel.ac.lastOrder', { time: timeOf(data.last.at) }) : '';
      hint.textContent = ready && !on && c ? t('panel.ac.willBe', { state: label(c) }) : '';
      hint.hidden = !hint.textContent;
    }
    render();
    const tick = every(10_000, load);
    return { update: tick, destroy() { gone = true; clearTimeout(timer); } };
  },
};

// ---------------------------------------------------------------- room sensor
const STALE_MS = 6 * 3600_000; // a sensor on batteries sleeps and reports now and then; older than this it may be gone
W.room = {
  needs: ['tick'],
  create(box, { o }) {
    box.classList.add('roomw');
    const temp = h('div', 'roomw-v roomw-t'), hum = h('div', 'roomw-v roomw-h'), foot = h('div', 'roomw-foot');
    const title = h('div', 'w-title');
    box.append(title, h('div', 'roomw-body', temp, hum), foot);
    let data = null, failed = false, shown = '';
    const num = (v, digits) => v.toLocaleString(LOCALE, { maximumFractionDigits: digits, minimumFractionDigits: 0 });
    const render = () => {
      const r = data?.reading;
      const old = !!r?.at && Date.now() - r.at > STALE_MS;
      const line = !data ? (failed ? t('panel.pcNoAnswer') : '') : !data.configured ? t('panel.room.unset')
        : !r ? data.error || t('panel.room.noData') : [data.error ? t('panel.room.cloudError') : '', data.via === 'local' ? t('panel.room.local') : r.at ? t('panel.room.reported', { ago: ago(r.at) }) : '', r.batteryLow ? t('panel.room.battery') : ''].filter(Boolean).join(' · ');
      const key = JSON.stringify([r?.temp, r?.humidity, r?.batteryLow, line, old, data?.name]);
      if (key === shown) return;
      shown = key;
      title.replaceChildren(o.title || data?.name || t('panel.room.title'));
      box.classList.toggle('roomw-old', old || !!data?.error || !!r?.batteryLow);
      temp.replaceChildren(icon('thermometer'), h('b', null, r?.temp != null ? num(r.temp, 1) + '°' : '—'));
      hum.replaceChildren(icon('droplet'), h('b', null, r?.humidity != null ? num(r.humidity, 0) + '%' : '—'));
      foot.textContent = line;
    };
    render();
    // the agent decides how fresh: every 10 s from a sensor on the home network, every 5 min from Tuya's cloud
    const tick = every(15_000, async () => { try { data = await api('/room', 'GET', 20_000); failed = false; } catch (_) { failed = true; } render(); return !failed; }, 15_000);
    return { update: () => { tick(); render(); } };
  },
};

// ---------------------------------------------------------------- Philips Hue lights
const WHITES = [['candle', '#ff9d3c'], ['warm', '#ffc884'], ['neutral', '#fff0dc'], ['cold', '#dbe6ff']];
const COLOURS = [['red', '#ff3b30'], ['orange', '#ff9500'], ['green', '#34c759'], ['blue', '#2f6bff'], ['purple', '#8f4dff'], ['pink', '#ff5fa8']];
W.hue = {
  needs: ['tick'],
  create(box, { o }) {
    box.classList.add('huew');
    const kind = o.show === 'lights' ? 'light' : 'room';
    const only = String(o.only || '').split(',').map((x) => x.trim().toLowerCase()).filter(Boolean);
    const grid = h('div', 'huew-grid'), count = h('span', 'w-sub');
    box.append(h('div', 'w-title', o.title || t('panel.hue.title'), count), grid);
    let data = null, failed = false, shown = '', dragging = false, quietUntil = 0, picking = null, open = null; // picking: the light or room whose colours show; open: the room's lights and scenes

    const items = () => {
      const list = (kind === 'light' ? data?.lights : data?.rooms) || [];
      return only.length ? only.map((n) => list.find((x) => x.name.toLowerCase() === n)).filter(Boolean) : list;
    };
    const load = async () => {
      if (dragging || Date.now() < quietUntil) return;
      let next = null;
      try { next = await api('/hue', 'GET', 12_000); failed = false; } catch (_) { failed = true; }
      if (next && !dragging && Date.now() >= quietUntil && JSON.stringify(next) !== JSON.stringify(data)) data = next; // the tiles hold on to these objects
      render();
    };
    const set = async (x, change, of = kind) => {
      quietUntil = Date.now() + 2500; // the bridge takes a moment to say the new state
      if ('on' in change) x.on = change.on;
      if ('bri' in change) { x.bri = change.bri; x.on = true; }
      if (change.scene) { x.on = true; for (const s of x.scenes) s.active = s.id === change.scene; }
      if (change.look) { x.on = true; x.rgb = [...WHITES, ...COLOURS].find(([k]) => k === change.look)[1]; }
      render();
      const error = await post(`/hue/set?kind=${of}&id=${encodeURIComponent(x.id)}&` + new URLSearchParams(change));
      if (error) { toast(error, 'err', '', 5); quietUntil = 0; load(); }
    };
    // Fork patch (Settings > Philips Hue > "Change the brightness while sliding", off by default): while a brightness
    // slider moves, the newest level goes to the bridge, one command at a time and no more often than the bridge
    // likes (about 10 a second for a light, 1 a second for a room: here 1 each 200 ms / 600 ms). The lift sends the
    // final level as before, after any command still on its way. Off: nothing is sent until the lift, as before.
    const LIVE_GAP = { light: 200, room: 600 };
    let liveNext = null, liveBusy = null, liveAt = 0, liveTimer = 0;
    const liveSend = () => {
      clearTimeout(liveTimer); liveTimer = 0;
      if (!liveNext || liveBusy) return;
      const wait = liveAt + LIVE_GAP[liveNext.of] - Date.now();
      if (wait > 0) { liveTimer = setTimeout(liveSend, wait); return; }
      const { x, of, bri } = liveNext;
      liveNext = null; liveAt = Date.now(); quietUntil = Date.now() + 2500;
      // a failure stays quiet here: the lift's own command says so
      liveBusy = post(`/hue/set?kind=${of}&id=${encodeURIComponent(x.id)}&bri=${bri}`).finally(() => { liveBusy = null; liveSend(); });
    };
    const live = (x, of, bri) => { if (cfg?.hue?.liveBrightness !== true) return; liveNext = { x, of, bri }; liveSend(); };
    const liveEnd = async () => { liveNext = null; clearTimeout(liveTimer); liveTimer = 0; if (liveBusy) await liveBusy; };
    const tile = (x, of = kind) => {
      const dim = x.dims && x.reachable;
      const value = h('span', 'huew-val', !x.reachable ? t('panel.hue.gone') : x.on ? x.bri + ' %' : t('panel.hue.off'));
      const e = h('div', 'huew-tile' + (x.on ? ' on' : '') + (x.reachable ? '' : ' gone'));
      e.style.setProperty('--hue', x.rgb);
      const main = h('button', 'huew-main', icon('lightbulb'), h('span', 'huew-name', x.name), value);
      main.type = 'button'; main.disabled = !x.reachable;
      main.setAttribute('aria-pressed', String(x.on));
      main.onclick = () => { haptic(); set(x, { on: !x.on }, of); };
      e.append(main);
      if (dim) {
        const slide = h('input', 'huew-slide'); slide.type = 'range'; slide.min = 1; slide.max = 100; slide.value = x.bri;
        slide.setAttribute('aria-label', `${x.name}: ${t('panel.hue.brightness')}`);
        slide.style.setProperty('--p', x.bri + '%');
        slide.onpointerdown = () => { dragging = true; };
        slide.oninput = () => { dragging = true; value.textContent = slide.value + ' %'; slide.style.setProperty('--p', slide.value + '%'); live(x, of, +slide.value); };
        slide.onchange = async () => { const bri = +slide.value; await liveEnd(); dragging = false; set(x, { bri }, of); };
        slide.onpointerup = slide.onpointercancel = () => { setTimeout(() => { dragging = false; }, 0); };
        e.append(slide);
      }
      if (x.reachable && o.colours !== false && (x.color || x.ct)) {
        const p = h('button', 'huew-pal', icon('palette')); p.type = 'button';
        p.setAttribute('aria-label', `${x.name}: ${t('panel.hue.colour')}`);
        p.onclick = () => { haptic(); picking = { of, id: x.id }; render(); };
        e.append(p);
      }
      if (of === 'room' && x.lights?.length && open !== x.id) {
        const n = x.lights.length, scene = x.scenes?.find((s) => s.active);
        const more = h('button', 'huew-more', h('span', null, h('b', null, t(n === 1 ? 'panel.hue.light1' : 'panel.hue.lightsN', { n })), scene && x.on ? ' · ' + scene.name : ''), icon('chevron-right'));
        more.type = 'button';
        more.setAttribute('aria-label', `${x.name}: ${t('panel.hue.open')}`);
        more.onclick = () => { haptic(); open = x.id; render(); };
        e.append(more);
      }
      return e;
    };
    /** One room opened: its lights and its scenes. */
    const room = (x) => {
      const back = h('button', 'huew-back', icon('chevron-right')); back.type = 'button';
      back.setAttribute('aria-label', t('panel.hue.back'));
      back.onclick = () => { haptic(); open = null; render(); };
      const lights = x.lights.map((id) => data.lights.find((l) => l.id === id)).filter(Boolean);
      const scenes = (x.scenes || []).map((s) => {
        const dot = h('i'), [a = '#3a3f47', ...rest] = s.colors;
        dot.style.background = rest.length ? `linear-gradient(135deg, ${[a, ...rest].join(', ')})` : a;
        const b = h('button', 'huew-scene' + (s.active && x.on ? ' on' : ''), dot, h('b', null, s.name)); b.type = 'button';
        b.onclick = () => { haptic(); set(x, { scene: s.id }, 'room'); };
        return b;
      });
      return h('div', 'huew-room', h('div', 'huew-head', back, tile(x, 'room')),
        h('div', 'huew-cols',
          h('div', 'huew-col', h('div', 'huew-cap', t('panel.hue.title')), h('div', 'huew-list huew-lights', ...lights.map((l) => tile(l, 'light')))),
          h('div', 'huew-col', h('div', 'huew-cap', t('panel.hue.scenes')), h('div', 'huew-list huew-scenes', ...(scenes.length ? scenes : [h('div', 'huew-none', t('panel.hue.noScenes'))])))));
    };
    const picker = (x, of) => {
      const dots = [...(x.ct || x.color ? WHITES : []), ...(x.color ? COLOURS : [])].map(([look, col]) => {
        const b = h('button', 'huew-dot'); b.type = 'button'; b.style.background = col;
        b.setAttribute('aria-label', t('panel.hue.look.' + look));
        b.onclick = () => { haptic(); picking = null; set(x, { look }, of); };
        return b;
      });
      const close = h('button', 'huew-close', '×'); close.type = 'button';
      close.setAttribute('aria-label', t('panel.dismiss'));
      close.onclick = () => { picking = null; render(); };
      return h('div', 'huew-pick', h('div', 'huew-pick-head', x.name, close), h('div', 'huew-dots', dots));
    };
    function render() {
      if (dragging) return;
      const list = items(), key = JSON.stringify([list, open && data?.lights, picking, open, failed, data?.configured, data?.error]);
      if (key === shown) return;
      shown = key;
      const pick = picking && (picking.of === 'light' ? data?.lights : data?.rooms)?.find((x) => x.id === picking.id);
      const opened = open && list.find((x) => x.id === open);
      const scrolls = [...grid.querySelectorAll('.huew-list')].map((e) => e.scrollTop);
      const lit = list.filter((x) => x.on).length;
      count.textContent = list.length ? t('panel.hue.count', { n: lit, all: list.length }) : '';
      const note = !data ? t(failed ? 'panel.pcNoAnswer' : 'w.loading') : !data.configured ? t('panel.hue.unset')
        : data.error ? (data.code ? t('panel.rem.err.hue_' + data.code) : data.error) : !list.length ? t('panel.hue.none') : '';
      grid.classList.toggle('picking', !!pick);
      grid.classList.toggle('opened', !note && !pick && !!opened);
      grid.classList.toggle('rooms', kind === 'room');
      box.classList.toggle('huew-in', !note && !pick && !!opened);
      if (note) grid.replaceChildren(h('div', 'empty', note));
      else if (pick) grid.replaceChildren(picker(pick, picking.of));
      else if (opened) { grid.replaceChildren(room(opened)); grid.querySelectorAll('.huew-list').forEach((e, i) => { e.scrollTop = scrolls[i] || 0; }); }
      else grid.replaceChildren(...list.map((x) => tile(x)));
    }
    render();
    const tick = every(4000, load);
    return { update: tick, destroy() { liveNext = null; clearTimeout(liveTimer); } }; // fork: no live level after the widget is gone
  },
};
