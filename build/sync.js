/* ================= Local server: everything is saved here and loaded back on start =================
   The browser reads the PDFs; the server keeps the files, the data, templates and rules.
   Nothing is sent anywhere else. If the server cannot be reached the app still reads PDFs, but saves nothing. */
const API = {
  on: false, url: 'api', busy: false, kickT: null, st: 'off',
  sent: new Map(),        // page id → signature last saved
  full: new Set(),        // pages whose words and raw data are stored
  linesSent: new Set(),   // pages whose cell lines are stored
  failed: new Map(),      // page id → signature that the server refused (not retried until it changes)
  tplSent: new Map(), fdSent: '', rvSent: '', batchSent: new Map(),
  dup: [], rep: [], checks: {}
};
const RG = { src: 'pages', rows: null, gaps: null, sum: null, q: '', win: '', bt: '', sort: 'new' };
const RU = { tab: 'numberformats', data: null, busy: false, test: '' };

API.req = async (method, path, body, isForm) => {
  const o = { method, headers: {} };
  if (body !== undefined) {
    if (isForm) o.body = body;
    else { o.headers['Content-Type'] = 'application/json'; o.body = JSON.stringify(body, (k, v) => k === '_k' ? undefined : v); }
  }
  const r = await fetch(API.url + path, o);
  if (!r.ok) { let m = r.status + ' ' + r.statusText; try { const j = await r.json(); if (j && (j.error || j.title)) m = j.error || j.title; } catch (e) { } throw new Error(m); }
  const ct = r.headers.get('content-type') || '';
  return ct.includes('json') ? r.json() : r.text();
};

API.show = (st, msg) => {
  API.st = st;
  const L = { ok: 'Saved on the local server', saving: 'Saving…', off: 'Not connected: nothing is saved', err: 'Not saved: retrying', load: 'Loading from the local server…' };
  const el = document.getElementById('srv'); if (!el) return;
  el.className = 'srv ' + st; el.title = msg || L[st];
  el.innerHTML = `<i></i><span class="lbl">${esc(msg || L[st])}</span>`;
};

API.remoteFile = (id, name, size) => ({
  name: name || 'document.pdf', size: size || 0, _remote: true, url: API.url + '/documents/' + id + '/pdf',
  arrayBuffer() { return fetch(this.url).then(r => { if (!r.ok) throw new Error('The stored PDF could not be loaded (' + r.status + ')'); return r.arrayBuffer(); }); }
});

/* what is saved for a page (everything except words and raw data, which go once) */
const API_SKIP = new Set(['words', 'raw', 'cellLines', 'thumb', 'thumbErr', 'docMeta', 'fullText', 'normText', 'sflags', 'intel', 'inReg', 'real', 'docKey']);
API.state = p => { const o = {}; for (const k in p) if (!API_SKIP.has(k)) o[k] = p[k]; return o; };
API.sig = p => [p.status, p.tplId, p.score, p.minConf, p.forceTpl || '', p.cellRead || 0, p.projNum || '', p.revsManual ? 1 : 0,
  JSON.stringify(p.fields), JSON.stringify(p.revs), JSON.stringify(p.flags)].join('\u0001');

API.hydrate = x => {
  const p = x.state; if (!p || typeof p !== 'object') return null;
  p.id = x.id; p.docId = x.documentId; p.docKey = 's' + x.documentId; p.real = true; p.file = p.file || x.file;
  p.words = Array.isArray(x.words) ? x.words : [];
  if (x.cellLines) { p.cellLines = x.cellLines; API.linesSent.add(p.id); }
  p.docMeta = x.docMeta || { file: p.file };
  p.sflags = x.sflags || []; p.intel = x.intel || null; p.inReg = !!x.inRegister;
  if (p.revs && p.revs.latest && Array.isArray(p.revs.rows)) { const L = p.revs.rows.find(r => r.order === p.revs.latest.order); if (L) p.revs.latest = L; }
  if (!fileRefs.has(p.docKey)) fileRefs.set(p.docKey, API.remoteFile(x.documentId, x.file || p.file, p.docMeta.size_bytes));
  finishPage(p); API.full.add(p.id);
  return p;
};

API.boot = async () => {
  view.innerHTML = '<div class="wrap"><p class="sample">Loading from the local server…</p></div>';
  API.show('load');
  try { const h = await API.req('GET', '/health'); if (!h.ok) throw new Error(h.error || 'the database could not be reached'); }
  catch (e) {
    API.on = false; API.show('off');
    setTimeout(() => toast('The local server or its database is not reachable, so nothing will be saved. ' + e.message), 400);
    return;
  }
  try {
    const cfg = await API.req('GET', '/config');
    API.on = true;
    S.ws = 'ExtractIQ';   /* the brand name, whatever the database setting says */
    S.fieldDefs.splice(0, S.fieldDefs.length, ...cfg.fieldDefs);
    S.templates.splice(0, S.templates.length, ...cfg.templates);
    Object.assign(S.revCfg, cfg.revCfg);
    S.batches.splice(0, S.batches.length, ...cfg.batches);
    API.checks = Object.fromEntries((cfg.checks || []).map(c => [c.code, c]));
    seq = Math.max(seq, cfg.nextId || 1);
    API.batchFloor = cfg.maxBatchNo || 0;
    S.templates.forEach(t => API.tplSent.set(t.id, JSON.stringify(t)));
    API.fdSent = JSON.stringify(S.fieldDefs); API.rvSent = JSON.stringify(S.revCfg);
    S.batches.forEach(b => API.batchSent.set(b.id, JSON.stringify(b)));
    const list = await API.req('GET', '/pages');
    for (const x of list) { const p = API.hydrate(x); if (p) S.pages.push(p); }
    S.pages.forEach(p => API.sent.set(p.id, API.sig(p)));
    seq = Math.max(seq, ...S.pages.map(p => p.id + 1), ...S.templates.map(t => (+t.id || 0) + 1));
    S.log.unshift([`Loaded ${S.pages.length} page${S.pages.length === 1 ? '' : 's'} and ${S.templates.length} template${S.templates.length === 1 ? '' : 's'} from the local server`, 'ExtractIQ', now()]);
    API.show('ok');
  } catch (e) {
    API.on = false; API.show('off', 'Could not load: ' + e.message);
    setTimeout(() => toast('Loading from the local server failed: ' + e.message), 400);
    return;
  }
  setInterval(API.flush, 1500);
  addEventListener('beforeunload', e => { if (API.pending()) { e.preventDefault(); e.returnValue = ''; } });
};

