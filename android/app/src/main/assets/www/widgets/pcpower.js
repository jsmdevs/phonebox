// Fork patch: the PC power widget and the PC-off screen. The PC has a power card that shows up in Smart Life; the phone
// app reads and switches it itself (PcPower.kt), over the home network or the Tuya Cloud API, so this works while the PC and its agent are
// off. The page never sees the Tuya keys: it asks the app for "state", "on" or "off" (bridge.pcPowerAsk) and the answer
// comes back through window.onPcPower.
//
// While the agent answers, the PC is on and Tuya is not asked (its free plan counts calls); otherwise the card is asked
// every 30 s (5 s on the home network) while a widget or the PC-off screen is up, and every 4 s while a switch is under way. Turning the PC on or
// off takes a press of HOLD_MS; "off" asks Windows to shut down (the card does that, like the Smart Life app).
import { D, LOCALE, bridge, cfg, clockPeriod, fmtClock, h, haptic, online, pcSeenOff, t, toast, store } from '../main.js';
import { W } from '../registry.js';

const HOLD_MS = 1500, SWITCH_LIMIT_MS = 180_000, ASK_TIMEOUT_MS = 20_000;
const POLL_IDLE_MS = 30_000, POLL_LOCAL_MS = 5_000, POLL_SWITCHING_MS = 4_000, POLL_AGENT_MS = 10 * 60_000;
const OVERLAY_MS = 15_000, BOOT_LIMIT_MS = 180_000, NOCONN_SHOW_MS = 12_000;

const native = () => !!(bridge && bridge.pcPowerAsk && bridge.pcPowerReady);
let readyAt = 0, readyNow = false;
/** The app has the keys and the card (asked again at most every 5 s). */
export function pcPowerReady() {
  if (!native()) return false;
  if (Date.now() - readyAt > 5000) { readyAt = Date.now(); try { readyNow = !!bridge.pcPowerReady(); } catch (_) { readyNow = false; } }
  return readyNow;
}
/** The settings changed: the app fetches the keys and the card from the agent again. */
export function syncPcPower() {
  if (!native() || !bridge.pcPowerSync) return;
  try { bridge.pcPowerSync(); } catch (_) {}
  readyAt = 0;
  setTimeout(() => { readyAt = 0; render(); }, 3000);
}

// the last answer from Tuya, the switch under way, when the card was last seen off
let card = { at: 0, ok: false, on: null, online: true, error: '' };
// read on first use: this module loads while main.js (and its store) is still loading
let lastGood = null; // { on, at } kept for "Last known: ..."
let offSince = 0, loaded = false;
function load() { if (loaded) return; loaded = true; lastGood = store.get('pcp-last', null); offSince = +store.get('pcp-off-since', 0) || 0; }
let pending = null; // { action, at }
let askNow = false; // ask in the background at the next tick, still showing the last state
let touchOpened = false; // the PC-off screen was opened by a touch (not by a PC that started)
let onSince = 0, booted = false; // when the card was first seen on with Windows not connected yet
let asking = 0, askId = 0, askedAt = 0;
const users = new Set(); // render functions of the widgets and the PC-off screen
let timer = 0;

window.onPcPower = (json) => {
  let a; try { a = JSON.parse(json); } catch (_) { return; }
  if (!a || a.id !== asking) return;
  asking = 0;
  load();
  card = { at: Date.now(), ok: a.ok === true && a.online !== false, on: a.ok ? a.on === true : card.on, online: a.online !== false, error: a.error || '' };
  if (card.ok) {
    if (card.on === false && !offSince) { offSince = Date.now(); store.set('pcp-off-since', offSince); }
    if (card.on === true && offSince) { offSince = 0; store.set('pcp-off-since', 0); }
    if (card.on && !onSince && !agentUp()) onSince = pending?.action === 'on' ? pending.at : card.at;
    if (!card.on) onSince = 0;
    lastGood = { on: card.on, at: card.at }; store.set('pcp-last', lastGood);
  }
  render();
};

