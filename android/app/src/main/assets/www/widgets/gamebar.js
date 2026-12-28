import { ago, api, h, haptic, icon, t, toast } from '../main.js';
import { W } from '../registry.js';
import { deckCommand, deckState } from './controls.js';
import { every } from './helpers.js';

// ---------------------------------------------------------------- Game Bar (fork patch)
// Record the screen, take a screenshot and save the last 30 seconds with the Xbox Game Bar's own shortcuts, pressed on
// the PC by the agent (GameBar.cs), and mute the default microphone through the Control Deck. The Game Bar tells no
// other program whether it is recording: the agent reads that from its captures folder (a video that keeps growing),
// and a tap on Record counts as recording until the folder says otherwise or Stop is tapped.

const pad = (n) => String(n).padStart(2, '0');
const clock = (ms) => {
  const s = Math.max(0, Math.floor(ms / 1000)), hh = Math.floor(s / 3600);
  return (hh ? hh + ':' + pad(Math.floor(s / 60) % 60) : pad(Math.floor(s / 60))) + ':' + pad(s % 60);
};
const svg = (paths) => {
  const tpl = document.createElement('template');
  tpl.innerHTML = `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true" class="ico">${paths}</svg>`;
  return tpl.content.firstElementChild;
};
const BACK = '<path d="M3 12a9 9 0 1 0 3-6.7L3 8"/><path d="M3 3v5h5"/><path d="M12 7v5l3 2"/>';
/** A recording the folder stopped showing for this long has ended (stopped on the PC, or the game closed). */
const GONE_MS = 9000;
/** After Stop the folder still says "recording" for some seconds: the video was written until just now. A recording that
 *  began before the tap is not shown for this long; past it, the Game Bar never stopped, and it is shown again. */
const STOPPING_MS = 15_000;
/** When Stop was last tapped. The PC has one Game Bar, and a widget is made anew when its page is shown again. */
let stoppedAt = 0;