API.pending = () => API.on && (API.busy || S.pages.some(p => p.docId && API.sent.get(p.id) !== API.sig(p) && API.failed.get(p.id) !== API.sig(p)));
API.kick = () => { if (!API.on) return; clearTimeout(API.kickT); API.kickT = setTimeout(API.flush, 250); };

API.flush = async () => {
  if (!API.on || API.busy) return;
  API.busy = true;
  let err = '';
  try {
    for (const b of S.batches) { const s = JSON.stringify(b); if (API.batchSent.get(b.id) !== s) { await API.req('PUT', '/batches/' + encodeURIComponent(b.id), b); API.batchSent.set(b.id, s); } }
    { const s = JSON.stringify(S.fieldDefs); if (s !== API.fdSent) { API.show('saving'); await API.req('PUT', '/fielddefs', S.fieldDefs); API.fdSent = s; } }
    { const s = JSON.stringify(S.revCfg); if (s !== API.rvSent) { await API.req('PUT', '/settings', { 'RevTable.MaxRows': String(S.revCfg.max), 'RevTable.RevLabels': S.revCfg.rev, 'RevTable.DescLabels': S.revCfg.desc, 'RevTable.DateLabels': S.revCfg.date, 'RevTable.ByLabels': S.revCfg.by }); API.rvSent = s; } }
    for (const t of S.templates) { const s = JSON.stringify(t); if (API.tplSent.get(t.id) !== s) { API.show('saving'); await API.req('PUT', '/templates/' + t.id, t); API.tplSent.set(t.id, s); } }

    const todo = S.pages.filter(p => { if (!p.docId) return false; const s = API.sig(p); return (API.sent.get(p.id) !== s && API.failed.get(p.id) !== s) || (p.cellLines && !API.linesSent.has(p.id)); });
    let i = 0;
    while (i < todo.length) {
      API.show('saving', `Saving ${todo.length - i} page${todo.length - i === 1 ? '' : 's'}…`);
      const chunk = []; let size = 0;
      while (i < todo.length && chunk.length < 40 && size < 6e6) {
        const p = todo[i++], sig = API.sig(p), full = !API.full.has(p.id), a = attention(p);
        const pl = { id: p.id, documentId: p.docId, state: API.state(p), attRank: a.rank, attNote: a.note };
        if (full) { pl.words = p.words; pl.raw = p.raw || null; pl.docMeta = p.docMeta || null; pl.fullText = p.fullText || ''; pl.normText = p.normText || ''; size += p.words.length * 90 + (p.raw && p.raw.items ? p.raw.items.length * 170 : 0); }
        if (p.cellLines && !API.linesSent.has(p.id)) { pl.cellLines = p.cellLines; size += (p.cellLines.h.length + p.cellLines.v.length) * 30; }
        chunk.push({ p, sig, pl, full }); size += 4000;
      }
      const res = await API.req('PUT', '/pages', chunk.map(c => c.pl));
      const byId = new Map(res.map(r => [r.id, r]));
      for (const c of chunk) {
        const r = byId.get(c.p.id);
        if (!r || r.error) { err = (r && r.error) || 'no answer for page ' + c.p.id; API.failed.set(c.p.id, c.sig); continue; }
        API.failed.delete(c.p.id); API.sent.set(c.p.id, c.sig);
        if (c.full) API.full.add(c.p.id);
        if (c.pl.cellLines) API.linesSent.add(c.p.id);
        API.apply(c.p, r);
      }
    }
    if (todo.length) { RG.rows = null; if (location.hash === '#register' && API.on) API.paintRegDb(); }
    API.show(err ? 'err' : 'ok', err ? 'Some pages were not saved: ' + err : undefined);
  } catch (e) {
    API.show('err', 'Not saved: ' + e.message + ' · retrying');
  } finally { API.busy = false; }
};

/* the server's checks and drawing info come back with every save */
API.apply = (p, r) => {
  const before = JSON.stringify([p.sflags || [], p.intel || null, !!p.inReg]);
  p.sflags = r.sflags || []; p.intel = r.intel || null; p.inReg = !!r.inRegister;
  if (before === JSON.stringify([p.sflags, p.intel, p.inReg])) return;
  if (p.status !== 'Verified') ENG.checks(p, CTX());
  API.repaint(p);
};
API.repaint = p => {
  badges();
  if (!$('#ws')) return;
  updateItem(p); paintChips();
  if (WS.sel === p.id && !($('#wsd') && $('#wsd').contains(document.activeElement))) paintData();
};

API.uploadDoc = (f, bid) => {
  const fd = new FormData();
  fd.append('file', f, f.name); fd.append('batchKey', bid); fd.append('path', f._path || f.webkitRelativePath || f.name);
  if (f.lastModified) fd.append('lastModified', String(f.lastModified));
  return API.req('POST', '/documents', fd, true);
};

API.ensureRaw = async ps => {
  if (!API.on) return;
  const need = ps.filter(p => !p.raw && API.full.has(p.id));
  if (!need.length) return;
  if (need.length > 3) toast(`Loading the raw PDF data of ${need.length} pages from the local server…`);
  let i = 0;
  const work = async () => { while (i < need.length) { const p = need[i++]; try { p.raw = await API.req('GET', '/pages/' + p.id + '/raw'); } catch (e) { } } };
  await Promise.all([work(), work(), work(), work()]);
};