function ask() {
  if (!pcPowerReady()) return;
  if (asking && Date.now() - askedAt < ASK_TIMEOUT_MS) return;
  asking = ++askId; askedAt = Date.now();
  try { bridge.pcPowerAsk(asking, 'state'); } catch (_) { asking = 0; }
}

// the agent stopping to answer: the card is asked at once, and "Since" counts from then until the card says otherwise
let wasUp = false, downAt = 0, offTold = 0;
function agentUp() {
  const up = online === true;
  if (up) wasUp = true;
  else if (wasUp) { wasUp = false; downAt = Date.now(); askNow = true; }
  return up;
}

/** What the widget shows: { k, ... } with k one of unset, noapp, checking, on, off, stopping, starting, nc. */
export function pcPowerState() {
  load();
  if (!native()) return { k: 'noapp' };
  if (!cfg.pcPower?.configured || !pcPowerReady()) return { k: 'unset' };
  const now = Date.now();
  if (pending) {
    const age = now - pending.at, seen = card.at > pending.at + 2000 && card.ok;
    if (pending.action === 'off') {
      if (!agentUp() && seen && card.on === false) pending = null;
      else if (age > SWITCH_LIMIT_MS) { pending = null; toast(t('panel.pcp.slowOff'), 'err', '', 6); }
      else return { k: 'stopping' };
    } else {
      if (agentUp() || (seen && card.on === true)) pending = null;
      else if (age > SWITCH_LIMIT_MS) { pending = null; toast(t('panel.pcp.slowOn'), 'err', '', 6); }
      else return { k: 'starting' };
    }
  }
  if (agentUp()) {
    if (onSince) { onSince = 0; toast(t('panel.pcp.connected'), 'ok', '', 4); }
    if (offSince) { offSince = 0; store.set('pcp-off-since', 0); }
    return { k: 'on', upSec: D.state?.pc?.uptimeSec };
  }
  // nothing asked yet since the app started: the last state it knew, while the first answer comes
  if (!card.at) { if (!lastGood) return { k: 'checking' }; return lastGood.on ? { k: 'noconn', since: lastGood.at } : { k: 'off', since: offSince }; }
  if (!card.ok) return { k: 'nc', offline: card.online === false };
  // the card says on but Windows has not connected yet: started here, with the PC's own button or from Smart Life
  // up to BOOT_LIMIT_MS waiting for the system; after that it says no connection came (and the black screen rests)
  if (card.on) {
    const since = onSince || card.at;
    // a touch on the black screen that finds the PC on but not connected: straight to the notice (and back to black)
    // (that start counts as given up: it does not come back as "waiting" once the screen is black again)
    if (touchOpened && overlayShown()) { if (Date.now() - since < BOOT_LIMIT_MS) onSince = Date.now() - BOOT_LIMIT_MS; return { k: 'noconn', since }; }
    return Date.now() - since < BOOT_LIMIT_MS ? { k: 'booting', since } : { k: 'noconn', since };
  }
  // the PC that was connected is off: the panel goes black and back to Home (main.js), once for each time it goes
  if (downAt && card.at > downAt && offTold !== downAt) {
    offTold = downAt;
    const late = now - downAt > SWITCH_LIMIT_MS;
    setTimeout(() => pcSeenOff(late), 0);
  }
  return { k: 'off', since: offSince && downAt ? Math.min(offSince, downAt) : offSince || downAt };
}

function schedule() {
  clearInterval(timer); timer = 0;
  if (!users.size) return;
  timer = setInterval(() => {
    if (document.hidden) return;
    // Settings › PC power button › "Notice when the PC is turned on…" off: no regular asking, only during a switch
    // (an answer of 0 means "ask now": the PC just disconnected, or the PC-off screen opened)
    const watch = cfg.pcPower?.watch !== false;
    const every = pending ? POLL_SWITCHING_MS : agentUp() ? (watch ? POLL_AGENT_MS : Infinity) : watch ? (cfg.pcPower?.local ? POLL_LOCAL_MS : POLL_IDLE_MS) : Infinity;
    if (askNow || !card.at || Date.now() - card.at >= every) { askNow = false; ask(); }
    render();
  }, 1000);
  if (!card.at || Date.now() - card.at > POLL_SWITCHING_MS) ask();
}
function use(fn) { users.add(fn); if (users.size === 1) schedule(); fn(); return () => { users.delete(fn); if (!users.size) schedule(); }; }
function render() { for (const fn of users) { try { fn(); } catch (_) {} } }

