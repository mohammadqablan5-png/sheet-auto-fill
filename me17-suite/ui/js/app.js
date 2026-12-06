{
'use strict';
const $ = s => document.querySelector(s);
const $$ = s => Array.from(document.querySelectorAll(s));
const esc = v => String(v ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const hex = (n, w = 6) => '0x' + Number(n).toString(16).toUpperCase().padStart(w, '0');
const nf = n => Number(n ?? 0).toLocaleString('en-US');
const fmtBytes = n => n == null ? '—' : n >= 1048576 ? (n / 1048576).toFixed(2) + ' MiB' : n >= 1024 ? (n / 1024).toFixed(1) + ' KiB' : nf(n) + ' B';
const fmtTime = s => { s = Math.max(0, Math.round(s || 0)); return Math.floor(s / 60) + ':' + String(s % 60).padStart(2, '0'); };
const badgeCls = s => ({ 'VERIFIED': 'v', 'INFERRED': 'i', 'TEST REQUIRED': 't' }[s] || 'u');
const badge = s => `<span class="badge ${badgeCls(s)}">${esc(s || 'UNKNOWN')}</span>`;

let S = null;            // last state from the host
let profile = null;      // profile + memory map
let hexOffset = 0;
let diffRanges = [];
let logFilter = 'all';
const LOG_MAX = 3000;

/* ------------------------------------------------------------------ boot */
Bridge.on('state', s => render(s));
Bridge.on('log', batch => appendLog(batch));
Bridge.on('fault', f => toast(`Bus fault: ${f.state} — ${f.message}`, 'err'));
Bridge.on('hostLost', () => toast('Connection to the ME17 Suite engine was lost.', 'err'));

Bridge.ready.then(async () => {
  if (Bridge.kind === 'preview') document.body.insertAdjacentHTML('beforeend', '<div class="preview-banner">PREVIEW — layout with sample data, no engine attached</div>');
  try {
    const devs = await Bridge.call('listDevices');
    $('#deviceSelect').innerHTML = devs.map(d =>
      `<option value="${esc(d.id)}">${esc(d.name)}${d.preferred ? ' ★' : ''}${d.tested ? '' : ' (untested)'}</option>`).join('');
    profile = await Bridge.call('profile');
    render(await Bridge.call('getState'));
  } catch (e) { toast(e.message, 'err'); }
}).catch(() => toast('Cannot reach the ME17 Suite engine.', 'err'));

/* ------------------------------------------------------------------ render */
function render(s) {
  S = s;
  // header route
  const conn = s.connection, open = s.device?.open;
  $('#routeAdapter').textContent = s.device?.name ? s.device.name.replace(/\s*\(.*\)$/, '') : 'not connected';
  $('#routeBus').textContent = `${s.bus.bitrate / 1000} kbit/s · ${s.bus.state === '—' ? '11-bit' : s.bus.state}`;
  $('#routeEcu').textContent = conn ? (conn.passive ? 'listening' : conn.ecuResponding ? `online · ${conn.responseMs?.toFixed(0)} ms` : 'no answer') : 'ME17.9.11.1';
  setNode('#nodeAdapter', open ? 'on' : '');
  setNode('#nodeBus', !open ? '' : ['BusOff', 'ErrorPassive'].includes(s.bus.state) ? 'bad' : 'on');
  setNode('#nodeEcu', !conn ? '' : conn.passive ? 'listen' : conn.ecuResponding ? 'on' : 'warn');
  ['#wire1', '#wire2'].forEach((w, i) => {
    $(w).classList.toggle('on', i === 0 ? !!open : !!conn?.ecuResponding);
    $(w).classList.toggle('busy', !!s.busy);
  });
  $('#ecuTitle').textContent = `${s.ecu.name} · ${s.ecu.mcu.value || 'MCU unknown'}`;

  // buttons
  for (const [op, st] of Object.entries(s.buttons)) {
    $$(`[data-op="${op}"]`).forEach(b => {
      b.disabled = !st.enabled;
      b.title = st.enabled ? '' : (st.reason || 'Not available');
      let lock = b.querySelector('.lock');
      if (b.classList.contains('tile')) {
        if (!st.enabled && !lock) b.insertAdjacentHTML('beforeend', '<svg class="lock"><use href="#i-lock"/></svg>');
        if (st.enabled && lock) lock.remove();
      }
      b.classList.toggle('running', s.busy && opLabel(op) === s.busy);
    });
  }
  $('#btnCancel').disabled = !s.busy;
  $('#passive').disabled = !!conn;
  $('#deviceSelect').disabled = !!conn;

  renderPassport(s);
  renderLink(s);
  renderStage(s);
  renderIdentity(s.identity);
  renderDtc(s.dtc);
  renderImageInfo(s);
  renderGates(s.gates);
  renderCapture(s.analysis);
  $('#evSummary').textContent = `${s.evidence.findings} findings from ${s.evidence.captures} imported capture(s)${s.evidence.conflicts ? ` — ${s.evidence.conflicts} conflicting` : ''}.`;
}

function setNode(sel, cls) { const n = $(sel); n.className = 'node' + (cls ? ' ' + cls : ''); }
function opLabel(op) {
  return { connect: 'CONNECT', identify: 'IDENTIFY', readDtc: 'READ DTC', clearDtc: 'CLEAR DTC', readFlash: 'READ FLASH', readDflash: 'READ DFLASH',
    writeFlash: 'WRITE FLASH', writeDflash: 'WRITE DFLASH', verify: 'VERIFY', importLog: 'IMPORT LOG' }[op];
}

function renderPassport(s) {
  const e = s.ecu;
  const idf = n => s.identity?.fields?.find(f => f.name === n && f.origin === 'ECU');
  const rows = [
    ['ECU', `${e.manufacturer.value || ''} ${e.family.value || ''}`.trim(), e.family.status, 'PROFILE'],
    ['Microcontroller', e.mcu.value, e.mcu.status, 'PROFILE'],
    ['PFLASH', e.pflash.value ? `${nf(parseInt(e.pflash.value))} B <small>${esc(e.pflash.value)}</small>` : null, e.pflash.status, 'PROFILE', true],
    ['DFLASH', e.dflash.value ? `${nf(parseInt(e.dflash.value))} B <small>${esc(e.dflash.value)}</small>` : null, e.dflash.status, 'PROFILE', true],
  ];
  for (const n of ['Serial Number', 'Hardware Number', 'Software Number']) {
    const f = idf(n);
    rows.push([n, f ? f.value : '—', f ? f.status : 'UNKNOWN', f ? 'ECU' : '—']);
  }
  $('#passport').innerHTML = rows.map(([k, v, st, o, html]) => `<div class="row"><dt>${esc(k)}</dt>
    <span>${o !== '—' ? `<span class="origin ${o === 'ECU' ? 'ecu' : ''}">${o}</span> ` : ''}${badge(st)}</span>
    <dd>${html ? (v || '—') : esc(v || '—')}</dd></div>`).join('');
  $('#chanKwp .ids').textContent = `${e.kwp.tx} → ${e.kwp.rx}`;
  $('#chanCcp .ids').textContent = `${e.ccp.tx} → ${e.ccp.rx}`;
  $('[data-k=kwp]').outerHTML = `<span data-k="kwp">${badge(e.kwp.status)}</span>`;
  $('[data-k=ccp]').outerHTML = `<span data-k="ccp">${badge(e.ccp.status)}</span>`;
  $('#chanKwp .led').className = 'led' + (s.protocol === 'KWP2000' ? (s.busy ? ' blink' : ' on') : '');
  $('#chanCcp .led').className = 'led' + (s.protocol === 'CCP' ? (s.busy ? ' blink' : ' on') : '');
}

function renderLink(s) {
  $('#kvProto').textContent = s.protocol;
  $('#kvBitrate').textContent = `${nf(s.bus.bitrate)} (${s.bus.bitrateStatus})`;
  $('#kvBus').textContent = s.bus.state;
  $('#kvFrames').textContent = `${nf(s.bus.framesRx)} / ${nf(s.bus.framesTx)}`;
  $('#kvBatt').textContent = s.connection?.batteryVolts != null ? s.connection.batteryVolts.toFixed(2) + ' V' : '—';
  $('#kvResp').textContent = s.connection?.responseMs != null ? s.connection.responseMs.toFixed(1) + ' ms' : '—';
  $('#kvKey').textContent = s.activeKeyProvider || 'none installed';
  renderKeys(s);
}

function renderKeys(s) {
  const sel = $('#keySelect'), list = s.keyProviders || [];
  const sig = JSON.stringify([list, s.activeKeyProvider]);
  if (sel.dataset.sig === sig) return;
  sel.dataset.sig = sig;
  sel.innerHTML = list.length
    ? list.map(k => `<option value="${esc(k.name)}"${k.name === s.activeKeyProvider ? ' selected' : ''}>${esc(k.name)}${k.simulatorOnly && !/simulator/i.test(k.name) ? ' — simulator only' : ''}</option>`).join('')
    : '<option value="">none installed</option>';
  sel.disabled = list.length < 2;
  $('#keyNote').textContent = list.length ? '' : 'Place the authorised provider DLL in the plugins folder and restart.';
}
$('#keySelect').onchange = async e => { try { await Bridge.call('selectKeyProvider', { name: e.target.value }); } catch (x) { toast(x.message, 'err'); } };

let lastRun = null;   // figures of the last finished operation stay visible until the next one starts
function renderStage(s) {
  let p = s.progress;
  if (s.busy) {
    if (p) lastRun = { op: s.busy, p };
    $('#opName').textContent = s.busy;
    $('#opStage').textContent = p ? `${p.stage} — ${p.percent.toFixed(1)} %` : 'Working…';
  } else {
    if (!p && lastRun) p = lastRun.p;
    $('#opName').textContent = s.connection ? (s.connection.passive ? 'Monitoring' : 'Ready') : 'Ready';
    $('#opStage').textContent = (s.connection ? s.connection.message : 'Select an interface and connect. Use the Simulator to try every function safely.')
      + (lastRun ? ` · last: ${lastRun.op} ${lastRun.p.percent.toFixed(0)} %` : '');
  }
  $('#mPct').textContent = p ? p.percent.toFixed(1) + ' %' : s.busy ? '…' : '0 %';
  $('#mDone').textContent = p ? fmtBytes(p.done) : '0 B';
  $('#mLeft').textContent = p ? fmtBytes(p.remaining) : '—';
  $('#mSpeed').textContent = p && p.bytesPerSecond ? fmtBytes(p.bytesPerSecond) + '/s' : '—';
  $('#mTime').textContent = p ? fmtTime(p.elapsed) : '0:00';
  drawBand(s);
}

/* ---------- memory band: sectors at true scale, painted with per-byte provenance ---------- */
function drawBand(s) {
  const img = s.image;
  const regionName = img?.region || (s.busy === 'READ DFLASH' ? 'DFLASH' : 'PFLASH');
  const region = profile?.memoryMap?.regions?.find(r => r.name === regionName);
  const size = parseInt(region?.size || (regionName === 'DFLASH' ? '0x4000' : '0x100000'));
  const sectors = region?.sectors?.length ? region.sectors.map(x => ({ off: parseInt(x.offset), size: parseInt(x.size), label: x.label }))
                                         : [{ off: 0, size, label: regionName }];
  $('#bandRegion').textContent = regionName;
  $('#bandMeta').textContent = `${fmtBytes(size)} · ${region?.physicalStart || '?'} physical (${region?.status || 'UNKNOWN'}) · ${sectors.length} sectors at true scale`
    + (img ? ` · coverage ${img.coverage.toFixed(2)} %${img.fromReference ? `, ${nf(img.fromReference)} B from reference` : ''}${img.missing ? `, ${nf(img.missing)} B missing` : ''}` : '');
  const band = $('#memband');
  const key = regionName + sectors.length;
  if (band.dataset.key !== key) {
    band.dataset.key = key;
    band.innerHTML = sectors.map((x, i) => `<div class="sec${x.size / size < 0.05 ? ' small' : ''}" style="flex:${x.size}" title="${esc(x.label)} — offset ${hex(x.off)} … ${hex(x.off + x.size - 1)}" data-i="${i}"><canvas></canvas><span class="lab">${esc(x.label)}</span></div>`).join('') + '<div class="cursor" hidden></div>';
    band.querySelectorAll('.sec').forEach(el => el.addEventListener('click', () => { hexOffset = sectors[+el.dataset.i].off; switchTab('memory'); loadHex(); }));
  }
  const css = getComputedStyle(document.documentElement);
  const col = { EcuRead: css.getPropertyValue('--ecu'), Capture: css.getPropertyValue('--cap'), File: css.getPropertyValue('--file'), Reference: css.getPropertyValue('--ref'), Fill: css.getPropertyValue('--ref') };
  const runs = img && img.region === regionName ? img.runs : [];
  const prog = s.progress && s.busy && s.busy.startsWith('READ') ? s.progress : null;
  band.querySelectorAll('.sec').forEach((el, i) => {
    const sec = sectors[i], cv = el.querySelector('canvas');
    const W = cv.width = Math.max(1, Math.round(el.clientWidth * devicePixelRatio)), H = cv.height = Math.max(1, Math.round(el.clientHeight * devicePixelRatio));
    const g = cv.getContext('2d');
    g.clearRect(0, 0, W, H);
    const paint = (start, len, color) => {
      const a = Math.max(start, sec.off), b = Math.min(start + len, sec.off + sec.size);
      if (b <= a) return;
      g.fillStyle = color;
      const x0 = (a - sec.off) / sec.size * W, x1 = (b - sec.off) / sec.size * W;
      g.fillRect(Math.floor(x0), 0, Math.max(1, Math.ceil(x1 - x0)), H);
    };
    for (const r of runs) if (col[r.src]) paint(r.start, r.length, col[r.src]);
    if (prog) paint(0, prog.done, col.EcuRead);
    for (const d of diffRanges) paint(d.start, Math.max(d.length, size / 2000), css.getPropertyValue('--diff'));
  });
  const cur = band.querySelector('.cursor');
  if (prog && prog.total) { cur.hidden = false; cur.style.left = (prog.done / prog.total * 100) + '%'; } else cur.hidden = true;
}
window.addEventListener('resize', () => S && drawBand(S));

/* ---------- identification ---------- */
function renderIdentity(id) {
  if (!id) return;
  $('#identTable tbody').innerHTML = id.fields.map(f => `<tr>
    <td>${esc(f.name)}</td>
    <td class="${f.rawHex ? 'mono' : ''}">${esc(f.value ?? '—')}${f.rawHex && f.value !== f.rawHex ? `<br><small class="muted">${esc(f.rawHex)}</small>` : ''}</td>
    <td><span class="origin ${f.origin === 'ECU' ? 'ecu' : ''}">${esc(f.origin)}</span> <small class="muted">${esc(f.source)}</small></td>
    <td>${badge(f.status)}</td>
    <td class="num">${f.responseMs != null ? f.responseMs.toFixed(1) : ''}</td></tr>`).join('');
}

/* ---------- DTC ---------- */
function renderDtc(d) {
  if (!d) return;
  const dups = d.dtcs.filter(x => x.duplicate).length;
  $('#dtcSummary').innerHTML = d.positive
    ? `<b>${d.dtcs.length}</b> DTC(s) decoded · ECU declared ${d.declared}${dups ? ` · ${dups} duplicate(s) kept` : ''}${d.consistency ? ` · <span style="color:var(--warn)">${esc(d.consistency)}</span>` : ' · length consistent'} · ${new Date(d.time).toLocaleTimeString()}`
    : `<span style="color:var(--danger)">${esc(d.error)}</span>`;
  $('#dtcTable tbody').innerHTML = d.dtcs.length ? d.dtcs.map(x => `<tr class="${x.duplicate ? 'dup' : ''}">
    <td class="num">${x.index + 1}</td><td><b>${esc(x.code)}</b>${x.duplicate ? ' <span class="badge t">DUPLICATE</span>' : ''}</td>
    <td class="mono">${esc(x.rawHex)}</td><td>${esc(x.statusText)}</td><td>${esc(x.description || '— no verified description')}</td></tr>`).join('')
    : `<tr><td colspan="5" class="empty">${d.positive ? 'No trouble codes stored.' : '—'}</td></tr>`;
  $('#dtcRaw').textContent = `${d.request}  →  ${d.rawResponse || '—'}`;
}

/* ---------- memory / hex ---------- */
function renderImageInfo(s) {
  const m = s.image;
  $('#imgInfo').innerHTML = m
    ? `<b>${esc(m.region)}</b> · ${nf(m.size)} B${m.expected && m.expected !== m.size ? ` <span style="color:var(--danger)">(expected ${nf(m.expected)})</span>` : ''} · SHA-256 <span class="mono">${esc(m.sha256.slice(0, 16))}…</span> · ${esc(m.origin || '')}`
    : 'No image loaded. OPEN BIN, READ FLASH, or import a CCP read capture.';
  if (s.reference) $('#btnRef').textContent = 'Reference: ' + s.reference.name;
}

async function loadHex() {
  if (!S?.image) { $('#hex').innerHTML = '<span class="muted">No image.</span>'; return; }
  try {
    const p = await Bridge.call('hexPage', { offset: hexOffset, rows: 24 });
    hexOffset = p.offset;
    $('#hexWhere').textContent = `${hex(p.offset)} / ${hex(p.size)}${p.sector ? ' · sector ' + p.sector : ''}`;
    $('#hex').innerHTML = p.rows.map(r => {
      const bytes = r.hex.split(' ');
      const cells = bytes.map((b, i) => { const c = r.sources[i]; return c === 'f' ? b : `<i class="${c}">${b}</i>`; }).join(' ');
      return `<div class="r"><span class="o">${hex(r.offset)}</span><span>${cells}</span><span class="a">${esc(r.ascii)}</span></div>`;
    }).join('');
  } catch (e) { toast(e.message, 'err'); }
}

/* ---------- gates ---------- */
function renderGates(g) {
  const names = { readFlash: 'READ FLASH (PFLASH via CCP)', readDflash: 'READ DFLASH', writeFlash: 'WRITE FLASH (KWP2000 programming)', writeDflash: 'WRITE DFLASH' };
  $('#gates').innerHTML = Object.entries(g).map(([k, v]) => `<div class="gate"><h4>${esc(names[k] || k)} ${v.open ? '<span class="badge v">OPEN</span>' : '<span class="badge t">LOCKED</span>'}</h4>
    <ul>${v.checks.map(c => `<li><span class="${c.passed ? 'ok' : 'no'}">${c.passed ? '✓' : '✕'}</span><span>${esc(c.name)}</span><small>${esc(c.detail)}</small></li>`).join('')}</ul></div>`).join('');
}

/* ---------- capture ---------- */
function renderCapture(a) {
  if (!a) return;
  $('#capSummary').innerHTML = `<b>${esc(a.file)}</b> · ${esc(a.format)} · ${nf(a.frames)} frames · ${a.durationS} s · ${a.unparsed} unparsed line(s) · bitrate ${a.bitrate ? nf(a.bitrate) : 'unknown'} · ${a.transactions} diagnostic / ${nf(a.ccpTransactions)} CCP transactions`;
  const tbl = (sel, rows) => { $(sel).innerHTML = rows.length ? rows.join('') : '<tr><td class="muted">—</td></tr>'; };
  tbl('#capChannels', a.channels.map(c => `<tr><td><b>${esc(c.protocol)}</b></td><td class="mono">${esc(c.tx)} → ${esc(c.rx)}</td><td class="num">${nf(c.messages)}</td></tr>`));
  tbl('#capPhases', a.phases.map(p => `<tr><td>${esc(p.name)}</td><td>${esc(p.protocol)}</td><td class="num">${p.start.toFixed(3)}–${p.end.toFixed(3)} s</td><td class="muted">${esc(p.summary)}</td></tr>`));
  tbl('#capTiming', a.timing.map(t => `<tr><td>${esc(t.name)}</td><td class="num">n=${nf(t.count)}</td><td class="num">${t.minMs.toFixed(1)} / ${t.avgMs.toFixed(1)} / ${t.maxMs.toFixed(1)} ms</td></tr>`));
  tbl('#capNrc', a.nrc.map(n => `<tr><td>${esc(n.nrc)}</td><td class="num">${n.count}</td></tr>`));
  $('#capCcp').innerHTML = a.ccpRead
    ? `Coverage <b>${a.ccpRead.coveragePercent.toFixed(3)} %</b> · ${nf(a.ccpRead.uniqueBytes)} unique B · ${nf(a.ccpRead.duplicateBytes)} duplicate · ${nf(a.ccpRead.conflictingBytes)} conflicting · ${a.ccpRead.missing} missing range(s) · ${fmtBytes(a.ccpRead.bytesPerSecond)}/s`
      + (a.ccpRead.referenceMatches != null ? ` · reference: ${nf(a.ccpRead.referenceMatches)} match / ${nf(a.ccpRead.referenceMismatches)} differ` : '')
    : 'No CCP traffic in this capture.';
  tbl('#capFindings', a.findings.map(f => `<tr><td class="mono">${esc(f.key)}</td><td>${esc(f.value)}</td><td>${badge(f.status)}</td><td class="muted">${esc(f.source)}</td></tr>`));
  tbl('#capUnknown', a.unknown.map(u => `<tr><td class="mono">${hex(u.id, 3)}</td><td class="num">×${nf(u.count)}</td><td class="mono">${esc(u.sample)}</td><td class="muted">${esc(u.reason)}</td></tr>`));
}

/* ------------------------------------------------------------------ log */
function appendLog(batch) {
  const log = $('#log');
  const frag = document.createDocumentFragment();
  for (const e of batch) {
    const d = document.createElement('div');
    d.className = e.k;
    d.dataset.c = e.c;
    d.innerHTML = `<span class="t">${esc(e.t)}</span> <span class="c">${esc(e.c)}</span> ${esc(e.m)}`;
    d.hidden = !matches(d);
    frag.appendChild(d);
  }
  log.appendChild(frag);
  while (log.childElementCount > LOG_MAX) log.firstElementChild.remove();
  if ($('#autoscroll').checked) log.scrollTop = log.scrollHeight;
}
function matches(d) {
  if (logFilter === 'all') return true;
  if (logFilter === 'warn') return d.classList.contains('Warning') || d.classList.contains('Error');
  return d.dataset.c === logFilter;
}
$('#logFilter').addEventListener('click', e => {
  const b = e.target.closest('.chip'); if (!b) return;
  logFilter = b.dataset.f;
  $$('#logFilter .chip').forEach(c => c.classList.toggle('on', c === b));
  $$('#log > div').forEach(d => d.hidden = !matches(d));
});
$('#btnClearLog').onclick = () => { $('#log').innerHTML = ''; };
$('#btnSaveLog').onclick = async () => { try { toast('Trace saved: ' + await Bridge.call('saveLog'), 'ok'); } catch (e) { toast(e.message, 'err'); } };

/* ------------------------------------------------------------------ tabs */
function switchTab(name) {
  $$('.tabs button').forEach(b => b.classList.toggle('on', b.dataset.tab === name));
  $$('.pane').forEach(p => p.classList.toggle('on', p.id === 'pane-' + name));
  if (name === 'memory') loadHex();
  if (name === 'evidence') loadEvidence();
}
$('.tabs').addEventListener('click', e => { const b = e.target.closest('button'); if (b) switchTab(b.dataset.tab); });

async function loadEvidence() {
  try {
    const ev = await Bridge.call('evidence');
    $('#evTable tbody').innerHTML = ev.entries.length ? ev.entries.map(x => `<tr class="${x.conflict ? 'bad' : ''}"><td class="mono">${esc(x.key)}</td>
      <td>${x.values.map(esc).join('<br>')}${x.conflict ? ' <span class="badge t">CONFLICT</span>' : ''}</td><td>${badge(x.status)}</td>
      <td class="muted">${x.sources.map(esc).join('<br>')}</td></tr>`).join('')
      : '<tr><td colspan="4" class="empty">No capture imported yet. IMPORT LOG adds findings here; they accumulate across captures.</td></tr>';
  } catch (e) { toast(e.message, 'err'); }
}
$('#btnEvRefresh').onclick = loadEvidence;

/* ------------------------------------------------------------------ actions */
async function run(cmd, args = {}, okMsg) {
  try {
    const r = await Bridge.call(cmd, args);
    if (okMsg) toast(typeof okMsg === 'function' ? okMsg(r) : okMsg, 'ok');
    return r;
  } catch (e) {
    toast(e.message, 'err');
    return null;
  }
}

function pickFile(accept) {
  return new Promise(resolve => {
    const inp = $('#filePick');
    inp.accept = accept; inp.value = '';
    inp.onchange = () => {
      const f = inp.files[0]; if (!f) return resolve(null);
      const rd = new FileReader();
      rd.onload = () => resolve({ name: f.name, base64: rd.result.split(',')[1] });
      rd.readAsDataURL(f);
    };
    inp.click();
  });
}
async function fileArgs(accept) {
  if (Bridge.kind === 'webview2') return {};      // native dialog in the host
  return await pickFile(accept);
}

const actions = {
  connect: () => run('connect', { deviceId: $('#deviceSelect').value, passive: $('#passive').checked }, r => r.message),
  disconnect: () => run('disconnect'),
  identify: async () => { switchTab('ident'); await run('identify', {}, 'Identification complete'); },
  readDtc: async () => { switchTab('dtc'); await run('readDtc', {}, r => r.positive ? `${r.dtcs.length} DTC(s) read` : r.error); },
  clearDtc: () => confirmModal('Clear trouble codes',
    `<p>Sends <span class="mono">10 90</span> then <span class="mono">14 FF 00</span> (sequence from the capture). The ECU answered the clear after about 9 s with NRC 0x78 "response pending" messages in between — this is normal and is not treated as an error.</p><p>Trouble codes are read again automatically afterwards to confirm the result.</p>`,
    'Clear DTCs', async () => { switchTab('dtc'); const r = await run('clearDtc'); if (r) toast(r.message, r.success ? 'ok' : 'err'); }),
  readFlash: () => readRegion('readFlash'),
  readDflash: () => readRegion('readDflash'),
  writeFlash: () => writeRegion('writeFlash', 'PFLASH'),
  writeDflash: () => writeRegion('writeDflash', 'DFLASH'),
  openBin: async () => { const a = await fileArgs('.bin,.ori,.mod,*'); if (!a) return; const r = await run('openBin', a); if (r) { diffRanges = []; toast(`Opened ${r.image.region}: ${nf(r.image.size)} B${r.issues.length ? ' — ' + r.issues[0] : ''}`, r.issues.length ? 'err' : 'ok'); switchTab('memory'); } },
  saveBin: async () => {
    const r = await run('saveBin');
    if (r?.download) { const b = Uint8Array.from(atob(r.download), c => c.charCodeAt(0)); const u = URL.createObjectURL(new Blob([b])); const a = document.createElement('a'); a.href = u; a.download = r.name; a.click(); setTimeout(() => URL.revokeObjectURL(u), 4000); }
    else if (r?.path) toast('Saved ' + r.path, 'ok');
  },
  verify: async () => {
    const r = await run('verify'); if (!r) return;
    const cmp = (n, c) => c ? `<li>${n}: ${c.identical ? '<b style="color:var(--ok)">identical</b>' : `<b style="color:var(--danger)">${nf(c.differentBytes)} bytes differ</b> in ${c.ranges.length} range(s)`}</li>` : '';
    infoModal('Verification', `<p>SHA-256 <span class="mono">${esc(r.sha256)}</span></p><ul>${r.checks.map(c => `<li>${c.ok ? '✓' : '✕'} ${esc(c.name)} — <span class="muted">${esc(c.detail)}</span></li>`).join('')}
      ${cmp('Compared with last ECU read', r.vsLastRead)}${cmp('Compared with reference BIN', r.vsReference)}${cmp('Compared with ECU read-back', r.vsEcu)}</ul>`);
  },
  importLog: async () => {
    const a = await fileArgs('.trc,.csv,.txt,.asc,*'); if (!a) return;
    switchTab('capture');
    const r = await run('importLog', a, 'Capture analysed — findings added to the evidence store');
    if (r) toast('Report: ' + r.report, 'ok');
  },
};

async function readRegion(op) {
  const r = await run(op, {}, x => `Read complete — backup ${x.backup.path}`);
  if (r) { diffRanges = []; switchTab('memory'); }
}

function writeRegion(op, region) {
  const g = S.gates[op];
  confirmModal(`Write ${region}`, `
    <p><b style="color:var(--danger)">Programming replaces the ECU software.</b> The file is transferred with the KWP2000 sequence from the profile and then read back and compared; a positive TransferData response alone is not accepted as success.</p>
    <ul>${g.checks.map(c => `<li>${c.passed ? '✓' : '✕'} ${esc(c.name)} <span class="muted">${esc(c.detail)}</span></li>`).join('')}</ul>
    <p>Type <b class="mono">WRITE</b> to confirm.</p><input type="text" id="confirmText" autocomplete="off" spellcheck="false">`,
    'Program ECU', async () => { const r = await run(op, { confirm: $('#confirmText').value }); if (r) infoModal(r.success ? 'Write verified' : 'Write NOT verified', `<p>${esc(r.message)}</p><pre class="raw">${esc(r.steps.join('\n'))}</pre>`); }, true);
}

function confirmModal(title, html, okText, onOk, danger) {
  $('#modalTitle').textContent = title;
  $('#modalBody').innerHTML = html;
  $('#modalActions').innerHTML = `<button class="btn" id="mCancel">Cancel</button><button class="btn ${danger ? 'danger' : 'primary'}" id="mOk">${esc(okText)}</button>`;
  $('#modal').hidden = false;
  $('#mCancel').onclick = () => $('#modal').hidden = true;
  $('#mOk').onclick = () => { $('#modal').hidden = true; onOk(); };
}
function infoModal(title, html) {
  $('#modalTitle').textContent = title;
  $('#modalBody').innerHTML = html;
  $('#modalActions').innerHTML = '<button class="btn primary" id="mOk">Close</button>';
  $('#modal').hidden = false;
  $('#mOk').onclick = () => $('#modal').hidden = true;
}
document.addEventListener('keydown', e => { if (e.key === 'Escape') $('#modal').hidden = true; });

document.addEventListener('click', e => {
  const b = e.target.closest('[data-op]');
  if (b && !b.disabled && actions[b.dataset.op]) actions[b.dataset.op]();
  const d = e.target.closest('[data-dtcsave]');
  if (d) run('saveDtcReport', { format: d.dataset.dtcsave }, r => 'DTC report saved: ' + r.path);
});
$('#btnCancel').onclick = () => run('cancel', {}, 'Cancel requested');
$('#btnRef').onclick = async () => { const a = await fileArgs('.bin,*'); if (a) run('openReference', a, r => `Reference ${r.name}: ${nf(r.size)} B`); };
$('#btnComplete').onclick = () => run('completeFromReference', {}, 'Missing bytes completed from the reference (marked REFERENCE)').then(loadHex);
$('#btnCompare').onclick = async () => {
  const r = await run('compare'); if (!r) return;
  diffRanges = r.ranges;
  $('#diffTable tbody').innerHTML = r.identical ? '<tr><td>Identical.</td></tr>' :
    `<tr><td colspan="3"><b>${nf(r.differentBytes)}</b> bytes differ in ${r.ranges.length} range(s)</td></tr>` +
    r.ranges.slice(0, 300).map(x => `<tr><td class="mono"><a href="#" data-go="${x.start}">${hex(x.start)}</a></td><td class="num">${nf(x.length)} B</td><td></td></tr>`).join('');
  if (S) drawBand(S);
  loadHex();
};
$('#diffTable').addEventListener('click', e => { const a = e.target.closest('[data-go]'); if (a) { e.preventDefault(); hexOffset = +a.dataset.go; loadHex(); } });
$('#hexPrev').onclick = () => { hexOffset = Math.max(0, hexOffset - 24 * 16); loadHex(); };
$('#hexNext').onclick = () => { hexOffset = Math.min((S?.image?.size || 16) - 16, hexOffset + 24 * 16); loadHex(); };
$('#hexNextDiff').onclick = () => { const n = diffRanges.find(d => d.start > hexOffset + 15); if (n) { hexOffset = n.start; loadHex(); } else toast('No further difference (press Compare first).'); };
$('#hexGoto').addEventListener('keydown', e => { if (e.key === 'Enter') { const v = parseInt(e.target.value, e.target.value.toLowerCase().startsWith('0x') ? 16 : 10); if (!isNaN(v)) { hexOffset = v; loadHex(); } } });
$('#btnCapReport').onclick = async () => { const md = await run('captureReport'); if (md) infoModal('Capture report', `<pre class="raw">${esc(md)}</pre>`); };

function toast(msg, kind) {
  const t = document.createElement('div');
  t.className = 'toast' + (kind ? ' ' + kind : '');
  t.textContent = String(msg).replace(/(?:[A-Za-z]:)?[\\/][^ ]*[\\/]([^\\/ ]+)/g, '…/$1');
  t.title = msg + '  (click to dismiss)';
  t.onclick = () => t.remove();
  const box = $('#toasts');
  box.appendChild(t);
  while (box.children.length > 3) box.firstElementChild.remove();
  setTimeout(() => t.remove(), kind === 'err' ? 8000 : 4000);
}
}
