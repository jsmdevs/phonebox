'use strict';
// Fork patch: the settings of the remote controls (air conditioner, room sensor, Philips Hue). A classic script that the
// agent's settings page loads after its own, so it shares cfg, h, t, $, toast, changed and save with it.
{
  const post = async (path, body) => {
    const r = await fetch(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body || {}) });
    return { ok: r.ok, ...(await r.json().catch(() => ({}))) };
  };
  const errorOf = (j, prefix = '') => {
    const key = 'panel.rem.err.' + prefix + j.code, text = j.code ? t(key) : '';
    return text && text !== key ? text : j.error || t('s.battery.tuya.failed');
  };
  const codeId = (c) => (c.temp != null ? `${c.mode}-${c.temp}` : c.mode);
  const codeName = (c) => t('panel.ac.mode.' + c.mode) + (c.temp != null ? ` ${c.temp}°` : '');
  const dirty = () => JSON.stringify(cfg) !== saved;
  let remotes = [], sensors = [], irRemotes = [], learning = false;

  // ---------------------------------------------------------------- air conditioner
  const acState = (text) => { $('acState').textContent = text; };
  function renderAircon() {
    const ac = cfg.aircon ??= {};
    ac.codes ??= [];
    const list = ac.host && !remotes.some((d) => d.mac === ac.mac) ? [{ host: ac.host, mac: ac.mac, name: '' }, ...remotes] : remotes;
    $('acSel').replaceChildren(h('option', { value: '' }, t('s.ac.pick')),
      ...list.map((d) => h('option', { value: d.host, selected: d.host === ac.host }, `BroadLink ${d.host}${d.locked ? ' · ' + t('s.ac.locked') : ''}`)));
    const tcl = ac.protocol === 'tcl112', tuya = ac.provider === 'tuya';
    $('acVia').value = tuya ? 'tuya' : 'broadlink';
    $('acProto').value = tcl ? 'tcl112' : '';
    // through Smart Life: power, mode, temperature and fan in its cloud; the TCL signal adds eco and the louvres
    const other = $('acProto').options[0]; // its data-i18n too, or the page's next translation pass puts the old text back
    other.dataset.i18n = tuya ? 's.ac.protoBasic' : 's.ac.protoLearn';
    other.textContent = t(other.dataset.i18n);
    $('acSel').closest('.field').hidden = $('acFind').hidden = tuya;
    $('acIr').closest('.field').hidden = $('acIrLoad').hidden = !tuya;
    const cur = ac.device && ac.remote ? `${ac.device}/${ac.remote}` : '';
    const irs = !cur || irRemotes.some((r) => `${r.device}/${r.remote}` === cur) ? irRemotes : [{ device: ac.device, remote: ac.remote, name: ac.name || ac.remote, deviceName: '' }, ...irRemotes];
    $('acIr').replaceChildren(h('option', { value: '' }, t('s.ac.irPick')),
      ...irs.map((r) => h('option', { value: `${r.device}/${r.remote}`, selected: `${r.device}/${r.remote}` === cur }, r.deviceName ? `${r.name} · ${r.deviceName}` : r.name)));
    $('acMode').closest('.field').hidden = $('acLearn').hidden = $('acCodes').hidden = tcl || tuya;
    $('acLearn').disabled = learning || !ac.host;
    for (const id of ['acFrom', 'acTo']) $(id).closest('.field').hidden = tcl || tuya || !['cool', 'heat'].includes($('acMode').value);
    const order = ['off', 'cool', 'heat', 'dry', 'fan', 'auto'];
    const codes = [...ac.codes].sort((a, b) => order.indexOf(a.mode) - order.indexOf(b.mode) || (a.temp ?? 0) - (b.temp ?? 0));
    $('acCodes').replaceChildren(...codes.map((c) => h('span', { class: 'row', style: 'gap:4px;display:inline-flex' },
      h('button', { class: 'btn sm', type: 'button', title: t('s.ac.test'), onclick: () => testCode(c) }, codeName(c)),
      h('button', { class: 'btn sm', type: 'button', 'aria-label': t('s.ac.remove', { name: codeName(c) }), onclick: () => {
        ac.codes = ac.codes.filter((x) => codeId(x) !== codeId(c)); renderAircon(); changed();
      } }, '×'))));
  }
  async function testCode(c) {
    if (dirty()) { toast(t('s.js.saveThenTest'), true); return; }
    const j = await post('/api/aircon/send?id=' + encodeURIComponent(codeId(c)));
    toast(j.ok ? t('s.ac.sent', { name: codeName(c) }) : errorOf(j), !j.ok);
  }
  $('acSel').onchange = (e) => {
    const d = remotes.find((x) => x.host === e.target.value);
    cfg.aircon.host = e.target.value || null;
    if (d || !e.target.value) cfg.aircon.mac = d?.mac || null;
    renderAircon(); changed();
  };
  $('acFind').onclick = async () => {
    acState(t('s.ac.finding'));
    const j = await post('/api/aircon/find').catch(() => ({}));
    remotes = j.devices || [];
    if (remotes.length === 1 && !cfg.aircon.host) { cfg.aircon.host = remotes[0].host; cfg.aircon.mac = remotes[0].mac; changed(); }
    renderAircon();
    acState(!remotes.length ? t('s.ac.noneFound') : remotes.some((d) => d.locked) ? t('panel.rem.err.locked') : t('s.ac.found', { n: remotes.length }));
  };
  $('acProto').onchange = (e) => { cfg.aircon.protocol = e.target.value || null; renderAircon(); changed(); };
  $('acVia').onchange = (e) => { cfg.aircon.provider = e.target.value; acState(''); renderAircon(); changed(); };
  $('acIr').onchange = (e) => {
    const [device, remote] = e.target.value ? e.target.value.split('/') : [null, null];
    Object.assign(cfg.aircon, { device, remote, name: irRemotes.find((r) => r.device === device && r.remote === remote)?.name || null });
    renderAircon(); changed();
  };
  $('acIrLoad').onclick = async () => {
    acState(t('s.battery.tuya.loading'));
    const j = await post('/api/tuya/irremotes', cfg.tuya).catch(() => ({ error: t('s.battery.tuya.failed') }));
    irRemotes = (j.remotes || []).filter((r) => r.aircon);
    if (irRemotes.length === 1 && !cfg.aircon.remote) { Object.assign(cfg.aircon, { device: irRemotes[0].device, remote: irRemotes[0].remote, name: irRemotes[0].name }); changed(); }
    renderAircon();
    acState(j.error || t(irRemotes.length ? 's.ac.irFound' : 's.ac.irNone', { n: irRemotes.length }));
  };
  $('acMode').onchange = renderAircon;
  // Learns a run of temperatures one press after another: the remote is left one degree below, and each "+" is the next one.
  $('acLearn').onclick = async () => {
    const mode = $('acMode').value, withTemp = ['cool', 'heat'].includes(mode);
    const from = +$('acFrom').value, to = Math.max(from, +$('acTo').value);
    if (withTemp && !(from >= 10 && to <= 35)) { toast(t('s.ac.badTemp'), true); return; }
    const todo = withTemp ? Array.from({ length: to - from + 1 }, (_, i) => ({ mode, temp: from + i })) : [{ mode }];
    learning = true; renderAircon();
    let done = 0, stopped = '';
    try {
      for (const c of todo) {
        acState(t(withTemp ? (done ? 's.ac.pressNext' : 's.ac.pressTemp') : mode === 'off' ? 's.ac.pressOff' : 's.ac.pressMode',
          { name: codeName(c), before: (c.temp ?? 0) - 1, left: todo.length - done }));
        const j = await post('/api/aircon/learn', { host: cfg.aircon.host, mac: cfg.aircon.mac });
        if (!j.ok) { stopped = errorOf(j); break; }
        cfg.aircon.codes = [...cfg.aircon.codes.filter((x) => codeId(x) !== codeId(c)), { mode: c.mode, temp: c.temp ?? null, data: j.data }];
        done++; renderAircon(); changed();
      }
    } catch (_) { stopped = t('s.battery.tuya.failed'); }
    learning = false;
    const ok = done && await save();
    renderAircon();
    acState([stopped, ok ? t('s.ac.learned', { n: done }) : ''].filter(Boolean).join(' · '));
  };

  // ---------------------------------------------------------------- room sensor
  function renderRoom() {
    const room = cfg.roomSensor ??= {};
    const cur = room.device || '';
    const list = !cur || sensors.some((d) => d.id === cur) ? sensors : [{ id: cur, name: room.name || cur, online: true }, ...sensors];
    $('roomSel').replaceChildren(h('option', { value: '' }, t('s.room.pick')),
      ...list.map((d) => h('option', { value: d.id, selected: d.id === cur }, d.online ? d.name : t('s.room.asleep', { name: d.name }))));
  }
  $('roomSel').onchange = (e) => {
    cfg.roomSensor.device = e.target.value || null;
    cfg.roomSensor.name = sensors.find((d) => d.id === e.target.value)?.name || null;
    changed();
  };
  $('roomLoad').onclick = async () => {
    $('roomState').textContent = t('s.battery.tuya.loading');
    const j = await post('/api/tuya/sensors', cfg.tuya).catch(() => ({ error: t('s.battery.tuya.failed') }));
    sensors = j.devices || [];
    renderRoom();
    $('roomState').textContent = j.error || t(sensors.length ? 's.room.found' : 's.room.none', { n: sensors.length });
  };

  // ---------------------------------------------------------------- Philips Hue
  function renderHue() {
    const hue = cfg.hue ??= {};
    if (document.activeElement !== $('hueWidgetHost')) $('hueWidgetHost').value = hue.host || $('hueWidgetHost').value;
    $('hueLink').textContent = t(hue.bridgeId ? 's.hue.relink' : 's.hue.link');
    if (!$('hueWidgetState').textContent) $('hueWidgetState').textContent = hue.bridgeId ? t('s.hue.linked') : '';
  }
  $('hueFind').onclick = async () => {
    $('hueWidgetState').textContent = t('s.ac.finding');
    const j = await post('/api/hue/find').catch(() => ({}));
    if (j.bridges?.length) $('hueWidgetHost').value = j.bridges[0].host;
    $('hueWidgetState').textContent = j.bridges?.length ? t('s.hue.found', { name: j.bridges[0].name }) : t('s.hue.noneFound');
  };
  $('hueLink').onclick = async () => {
    const host = $('hueWidgetHost').value.trim();
    $('hueLink').disabled = true;
    const until = Date.now() + 60_000;
    try {
      for (;;) {
        const j = await post('/api/hue/link', { host });
        if (j.ok) {
          cfg.hue = j.hue; changed();
          $('hueWidgetState').textContent = await save() ? t('s.hue.linked') : t('s.couldNotSave');
          break;
        }
        if (j.code !== 'press' || Date.now() > until) { $('hueWidgetState').textContent = j.code === 'press' ? t('s.hue.timeout') : errorOf(j, 'hue_'); break; }
        $('hueWidgetState').textContent = t('s.hue.forkPress');
        await new Promise((r) => setTimeout(r, 2000));
      }
    } catch (_) { $('hueWidgetState').textContent = t('s.battery.tuya.failed'); }
    $('hueLink').disabled = false;
  };

  // ---------------------------------------------------------------- Devices on your network (Tuya local keys)
  function renderTuyaLan() {
    const list = (cfg.tuyaLan ??= {}).devices ??= [];
    if (document.activeElement?.matches('#tlanList input')) return; // not while typing in it
    const field = (d, key, label, extra) => h('input', { value: d[key] || '', 'aria-label': t(label), placeholder: t(label), spellcheck: 'false', autocomplete: 'off', style: 'flex:1 1 150px;min-width:0',
      oninput: (e) => { d[key] = e.target.value.trim() || null; renderPcPower(); changed(); }, ...extra });
    $('tlanList').replaceChildren(...list.map((d) => h('div', { class: 'row', style: 'gap:8px;margin:0 0 8px;flex-wrap:wrap' },
      field(d, 'name', 's.tlan.name', { type: 'text', oninput: (e) => { d.name = e.target.value; renderPcPower(); changed(); } }),
      field(d, 'id', 's.tlan.id', { type: 'text' }),
      field(d, 'key', 's.tlan.key', { type: 'password', autocomplete: 'new-password', maxlength: '16' }),
      h('button', { class: 'btn sm danger', type: 'button', onclick: () => { cfg.tuyaLan.devices = cfg.tuyaLan.devices.filter((x) => x !== d); renderTuyaLan(); renderPcPower(); changed(); } }, t('s.js.remove')))));
  }
  $('tlanAdd').onclick = () => {
    cfg.tuyaLan.devices.push({ id: null, name: null, key: null });
    renderTuyaLan(); changed();
    $('tlanList').lastElementChild?.querySelector('input')?.focus();
  };

  globalThis.renderRemotes = () => { renderTuyaLan(); renderAircon(); renderRoom(); renderHue(); };
  if (cfg) globalThis.renderRemotes();
}