async function send(action) {
  const id = ++askId;
  const prev = window.onPcPower;
  // the command's own answer: a one-off listener in front of the state one
  const done = new Promise((resolve) => {
    const timeout = setTimeout(() => { window.onPcPower = prev; resolve({ ok: false, error: 'no answer' }); }, ASK_TIMEOUT_MS);
    window.onPcPower = (json) => {
      let a; try { a = JSON.parse(json); } catch (_) { a = null; }
      if (a && a.id === id) { clearTimeout(timeout); window.onPcPower = prev; resolve(a); } else prev(json);
    };
  });
  try { bridge.pcPowerAsk(id, action); } catch (_) { window.onPcPower = prev; return; }
  const a = await done;
  if (a.ok) { pending = { action, at: Date.now() }; touchOpened = false; haptic(); ask(); }
  else toast(t('panel.pcp.failed', { error: a.error || '?' }), 'err', '', 5);
  render();
}

const POWER = '<svg class="pcp-ico" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><path d="M12 3v8"/><path d="M6.4 6.6a8 8 0 1 0 11.2 0"/></svg>';
const CLOUD_OFF = '<svg class="pcp-ico" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M3 3l18 18"/><path d="M8.5 6.3A6 6 0 0 1 17.7 10H18a4 4 0 0 1 2.4 7.2"/><path d="M17 18H7a5 5 0 0 1-1.6-9.7"/></svg>';
const R = 44, C = 2 * Math.PI * R;
const ringHtml = `<svg class="pcp-ring" viewBox="0 0 100 100"><circle class="pcp-track" cx="50" cy="50" r="${R}"/><circle class="pcp-arc" cx="50" cy="50" r="${R}" stroke-dasharray="${C} ${C}"/><circle class="pcp-hold" cx="50" cy="50" r="${R}" stroke-dasharray="${C} ${C}" stroke-dashoffset="${C}"/></svg>`;

const upText = (sec) => {
  const d = Math.floor(sec / 86400), hr = Math.floor((sec % 86400) / 3600), m = Math.floor((sec % 3600) / 60);
  return d ? t('time.dH', { d, h: hr }) : hr ? t('time.hMin', { h: hr, m }) : t('time.min', { m });
};
const timeOf = (ms) => {
  const d = new Date(ms), time = fmtClock(d.getHours(), d.getMinutes(), clockPeriod(d));
  return d.toDateString() === new Date().toDateString() ? time : `${d.toLocaleDateString(LOCALE, { weekday: 'short', day: 'numeric' })} ${time}`;
};