/* ---------- hooks into the reader ---------- */
{
  const _readOne = readOne;
  readOne = async (f, bid) => {
    if (!API.on) return _readOne(f, bid);
    let r;
    try { r = await API.uploadDoc(f, bid); }
    catch (e) { UP.failed++; UP.errors.push({ file: f.name, err: 'Not saved on the local server: ' + e.message }); return; }
    if (r.replaced) { API.dropDoc(r.replacedDocumentId); API.rep.push(f.name + (r.replacedBatch ? ' (was in ' + r.replacedBatch + ')' : '')); }
    if (r.duplicate) { API.dup.push(f.name + (r.existingFile && r.existingFile !== f.name ? ' (stored as ' + r.existingFile + ')' : '')); return; }
    await _readOne(f, bid);
    let key = null; for (const [k, v] of fileRefs) if (v === f) key = k;
    if (key) S.pages.forEach(p => { if (p.docKey === key) p.docId = r.documentId; });
    API.kick();
  };
  const _readFiles = readFiles;
  readFiles = async files => {
    API.dup = []; API.rep = [];
    await _readFiles(files);
    if (API.rep.length) { const n = API.rep.length; setTimeout(() => toast(`${n} file${n === 1 ? '' : 's'} replaced the copy already on the server: ${API.rep.slice(0, 3).join(', ')}${n > 3 ? '…' : ''}`), 2200); }
    if (API.dup.length) { const n = API.dup.length; setTimeout(() => toast(`${n} file${n === 1 ? ' was' : 's were'} already on the server and skipped: ${API.dup.slice(0, 3).join(', ')}${n > 3 ? '…' : ''}`), 2800); }
    API.kick();
  };
  const _openRaw = openRaw;
  openRaw = async p => { if (p && !p.raw) await API.ensureRaw([p]); _openRaw(p); };
  const _dlPages = dlPages;
  dlPages = async (ps, name) => { await API.ensureRaw(ps); _dlPages(ps, name); };
  const _exportDB = exportDB;
  exportDB = async (RR, extra) => { await API.ensureRaw(RR || S.pages); _exportDB(RR, extra); };
  window.XPROG = (n, t) => { const e = document.getElementById('dbxs'); if (e) e.textContent = `Building tables… ${n} of ${t} pages`; };
  const _openPdfTab = openPdfTab;
  openPdfTab = p => {
    const f = p && fileRefs.get(p.docKey);
    if (f && f._remote) { const w = window.open(f.url + '#page=' + p.pageNo, '_blank'); if (!w) toast('The browser blocked the new tab. Allow pop-ups for this page, or use Open large.'); return; }
    _openPdfTab(p);
  };
}

/* ---------- drawing info in the data panel ---------- */
API.intelHTML = p => {
  if (!API.on || p.quality === 'None') return '';
  const I = p.intel;
  const reg = p.inReg ? '<span class="pill p-ok">In the register</span>' : p.status === 'Verified' ? '<span class="pill p-warn">Not in the register: no drawing number</span>' : '<span class="sample">Goes to the register when accepted</span>';
  if (!I) return `<div class="ibox"><div class="ih"><b>Drawing info</b>${reg}</div><span class="sample">${p.docId ? 'Working it out on the server…' : 'Saving to the local server…'}</span></div>`;
  const row = (k, v) => v ? `<div><span>${k}</span><b>${esc(v)}</b></div>` : '';
  return `<div class="ibox"><div class="ih"><b>Drawing info</b>${reg}</div><div class="igrid">
    ${row('Number format', I.numberFormat || (val(p, 'Drawing Number') ? 'not recognised' : ''))}${row('Project', I.project)}
    ${row('Discipline', I.disciplineName ? I.disciplineName + ' (' + I.discipline + ')' : I.discipline)}${row('Zone', I.zone)}${row('Series', I.series)}${row('Sheet', I.sheet != null ? String(I.sheet) : '')}
    ${row('Sheet type', I.sheetTypeName || I.sheetType)}${row('Levels', (I.levels || []).join(', '))}${row('Towers', (I.towers || []).join(', '))}
    ${row('Scale', I.nts ? 'Not to scale' : I.scaleDen ? '1:' + I.scaleDen : I.scale)}${row('Stage', I.stageName || I.stage)}
    ${row('Revision order', I.revRank != null ? `${I.revPrefix ? I.revPrefix + ' series' : 'Numbered'} · no. ${I.revNumber} · rank ${I.revRank}` : '')}</div></div>`;
};

/* ---------- register: the register saved on the server (the pages list is only a fallback when the server is not connected) ---------- */
{
  const _v = V.register;
  V.register = () => API.on ? API.regDbHTML('') : _v();
  const _p = paintReg;
  paintReg = () => API.on ? API.paintRegDb() : _p();
}
API.regDbHTML = tog => `<div class="wrap full"><div class="vh"><div><h1>Register</h1><p>Saved on the local server: one row per drawing with its latest revision. Each sheet of a multi-sheet PDF is its own drawing, saved with all its data and the path of the PDF (the PDF itself is not stored). Clearing the workspace does not touch this register. Every revision received is kept; open a drawing to see them all.</p></div><div class="row">${tog}<div class="seg xp"><span>Export</span><button id="rdbX">Excel</button><button id="rdbP">PDF</button><button id="rdbC">CSV</button><button id="rdbA" title="Register, PDF details, every word and its position, fields, revisions, templates: one workbook">All data</button></div><button class="btn sm" id="rdbR">Refresh</button></div></div>
  <div class="flt"><input id="rdq" placeholder="Filter by number, title, discipline, sheet type, level or batch" value="${esc(RG.q)}" aria-label="Filter">
    <select class="sel" id="rdw" aria-label="Received">${[['', 'Any time'], ['24h', 'Last 24 hours'], ['7d', 'Last 7 days']].map(([v, l]) => `<option value="${v}" ${RG.win === v ? 'selected' : ''}>Received: ${l}</option>`).join('')}</select>
    <select class="sel" id="rdbt" aria-label="Batch"><option value="">All batches</option></select>
    <select class="sel" id="rds" aria-label="Sort">${[['new', 'Newest first'], ['num', 'Drawing number']].map(([v, l]) => `<option value="${v}" ${RG.sort === v ? 'selected' : ''}>Sort: ${l}</option>`).join('')}</select></div>
  <div class="sample" id="rdbS" style="margin:-4px 0 10px"></div>
  <div class="panel" style="padding:6px 10px"><div class="tw regw"><table class="regt"><thead id="rdh"></thead><tbody id="rdb"><tr><td style="padding:20px;color:var(--mute)">Loading…</td></tr></tbody></table></div></div>
  <div id="rdgap"></div></div>`;