W.gamebar = {
  needs: ['tick'],
  create(box, { page, w, o }) {
    const key = encodeURIComponent(`${page.id}/${w.id}`);
    const showMic = o.mic !== false;
    let data = null, problem = '', since = 0, local = false, seenAt = 0, mic = null, micBusy = false, flash = {}, lastKey = '';

    const sub = h('span', 'gb-sub');
    const live = h('span', 'gb-live');
    const label = h('span', 'gb-label');
    const top = h('div', 'gb-top', live, label, sub);
    const ring = h('span', 'gb-dot', h('i'));
    const recMain = h('b'), recSub = h('span');
    const rec = h('button', 'gb-b gb-rec', ring, h('span', 'gb-t', recMain, recSub));
    const shotCap = h('span'), clipCap = h('span'), micCap = h('span'), micGlyph = h('span', 'gb-glyph');
    const shot = h('button', 'gb-b', icon('camera'), shotCap);
    const clip = h('button', 'gb-b', svg(BACK), clipCap);
    const micBtn = h('button', 'gb-b gb-mic', micGlyph, micCap);
    for (const b of [rec, shot, clip, micBtn]) b.type = 'button';
    const row = h('div', 'gb-row' + (showMic ? '' : ' no-mic'), rec, shot, clip, ...(showMic ? [micBtn] : []));
    const empty = h('div', 'empty');
    box.classList.add('w-gamebar');
    box.append(top, row, empty);

    const load = () => api('/gamebar?widget=' + key, 'GET', 6000).then((r) => {
      data = r; problem = '';
      const now = Date.now(), run = r.recording;
      // when it began on this phone's clock, which may differ from the PC's; a slower answer doesn't move the timer
      const began = !run ? 0 : typeof run.elapsed === 'number' ? now - run.elapsed : run.since;
      const stopping = run && began < stoppedAt && now - stoppedAt < STOPPING_MS;
      if (run && !stopping) { if (!since || Math.abs(began - since) > 1500) since = began; seenAt = now; local = false; }
      else if (since && !local && now - seenAt > GONE_MS) since = 0;
      return true;
    }, (e) => { problem = e?.status === 404 ? 'panel.gb.notHere' : 'w.unavailable'; return false; });
    const loadMic = () => showMic && !micBusy ? deckState().then((d) => {
      const m = d.audio?.available ? (d.audio.devices || []).find((x) => x.direction === 'input' && x.default) : null;
      mic = m && m.canControl !== false && typeof m.muted === 'boolean' ? m : null;
    }, () => { mic = null; return false; }) : null;

    const press = async (action) => {
      try { await api(`/gamebar/${action}?widget=${key}`, 'POST', 8000); return true; }
      catch (e) {
        toast(t(e?.status === 403 ? 'panel.gb.notAllowed' : e?.status === 404 ? 'panel.gb.notHere' : 'panel.gb.failed'), 'err');
        return false;
      }
    };
    // a screenshot or a clip: "Saved!" once a newer capture shows up in the folder, "Sent" if none does in 4 s
    const capture = async (action) => {
      haptic();
      const before = data?.last?.at || 0;
      if (!(await press(action))) return;
      flash[action] = { text: 'panel.gb.sent', until: Date.now() + 4000, ok: false };
      render();
      for (const wait of [1200, 1500, 1500]) {
        await new Promise((r) => setTimeout(r, wait));
        await load();
        if ((data?.last?.at || 0) > before) { flash[action] = { text: 'panel.gb.saved', until: Date.now() + 2500, ok: true }; break; }
      }
      render();
    };

    rec.addEventListener('click', async () => {
      haptic();
      const wasOn = !!since;
      if (!(await press('record'))) return;
      if (wasOn) { since = 0; local = false; stoppedAt = Date.now(); } else { since = Date.now(); local = true; seenAt = Date.now(); }
      lastKey = ''; render();
      setTimeout(() => load().then(render), 2500);
    });
    shot.addEventListener('click', () => capture('screenshot'));
    clip.addEventListener('click', () => capture('clip'));
    micBtn.addEventListener('click', async () => {
      if (!mic || micBusy) return;
      haptic();
      micBusy = true;
      const want = !mic.muted;
      try { await deckCommand('device', { id: mic.id, muted: want }); mic = { ...mic, muted: want }; }
      catch (e) { toast(e?.message || t('w.unavailable'), 'err'); }
      finally { micBusy = false; lastKey = ''; render(); }
    });

    function render() {
      const now = Date.now();
      for (const k of Object.keys(flash)) if (flash[k].until < now) delete flash[k];
      const why = problem || (!data ? 'w.loading' : !data.supported ? 'panel.gb.windowsOnly' : '');
      const recording = !!since;
      const k = JSON.stringify([why, recording, recording ? clock(now - since) : '', data?.last?.at && !recording ? ago(data.last.at) : '',
        data?.allowed, flash, mic?.muted, !!mic, t('panel.gb.title')]);
      if (k === lastKey) return;
      lastKey = k;
      top.hidden = row.hidden = !!why;
      empty.hidden = !why;
      if (why) { empty.textContent = t(why); return; }
      box.classList.toggle('gb-recording', recording);
      live.hidden = !recording;
      label.textContent = recording ? t('panel.gb.recording') : (o.title || t('panel.gb.title'));
      sub.textContent = recording ? t('panel.gb.savedIn')
        : data.last ? t('panel.gb.last', { when: ago(data.last.at) }) : t('panel.gb.none');
      rec.classList.toggle('on', recording);
      recMain.textContent = recording ? clock(now - since) : t('panel.gb.record');
      recSub.textContent = recording ? t('panel.gb.stop') : t('panel.gb.screen');
      rec.setAttribute('aria-label', recording ? t('panel.gb.stop') : t('panel.gb.record'));
      for (const [b, cap, action, text] of [[shot, shotCap, 'screenshot', 'panel.gb.screenshot'], [clip, clipCap, 'clip', 'panel.gb.clip']]) {
        const f = flash[action];
        b.classList.toggle('flash', !!f?.ok);
        cap.textContent = t(f ? f.text : text);
      }
      for (const b of [rec, shot, clip]) b.disabled = data.allowed === false;
      micBtn.disabled = !mic;
      micBtn.classList.toggle('muted', !!mic?.muted);
      micGlyph.replaceChildren(icon(mic?.muted ? 'mic-off' : 'mic'));
      micCap.textContent = t(!mic ? 'panel.gb.mic' : mic.muted ? 'panel.gb.muted' : 'panel.gb.mic');
      micBtn.setAttribute('aria-pressed', String(!!mic?.muted));
    }

    const tick = every(3000, async () => { const ok = await load(); render(); return ok; }, 5000);
    const micTick = every(5000, async () => { const ok = await loadMic(); render(); return ok; }, 10_000);
    render();
    return { update: () => { tick(); micTick(); render(); } };
  },
};