/** The round button with its texts; used by the widget and the PC-off screen. */
function powerControl(box, big) {
  const btn = h('button', 'pcp-btn');
  btn.type = 'button';
  btn.innerHTML = ringHtml + `<span class="pcp-icon"></span>`;
  const state = h('div', 'pcp-state'), sub = h('div', 'pcp-sub'), hint = h('div', 'pcp-hint');
  const txt = h('div', 'pcp-txt', state, sub, hint);
  box.append(btn, txt);
  const arc = btn.querySelector('.pcp-arc'), hold = btn.querySelector('.pcp-hold'), icon = btn.querySelector('.pcp-icon');
  let s = { k: 'checking' }, holding = 0, holdTimer = 0, shown = '';

  const action = () => (s.k === 'on' ? 'off' : s.k === 'off' ? 'on' : null);
  const stopHold = () => {
    clearTimeout(holdTimer); holdTimer = 0;
    if (!holding) return;
    holding = 0;
    hold.style.transition = 'stroke-dashoffset .25s ease';
    hold.style.strokeDashoffset = String(C);
    box.classList.remove('pcp-holding');
    shown = ''; paint();
  };
  btn.addEventListener('pointerdown', (e) => {
    e.stopPropagation();
    const act = action();
    if (!act) return;
    holding = Date.now();
    box.classList.add('pcp-holding');
    hold.style.transition = 'none';
    hold.style.strokeDashoffset = String(C);
    void hold.getBoundingClientRect();
    hold.style.transition = `stroke-dashoffset ${HOLD_MS}ms linear`;
    hold.style.strokeDashoffset = '0';
    shown = ''; paint();
    holdTimer = setTimeout(() => { holdTimer = 0; holding = 0; box.classList.remove('pcp-holding'); hold.style.transition = 'none'; hold.style.strokeDashoffset = String(C); send(act); }, HOLD_MS);
  });
  const release = () => {
    if (holding && Date.now() - holding < 350 && action()) toast(t(action() === 'off' ? 'panel.pcp.holdOff' : 'panel.pcp.holdOn'));
    stopHold();
  };
  btn.addEventListener('pointerup', release);
  btn.addEventListener('pointercancel', stopHold);
  btn.addEventListener('pointerleave', stopHold);
  btn.addEventListener('contextmenu', (e) => e.preventDefault());

  function paint() {
    s = pcPowerState();
    const k = holding ? 'hold' : s.k;
    const lines = (() => {
      switch (k) {
        case 'on': return [t('panel.pcp.on'), Number.isFinite(s.upSec) ? t('panel.pcp.upFor', { dur: upText(s.upSec) }) : '', t('panel.pcp.holdOff')];
        case 'booting': return [t('panel.pcp.on'), t('panel.pcp.waitSystem'), ''];
        case 'noconn': return [t('panel.pcp.on'), t('panel.pcp.noConn'), t('panel.pcp.noConnHint')];
        case 'off': return [t('panel.pcp.off'), s.since ? t('panel.pcp.offSince', { time: timeOf(s.since) }) : '', t('panel.pcp.holdOn')];
        case 'hold': return [t(s.k === 'on' ? 'panel.pcp.confirmOff' : 'panel.pcp.confirmOn'), t('panel.pcp.keepHolding'), t('panel.pcp.release')];
        case 'stopping': return [t('panel.pcp.stopping'), t('panel.pcp.closingWindows'), t('panel.pcp.waitCard')];
        case 'starting': return [t('panel.pcp.starting'), t('panel.pcp.bootSent'), t('panel.pcp.waitCard')];
        case 'nc': return [t('panel.pcp.nc'), s.offline ? t('panel.pcp.cardOffline')
          : cfg.pcPower?.local && card.error && !lastGood ? card.error
          : lastGood ? t('panel.pcp.lastKnown', { state: t(lastGood.on ? 'panel.pcp.on' : 'panel.pcp.off').toLowerCase(), time: timeOf(lastGood.at) }) : '', t('panel.pcp.retrying')];
        case 'unset': return [t('panel.pcp.unset'), t('panel.pcp.unsetHint'), ''];
        case 'noapp': return [t('panel.pcp.unset'), t('panel.pcp.noApp'), ''];
        default: return [t('panel.pcp.checking'), '', ''];
      }
    })();
    const key = k + '|' + lines.join('|');
    if (key === shown) return;
    shown = key;
    box.dataset.pcp = k;
    state.textContent = lines[0]; sub.textContent = lines[1]; hint.textContent = lines[2];
    hint.hidden = !lines[2];
    icon.innerHTML = k === 'nc' ? CLOUD_OFF : POWER;
    // the arc: full when on, a quarter that turns while switching, none when off
    arc.style.strokeDashoffset = String(k === 'on' || k === 'noconn' ? 0 : k === 'stopping' || k === 'starting' || k === 'booting' ? C * 0.72 : C);
    btn.disabled = !action() && k !== 'hold';
    btn.setAttribute('aria-label', lines[0] + (lines[2] ? '. ' + lines[2] : ''));
  }
  return { paint, stopHold };
}