const RCOLS = [['DrawingNumber', 'Drawing Number', 'mono nw'], ['Title', 'Title', ''], ['LatestRevision', 'Latest rev', 'nw'], ['LatestStage', 'Stage', 'nw'], ['Discipline', 'Discipline', 'nw'], ['SheetTypeCode', 'Sheet type', 'nw'], ['Levels', 'Levels', ''], ['IssueCount', 'Revisions received', 'n'], ['FileName', 'File', ''], ['PdfPath', 'PDF path', ''], ['Sheet', 'Sheet', 'nw'], ['Received', 'Received', 'nw'], ['BatchKey', 'Batch', 'nw']];
/* the server sends UTC times without a Z */
const utcDate = s => s ? new Date(/(Z|[+-]\d\d:?\d\d)$/i.test(String(s)) ? s : s + 'Z') : null;
const fmtRecv = s => { const d = utcDate(s); return d && !isNaN(d) ? d.toLocaleString([], { day: '2-digit', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' }) : ''; };
const RWIN = { '24h': 864e5, '7d': 7 * 864e5 };
const lvTxt = j => { try { return (JSON.parse(j || '[]') || []).join(', '); } catch (e) { return ''; } };
const regDbRows = () => {
  const q = RG.q.trim().toLowerCase(), since = RWIN[RG.win] ? Date.now() - RWIN[RG.win] : 0;
  const R = (RG.rows || []).map(r => ({ ...r, Levels: lvTxt(r.LevelsJson), Sheet: r.PageNo ?? '', PdfPath: r.RelativePath || r.FileName || '', Received: fmtRecv(r.LastIssuedUtc), ...Object.fromEntries((RG.fcols || []).map(c => [c[0], ((RG.fb || {})[r.LatestPageId] || {})[c[1]] ?? ''])) }))
    .filter(r => (!RG.bt || r.BatchKey === RG.bt) && (!since || (utcDate(r.LastIssuedUtc) || 0) >= since) && (!q || rcols().map(c => r[c[0]] ?? '').join(' ').toLowerCase().includes(q)));
  if (RG.sort === 'new') R.sort((a, b) => (utcDate(b.LastIssuedUtc) || 0) - (utcDate(a.LastIssuedUtc) || 0));
  return R;
};
/* every field read from the latest sheet becomes a column (Scale, Drawn by, Client, …) */
const rcols = () => RCOLS.concat(RG.fcols || []);
API.regPrep = () => {
  const skip = new Set(['drawing number', 'title', 'revision']), by = {}, order = [];
  (RG.fl || []).forEach(x => {
    let v = x.Value; if (v == null && x.ValuesJson) { try { v = (JSON.parse(x.ValuesJson) || []).join('\n'); } catch (e) { v = ''; } }
    (by[x.PageId] = by[x.PageId] || {})[x.FieldName] = v ?? '';
    if (!skip.has(String(x.FieldName).toLowerCase()) && !order.includes(x.FieldName)) order.push(x.FieldName);
  });
  RG.fb = by; RG.fcols = order.map(n => ['F:' + n, n, 'nw']);
};
const regDbN = R => { let n = 0; R.forEach(r => { for (let i = 15; i >= 1; i--) if (r['R' + i]) { n = Math.max(n, i); break; } }); return n; };
API.paintRegDb = async () => {
  const body = $('#rdb'); if (!body) return;
  if (!RG.rows) {
    try { [RG.rows, RG.gaps, RG.sum, RG.fl] = await Promise.all([API.req('GET', '/register'), API.req('GET', '/register/gaps'), API.req('GET', '/register/summary'), API.req('GET', '/register/fields').catch(() => [])]); API.regPrep(); }
    catch (e) { body.innerHTML = `<tr><td style="padding:20px;color:var(--red)">The register could not be loaded: ${esc(e.message)}</td></tr>`; return; }
    if (!$('#rdb')) return;
  }
  { const bs = [...new Set((RG.rows || []).map(r => r.BatchKey).filter(Boolean))].sort().reverse(), sel = $('#rdbt');
    if (sel && sel.options.length !== bs.length + 1) { if (RG.bt && !bs.includes(RG.bt)) RG.bt = ''; sel.innerHTML = '<option value="">All batches</option>' + bs.map(b => `<option value="${esc(b)}" ${RG.bt === b ? 'selected' : ''}>${esc(b)}</option>`).join(''); } }
  const R = regDbRows(), n = regDbN(R);
  $('#rdh').innerHTML = `<tr>${RCOLS.slice(0, 3).map(c => `<th>${c[1]}</th>`).join('')}${Array.from({ length: n }, (_, i) => `<th class="rc">R${i + 1}</th>`).join('')}${rcols().slice(3).map(c => `<th class="${c[2] === 'n' ? 'n' : ''}">${c[1]}</th>`).join('')}</tr>`;
  const td = (r, c) => `<td class="${c[2]}" ${c[0] === 'FileName' || c[0] === 'PdfPath' ? 'style="overflow-wrap:anywhere;min-width:200px"' : ''}>${esc(r[c[0]] ?? '')}</td>`;
  $('#rdb').innerHTML = R.map(r => `<tr data-rdw="${r.DrawingId}" style="cursor:pointer">${RCOLS.slice(0, 3).map(c => td(r, c)).join('')}${(() => { const pp = pageById(r.LatestPageKey), o = pp ? oldestFirst(pp) : [], L = pp && pp.revs && pp.revs.latest; return Array.from({ length: n }, (_, i) => { const x = o[i], code = x ? x.rev : r['R' + (i + 1)]; return code ? `<td class="rc ${(x ? x === L : code === r.LatestRevision) ? 'lt' : ''}" title="${esc(x ? [x.desc, x.by].filter(Boolean).join(' · ') : '')}"><b>${esc(code)}</b><span>${esc(x ? x.date : '')}</span></td>` : '<td class="rc"></td>'; }).join(''); })()}${rcols().slice(3).map(c => td(r, c)).join('')}</tr>`).join('')
    || `<tr><td colspan="${rcols().length + n}" style="color:var(--mute);padding:20px">${RG.rows.length ? 'No drawings match.' : 'Nothing saved yet. Accept pages in the Workspace and they are saved here.'}</td></tr>`;
  const T = (RG.sum && RG.sum.totals) || {};
  $('#rdbS').textContent = `${R.length} of ${RG.rows.length} drawings · ${T.Issues ?? 0} revisions received${T.Conflicts ? ` · ${T.Conflicts} received twice from different files` : ''}${(RG.sum && RG.sum.byDiscipline || []).length ? ' · ' + RG.sum.byDiscipline.map(d => `${d.Name} ${d.Drawings}`).join(', ') : ''} · R columns come from the revision table of the latest sheet`;
  const G = RG.gaps || [];
  $('#rdgap').innerHTML = G.length ? `<div class="panel" style="margin-top:14px"><h3 style="margin:0 0 6px">Gaps in sheet numbers</h3><p class="sample" style="margin:0 0 8px">Sheet numbers missing between verified drawings of the same series.</p>${G.map(g => `<div class="gap"><span class="mono">${esc([g.ProjectCode, g.DisciplineCode, g.ZoneCode, g.SeriesCode].filter(Boolean).join('-'))}</span><b>${g.MissingFrom === g.MissingTo ? 'sheet ' + g.MissingFrom : 'sheets ' + g.MissingFrom + '–' + g.MissingTo}</b></div>`).join('')}</div>` : '';
};
API.regHistory = async id => {
  let H;
  try { H = await API.req('GET', '/register/' + id + '/history'); } catch (e) { toast('History could not be loaded: ' + e.message); return; }
  const d = (RG.rows || []).find(r => r.DrawingId === id) || {};
  $('#moT').textContent = (d.DrawingNumber || 'Drawing') + ' · revisions received';
  const fmt = s => fmtRecv(s);
  $('#moB').innerHTML = `<div class="hist"><p class="sample">${esc(d.Title || '')}</p><div class="tw"><table><thead><tr><th>Rev</th><th>Rank</th><th>Stage</th><th>Title</th><th>Issue date</th><th>Saved</th><th>File</th><th></th><th></th></tr></thead><tbody>${H.map(h => `<tr><td class="mono"><b>${esc(h.Revision || '')}</b></td><td class="n">${h.RevRank ?? ''}</td><td>${esc(h.StageCode || '')}</td><td>${esc(h.Title || '')}</td><td class="nw">${h.IssueDate ? esc(String(h.IssueDate).slice(0, 10)) : ''}</td><td class="nw">${esc(fmt(h.ReceivedAtUtc))}</td><td style="overflow-wrap:anywhere">${esc(h.FileName || '')}</td><td>${h.IsLatest ? '<span class="pill p-ok">Latest</span>' : ''}${h.IsConflict ? '<span class="pill p-err">Same revision, different file</span>' : ''}</td><td>${pageById(h.PageKey) ? `<button class="btn sm" data-rhopen="${h.PageKey}">Open</button>` : ''}</td></tr>`).join('')}</tbody></table></div></div>`;
  mo.classList.add('show');
};
/* the table of the Saved register as shown (also the first sheet of the all-data workbook) */
API.regTable = R => {
  const n = regDbN(R), fc = RG.fcols || [];
  const head = ['Drawing Number', 'Title', 'Latest revision', 'Stage', 'Discipline', 'Sheet type', 'Levels', 'Revisions received', ...Array.from({ length: n }, (_, i) => 'R' + (i + 1)), 'Issue date', 'File', 'PDF path', 'Sheet', 'Received', 'Batch', ...fc.map(c => c[1])];
  const rows = R.map(r => [r.DrawingNumber, r.Title, r.LatestRevision, r.LatestStage, r.Discipline || r.DisciplineCode, r.SheetTypeCode, r.Levels, r.IssueCount, ...Array.from({ length: n }, (_, i) => r['R' + (i + 1)] || ''), r.IssueDate ? String(r.IssueDate).slice(0, 10) : '', r.FileName, r.PdfPath, r.Sheet, r.Received, r.BatchKey, ...fc.map(c => r[c[0]])].map(v => v ?? ''));
  const widths = [26, 44, 10, 10, 16, 12, 20, 10, ...Array(n).fill(7), 12, 46, 40, 7, 20, 12, ...fc.map(() => 18)];
  return { n, head, rows, widths };
};
/* every Excel export carries an About sheet, so the file says where it came from */
API.aboutSheet = (what, count) => ({ name: 'About', head: ['ExtractIQ', ''], widths: [22, 60], rows: [['Exported from', 'ExtractIQ'], ['Export', what], ['Records', count], ['Exported on', new Date().toLocaleString()], ['Developed by', 'Jaison Pallivilayil Raju'], ['Owner', 'Jaison Pallivilayil Raju']] });
/* a small box with a bar, so a long export shows what it is doing */
API.xprog = title => {
  const box = document.createElement('div'); box.className = 'mo show';
  box.innerHTML = `<div class="panel" style="width:min(440px,100%);display:grid;gap:12px"><h3 style="margin:0">${esc(title)}</h3><div style="height:8px;border-radius:6px;background:rgba(0,0,0,.08);overflow:hidden"><i id="xpb" style="display:block;height:100%;width:3%;background:var(--g,#2f7d4f);transition:width .25s"></i></div><p class="sample" id="xpt" style="margin:0">Starting…</p><div class="row" id="xpa" style="display:none"><button class="btn pri" id="xpc">Close</button></div></div>`;
  document.body.appendChild(box);
  const nap = ms => new Promise(r => setTimeout(r, ms));
  return {
    async set(t, f) { const b = box.querySelector('#xpb'), x = box.querySelector('#xpt'); if (x) x.textContent = t; if (b && f != null) b.style.width = Math.round(f * 100) + '%'; await nap(60); },
    async done(t) { const b = box.querySelector('#xpb'), x = box.querySelector('#xpt'); if (b) b.style.width = '100%'; if (x) x.textContent = t; await nap(1400); box.remove(); },
    fail(t) { const x = box.querySelector('#xpt'); if (x) { x.textContent = t; x.style.color = 'var(--red)'; } const a = box.querySelector('#xpa'); if (a) a.style.display = ''; box.querySelector('#xpc').onclick = () => box.remove(); },
    close() { box.remove(); }
  };
};
API.exportRegDb = async kind => {
  if (kind === 'all') return API.exportRegAll();
  const R = regDbRows(); if (!R.length) { toast('Nothing to export'); return; }
  const label = { xlsx: 'Excel', csv: 'CSV', pdf: 'PDF' }[kind], pr = API.xprog(`Exporting ${R.length} drawings to ${label}`);
  try {
    await pr.set('Collecting the register rows…', .15);
    const T = API.regTable(R), base = `ExtractIQ_saved_register_${stamp()}`;
    let blob, name, type;
    if (kind === 'csv') { await pr.set('Writing the CSV file…', .6); name = base + '.csv'; type = 'text/csv;charset=utf-8'; blob = X.csv(T.head, T.rows); }
    else if (kind === 'pdf') {
      await pr.set('Laying out the PDF pages…', .6);
      const head = ['Drawing Number', 'Title', 'Rev', 'Stage', 'Discipline', 'Sheet type', 'Levels', 'Revs', ...Array.from({ length: T.n }, (_, i) => 'R' + (i + 1)), 'File', 'PDF path', 'Sheet', 'Received', 'Batch'];
      const rows = R.map(r => [r.DrawingNumber, r.Title, r.LatestRevision, r.LatestStage, r.Discipline || r.DisciplineCode, r.SheetTypeCode, r.Levels, r.IssueCount, ...Array.from({ length: T.n }, (_, i) => r['R' + (i + 1)] || ''), r.FileName, r.PdfPath, r.Sheet, r.Received, r.BatchKey].map(v => v ?? ''));
      const w = [2.3, 3.4, .6, .7, 1.1, .8, 1.2, .5, ...Array(T.n).fill(.55), 2.2, 2.6, .5, 1.4, .8];
      name = base + '.pdf'; type = 'application/pdf';
      blob = X.pdf('ExtractIQ · Saved drawing register', `${R.length} drawings · exported ${new Date().toLocaleString()}`, head, rows, w);
    } else { await pr.set('Writing the Excel workbook…', .6); const x = X.xlsx([{ name: 'Register', head: T.head, rows: T.rows, widths: T.widths }, API.aboutSheet('Saved register', R.length + ' drawings')]); name = base + '.xlsx'; type = x.type; blob = x; }
    await pr.set('Downloading ' + name + '…', .9);
    download(name, kind === 'csv' ? blob : [blob], type);
    await pr.done(`Downloaded ${name} · ${R.length} drawings`);
    toast(`${R.length} drawings exported to ${label}`);
  } catch (e) { pr.fail('Could not export: ' + (e && e.message || e)); }
};
/* everything saved for the pages in the register: the register table, documents with the PDF details, pages, fields, revisions,
   full text, every word and text line with its position, fonts, annotations, vector lines and the templates. One workbook. */
API.exportRegAll = async () => {
  if (!API.on) { toast('Not connected to the local server'); return; }
  const pr = API.xprog('Exporting all register data');
  try {
    await pr.set('Loading the register pages and their text positions from the server…', .1);
    const list = await API.req('GET', '/pages?register=true');
    if (!list.length) { pr.close(); toast('Nothing saved in the register yet'); return; }
    const R = [];
    for (const x of list) { const pg = pageById(x.id) || API.hydrate(x); if (pg) R.push(pg); }
    await pr.set(`Loading the PDF details of ${R.length} pages…`, .4);
    await API.ensureRaw(R);
    const rows = regDbRows(), T = API.regTable(rows.length ? rows : (RG.rows || []));
    pr.close();
    exportDB(R, [API.aboutSheet('All register data', R.length + ' pages'), { name: 'register', head: T.head, rows: T.rows, widths: T.widths }]);
  } catch (e) { pr.fail('Could not load the register data: ' + (e && e.message || e)); }
};

/* ---------- Settings > Drawing rules ---------- */
const RU_DEF = {
  numberformats: { label: 'Drawing numbers', key: null, note: 'Each format is a .NET regular expression with named parts: project, discipline, zone, series, sheet, suffix. The first format that fits (highest priority) splits the number.', cols: [['Name', 'Name', 150], ['Pattern', 'Pattern', 460, 'mono'], ['Example', 'Example', 200, 'mono'], ['Priority', 'Priority', 70, 'int'], ['IsActive', 'On', 40, 'bool']] },
  disciplines: { label: 'Disciplines', key: 'Code', note: 'The discipline code in the drawing number, and words in titles that suggest the discipline (used to flag a title that reads like another discipline).', cols: [['Code', 'Code', 70, 'mono'], ['Name', 'Name', 180], ['TitleKeywords', 'Title words (separate with |)', 520]] },
  sheettypes: { label: 'Sheet types', key: 'Code', note: 'Worked out from the title. When several fit, the highest priority wins (a SECTION DETAIL is a detail).', cols: [['Code', 'Code', 100, 'mono'], ['Name', 'Name', 180], ['TitleKeywords', 'Title words (separate with |)', 460], ['Priority', 'Priority', 70, 'int']] },
  stages: { label: 'Stages', key: 'Code', note: 'Stage words as printed in the title block. A construction stage with a preliminary revision code (or the other way round) is flagged.', cols: [['Code', 'Code', 100, 'mono'], ['Name', 'Name', 180], ['Keywords', 'Printed as (separate with |)', 360], ['StageRank', 'Order', 60, 'int'], ['IsForConstruction', 'Construction', 80, 'bool']] },
  revisionprefixes: { label: 'Revision codes', key: 'Prefix', note: 'The letter in front of the revision number orders the series: P03 < T01 < C01. Leave the prefix empty for plain numbers 00, 01, 02.', cols: [['Prefix', 'Prefix', 70, 'mono'], ['Meaning', 'Meaning', 260], ['StageRank', 'Order', 60, 'int']] },
  checkcodes: { label: 'Checks', key: 'Code', note: 'Every check with its weight in the "Needs attention first" order. Info checks never stop a page being auto-accepted. Turn a check off to stop it being raised.', cols: [['Code', 'Code', 150, 'mono'], ['Severity', 'Severity', 80], ['AttentionRank', 'Rank', 60, 'int'], ['ShortNote', 'Note on the list', 360], ['Stage', 'Where', 100], ['IsActive', 'On', 40, 'bool']] },
  scales: { label: 'Scales' }
};
API.rulesHTML = () => { setTimeout(API.paintRules); return `<p class="sub">Drawing intelligence runs on the local server after each page is saved. Change a rule, save it, and every page is checked again.</p><div class="seg" id="ruTabs">${Object.entries(RU_DEF).map(([k, d]) => `<button data-rutab="${k}" class="${RU.tab === k ? 'on' : ''}">${d.label}</button>`).join('')}</div><div id="ruBody" style="margin-top:12px"><p class="sample">Loading the rules…</p></div>`; };
API.paintRules = async () => {
  const el = $('#ruBody'); if (!el) return;
  if (!API.on) { el.innerHTML = '<p class="sample">The local server is not connected, so the rules cannot be shown.</p>'; return; }
  if (!RU.data) { try { RU.data = await API.req('GET', '/rules'); } catch (e) { el.innerHTML = `<p class="sample" style="color:var(--red)">The rules could not be loaded: ${esc(e.message)}</p>`; return; } }
  if (!$('#ruBody')) return;
  const foot = `<div class="row" style="margin-top:12px"><button class="btn pri" id="ruSave" ${RU.busy ? 'disabled' : ''}>Save and check all pages again</button><button class="btn" id="ruReload">Undo changes</button><span class="sample" id="ruMsg"></span></div>`;
  if (RU.tab === 'scales') {
    el.innerHTML = `<div class="panel pgrp" style="max-width:680px"><label>Standard scales (1:n), separated by |<input id="ruScales" value="${esc(RU.data.scales || '')}"><small>A scale that is not in this list is flagged as information only. NTS and AS SHOWN are always accepted.</small></label></div>${foot}`;
    return;
  }
  const D = RU_DEF[RU.tab], rows = RU.data[RU.tab] || [];
  const cell = (r, i, c) => { const v = r[c[0]]; if (c[3] === 'bool') return `<td><input type="checkbox" data-ru="${i}|${c[0]}" ${v ? 'checked' : ''} aria-label="${c[1]}"></td>`; return `<td><input data-ru="${i}|${c[0]}" value="${esc(v ?? '')}" class="${c[3] === 'mono' ? 'mono' : ''}" style="width:${c[2]}px" ${c[3] === 'int' ? 'inputmode="numeric"' : ''} aria-label="${c[1]}"></td>`; };
  const test = RU.tab === 'numberformats' ? `<div class="panel" style="margin-top:12px;display:grid;gap:8px"><label class="sample">Try a drawing number<input id="ruTest" class="mono" value="${esc(RU.test)}" placeholder="e.g. 22017-AR-APT-02-100-00" style="width:100%;margin-top:4px"></label><div id="ruTestOut" class="sample"></div></div>` : '';
  el.innerHTML = `<p class="sample" style="margin:0 0 10px">${D.note}</p><div class="panel" style="padding:6px 10px"><div class="tw set"><table class="fdt"><thead><tr>${D.cols.map(c => `<th>${c[1]}</th>`).join('')}<th></th></tr></thead><tbody>${rows.map((r, i) => `<tr>${D.cols.map(c => cell(r, i, c)).join('')}<td><button class="ic" data-rudel="${i}" aria-label="Remove row" title="Remove">✕</button></td></tr>`).join('')}</tbody></table></div><button class="btn sm" data-ruadd="1" style="margin:8px 0 4px">+ Add row</button></div>${test}${foot}`;
  API.ruTest();
};
API.ruTest = () => {
  const o = $('#ruTestOut'); if (!o) return; const v = RU.test.trim().toUpperCase();
  if (!v) { o.textContent = 'Type a number to see which format fits and how it is split.'; return; }
  const fs = (RU.data.numberformats || []).filter(f => f.IsActive).slice().sort((a, b) => (b.Priority || 0) - (a.Priority || 0));
  for (const f of fs) { let rx; try { rx = new RegExp(f.Pattern, 'i'); } catch (e) { continue; } const m = v.match(rx); if (m) { o.innerHTML = `Fits <b>${esc(f.Name)}</b>: ${Object.entries(m.groups || {}).filter(([, x]) => x).map(([k, x]) => `${esc(k)} <b class="mono">${esc(x)}</b>`).join(' · ') || 'no named parts'}`; return; } }
  o.innerHTML = '<span style="color:var(--red)">No format fits this number.</span>';
};
API.saveRules = async () => {
  RU.busy = true; const msg = t => { const m = $('#ruMsg'); if (m) m.textContent = t; };
  try {
    msg('Saving…');
    if (RU.tab === 'scales') { const r = await API.req('PUT', '/rules/scales', { value: ($('#ruScales') || {}).value || '' }); RU.data.scales = r.value; }
    else await API.req('PUT', '/rules/' + RU.tab, RU.data[RU.tab]);
    msg('Checking every page again…');
    const r = await API.req('POST', '/rules/rerun');
    if (RU.tab === 'checkcodes') { const cfg = await API.req('GET', '/config'); API.checks = Object.fromEntries((cfg.checks || []).map(c => [c.code, c])); }
    RU.data = null; await API.refreshIntel();
    toast(`Rules saved. ${r.pages} page${r.pages === 1 ? '' : 's'} checked again.`);
  } catch (e) { msg(''); toast('Not saved: ' + e.message); }
  finally { RU.busy = false; if ($('#ruBody')) API.paintRules(); }
};
API.refreshIntel = async () => {
  const list = await API.req('GET', '/pages/intel'), byId = new Map(list.map(x => [x.id, x]));
  for (const p of S.pages) { const x = byId.get(p.id); if (x) API.apply(p, x); }
  RG.rows = null;
};

/* ---------- events for the new parts ---------- */
view.addEventListener('click', e => {
  const t = e.target.closest('[data-regsrc],[data-rdw],[data-rutab],[data-ruadd],[data-rudel],#rdbX,#rdbP,#rdbA,#rdbC,#rdbR,#ruSave,#ruReload'); if (!t) return;
  const d = t.dataset;
  if (d.regsrc) { RG.src = d.regsrc; if (d.regsrc === 'db') RG.rows = null; render(); return; }
  if (d.rdw) { API.regHistory(+d.rdw); return; }
  if (d.rutab) { RU.tab = d.rutab; document.querySelectorAll('#ruTabs button').forEach(b => b.classList.toggle('on', b === t)); API.paintRules(); return; }
  if (d.ruadd) { const D = RU_DEF[RU.tab], o = {}; D.cols.forEach(c => o[c[0]] = c[3] === 'bool' ? true : c[3] === 'int' ? 10 : ''); (RU.data[RU.tab] = RU.data[RU.tab] || []).push(o); API.paintRules(); return; }
  if (d.rudel != null) { RU.data[RU.tab].splice(+d.rudel, 1); API.paintRules(); return; }
  if (t.id === 'rdbX') API.exportRegDb('xlsx');
  if (t.id === 'rdbC') API.exportRegDb('csv');
  if (t.id === 'rdbP') API.exportRegDb('pdf');
  if (t.id === 'rdbA') API.exportRegDb('all');
  if (t.id === 'rdbR') { RG.rows = null; API.paintRegDb(); }
  if (t.id === 'ruSave') API.saveRules();
  if (t.id === 'ruReload') { RU.data = null; API.paintRules(); }
});
view.addEventListener('input', e => {
  const t = e.target;
  if (t.id === 'rdq') { RG.q = t.value; API.paintRegDb(); return; }
  if (t.id === 'ruTest') { RU.test = t.value; API.ruTest(); return; }
  if (t.dataset && t.dataset.ru) { const [i, k] = t.dataset.ru.split('|'), c = RU_DEF[RU.tab].cols.find(x => x[0] === k); RU.data[RU.tab][+i][k] = c[3] === 'bool' ? t.checked : c[3] === 'int' ? (t.value.trim() === '' ? null : +t.value) : t.value; if (RU.tab === 'numberformats') API.ruTest(); }
});
view.addEventListener('change', e => { const t = e.target; if (t.id === 'rdw') { RG.win = t.value; API.paintRegDb(); return; } if (t.id === 'rdbt') { RG.bt = t.value; API.paintRegDb(); return; } if (t.id === 'rds') { RG.sort = t.value; API.paintRegDb(); return; } if (t.type === 'checkbox' && t.dataset && t.dataset.ru) { const [i, k] = t.dataset.ru.split('|'); RU.data[RU.tab][+i][k] = t.checked; } });
mo.addEventListener('click', e => { const b = e.target.closest('[data-rhopen]'); if (b) { e.stopPropagation(); openPage(+b.dataset.rhopen); } });

/* a re-upload replaced a stored document: drop its pages here (the server already removed them and their register entries) */
API.dropDoc = docId => {
  const old = S.pages.filter(p => p.docId === docId); if (!old.length) return;
  const gone = new Set(old.map(p => p.id));
  for (let i = S.pages.length - 1; i >= 0; i--) if (gone.has(S.pages[i].id)) S.pages.splice(i, 1);
  old.forEach(p => { API.sent.delete(p.id); API.full.delete(p.id); API.linesSent.delete(p.id); API.failed.delete(p.id); if (p.docKey) { fileRefs.delete(p.docKey); docCache.delete(p.docKey); } });
  if (gone.has(WS.sel)) { WS.sel = null; WS.shownSel = null; }
  RG.rows = null; RG.gaps = null; RG.sum = null;
};

/* Clear the workspace: removes the pages of the batch shown (or of every batch) so a new set can be uploaded.
   On the server it also removes their register entries and stored PDFs. Templates, rules and settings stay. */
API.clearWorkspace = async () => {
  if (UP.running) { toast('Wait for the upload to finish first'); return; }
  const b = curBatch(), all = b === 'all';
  const ps = all ? S.pages.slice() : S.pages.filter(p => p.batch === b);
  if (!ps.length) { toast('Nothing to clear'); return; }
  const ver = ps.filter(p => p.status === 'Verified' && p.docId).length, n = ps.length, pl = k => `${k} page${k === 1 ? '' : 's'}`;
  if (!confirm(`Clear ${all ? 'ALL batches' : 'batch ' + b} from the workspace?\n\n${pl(n)} will be cleared.` +
    (API.on && ver ? `\n${pl(ver)} already saved to the register stay in the register with all their data.` : '') +
    '\nTemplates, drawing rules and settings are kept.')) return;
  if (API.on) {                                   // anything verified but not yet saved must reach the server first
    for (let k = 0; k < 20 && API.pending(); k++) { await API.flush(); await new Promise(r => setTimeout(r, 150)); }
    if (API.pending()) { toast('Pages are still being saved. Try again in a moment.'); return; }
  }
  while (API.busy) await new Promise(r => setTimeout(r, 100));   // let a running save finish first
  API.busy = true;
  try {
    let res = null;
    if (API.on) { API.show('saving', 'Clearing…'); res = await API.req('POST', '/workspace/clear', { batch: all ? null : b }); }
    const gone = new Set(ps.map(p => p.id));
    for (let i = S.pages.length - 1; i >= 0; i--) if (gone.has(S.pages[i].id)) S.pages.splice(i, 1);
    ps.forEach(p => { API.sent.delete(p.id); API.full.delete(p.id); API.linesSent.delete(p.id); API.failed.delete(p.id); if (p.docKey) { fileRefs.delete(p.docKey); docCache.delete(p.docKey); } });
    for (let i = S.batches.length - 1; i >= 0; i--) if (all || S.batches[i].id === b) { API.batchSent.delete(S.batches[i].id); S.batches.splice(i, 1); }
    WS.sel = null; WS.shownSel = null; WS.batch = 'latest'; RG.rows = null; RG.gaps = null; RG.sum = null; RG.bt = '';
    const kept = res ? res.kept : 0;
    S.log.unshift([`Cleared ${all ? 'the workspace' : 'batch ' + b}: ${pl(n)}${kept ? `, ${pl(kept)} stay in the register` : ''}`, 'ExtractIQ', now()]);
    if (API.on) API.show('ok');
    render();
    toast(`Workspace cleared · ${pl(n)}${kept ? `, ${kept} kept in the register` : ''}. You can upload a new set.`);
  } catch (e) {
    API.show('err', 'Not cleared: ' + e.message);
    toast('Not cleared: ' + e.message);
  } finally { API.busy = false; }
};

/* the middle (preview) panel of the workspace can be collapsed, so the list and the data panel get its room */
API.midOff = () => { try { return localStorage.getItem('xiq.midOff') === '1'; } catch (e) { return false; } };
API.toggleMid = btn => {
  const off = !API.midOff();
  try { localStorage.setItem('xiq.midOff', off ? '1' : '0'); } catch (e) { }
  const ws = $('#ws'); if (ws) ws.classList.toggle('nov', off);
  if (btn) { btn.textContent = off ? 'Show middle panel' : 'Hide middle panel'; }
  if (!off && typeof paintPreview === 'function') { try { paintPreview(); } catch (e) { } }
};