W['pc-power'] = {
  needs: ['tick'],
  create(box, { o }) {
    box.classList.add('pcp');
    const body = h('div', 'pcp-body');
    box.append(h('div', 'w-title', o.title || t('panel.pcp.title'), h('span', 'w-sub', 'Smart Life')), body);
    const ctl = powerControl(body, false);
    const stop = use(ctl.paint);
    return { update: ctl.paint, destroy() { ctl.stopHold(); stop(); } };
  },
};

// ---------------------------------------------------------------- the PC-off screen
// Over the black layer that covers the panel while the PC is unreachable: a touch shows the power button with the
// card's state for OVERLAY_MS (each touch on it starts the time again), then it is black again. main.js decides when.
let noconnUntil = 0;
let overlay = null, overlayCtl = null, overlayUntil = 0, overlayTimer = 0, overlayStop = null;
/** Fork patch: while the panel is black for an unreachable PC, main.js keeps the card watched (every 30 s) so a PC
 * started with its own button or from Smart Life shows up; it opens the screen by itself then. */
let watchStop = null;
export function watchPcPower(on) {
  if (on && !watchStop) watchStop = use(() => { pcPowerState(); });
  else if (!on && watchStop) { watchStop(); watchStop = null; }
}
export const pcPowerBooting = () => pcPowerState().k === 'booting';
export const pcOverlayOpen = () => !!overlay && !overlay.hidden;
export function bumpPcOverlay() { overlayUntil = Date.now() + OVERLAY_MS; }
const overlayShown = () => !!overlay && !overlay.hidden;
/** [byTouch]: a touch on the black screen opened it (main.js); otherwise a PC that started did. */
export function openPcOverlay(byTouch = false) {
  touchOpened = byTouch;
  if (!overlay) {
    overlay = h('div', 'pcp-overlay');
    overlay.id = 'pcpOverlay';
    const inner = h('div', 'pcp pcp-big');
    const left = h('div', 'pcp-left');
    overlay.append(inner, left);
    overlayCtl = powerControl(inner, true);
    overlay.addEventListener('pointerdown', bumpPcOverlay, true);
    document.body.append(overlay);
  }
  overlay.hidden = false;
  noconnUntil = 0;
  if (Date.now() - card.at > POLL_SWITCHING_MS) askNow = true; // asked again in the background; the last state stays on screen
  bumpPcOverlay();
  overlayStop?.();
  overlayStop = use(() => {
    overlayCtl.paint();
    const left = Math.max(0, Math.ceil((overlayUntil - Date.now()) / 1000));
    const waiting = ['starting', 'stopping', 'booting', 'noconn'].includes(pcPowerState().k);
    overlay.querySelector('.pcp-left').textContent = waiting ? '' : t('panel.pcp.hides', { s: left });
  });
  clearInterval(overlayTimer);
  overlayTimer = setInterval(() => {
    const s = pcPowerState().k;
    // a switch under way keeps it up; the PC answering again closes it (the pages come back by themselves)
    if (s === 'starting' || s === 'stopping' || s === 'booting') { bumpPcOverlay(); noconnUntil = 0; }
    // the 3 minutes ran out: the notice stays NOCONN_SHOW_MS, then the screen goes black again (it rests)
    if (s === 'noconn') { if (!noconnUntil) noconnUntil = Date.now() + NOCONN_SHOW_MS; overlayUntil = noconnUntil; }
    if (agentUp() && s !== 'stopping') closePcOverlay();
    else if (Date.now() > overlayUntil && !overlay.querySelector('.pcp-holding')) closePcOverlay();
  }, 500);
}
export function closePcOverlay() {
  if (!overlay) return;
  clearInterval(overlayTimer); overlayTimer = 0;
  overlayCtl?.stopHold();
  overlayStop?.(); overlayStop = null;
  overlay.hidden = true;
}
