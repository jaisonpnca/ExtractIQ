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
const RG = { rows: null, gaps: null, sum: null, q: '', win: '', tf: {}, sk: 'Received', sd: -1 };
const RU = { tab: 'numberformats', data: null, busy: false, test: '' };

/* every request has a time limit (longer ones pass ms): a stalled server must not leave API.busy set for ever, which would stop autosave */
API.req = async (method, path, body, isForm, ms) => {
  const ac = new AbortController(), tm = setTimeout(() => ac.abort(), ms || (method === 'GET' && path.startsWith('/pages') ? 600000 : 120000));
  try { return await API.reqCore(method, path, body, isForm, ac.signal); }
  catch (e) { if (e && e.name === 'AbortError') throw new Error('the local server did not answer in time'); throw e; }
  finally { clearTimeout(tm); }
};
API.reqCore = async (method, path, body, isForm, signal) => {
  const o = { method, headers: {}, signal };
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
  const L = { ok: 'Saved on the local server', saving: 'Saving…', off: 'Not connected: nothing is saved', err: 'Not saved: retrying', load: 'Loading from the local server…' };
  const el = document.getElementById('srv'); if (!el) return;
  el.className = 'srv ' + st; el.title = msg || L[st];
  el.innerHTML = `<i></i><span class="lbl">${esc(msg || L[st])}</span>`;
};

API.remoteFile = (id, name, size) => ({
  name: name || 'document.pdf', size: size || 0, _remote: true, url: API.url + '/documents/' + id + '/pdf',
  arrayBuffer() { return fetch(this.url).then(r => { if (!r.ok) { const e = new Error(r.status === 404 ? 'This PDF was not kept on the server. Drop the file again to see the sheet.' : 'The stored PDF could not be loaded (' + r.status + ')'); e.notStored = r.status === 404; throw e; } return r.arrayBuffer(); }); }
});

/* what is saved for a page (everything except words and raw data, which go once) */
const API_SKIP = new Set(['words', 'raw', 'cellLines', 'thumb', 'thumbErr', 'docMeta', 'fullText', 'normText', 'sflags', 'intel', 'inReg', 'real', 'docKey']);
API.state = p => { const o = {}; for (const k in p) if (!API_SKIP.has(k)) o[k] = p[k]; return o; };
API.sig = p => [p.status, p.tplId, p.score, p.minConf, p.forceTpl || '', p.cellRead || 0, p.projNum || '', p.revsManual ? 1 : 0,
  JSON.stringify(p.fields), JSON.stringify(p.revs), JSON.stringify(p.flags), p.mkRead || 0, JSON.stringify(p.markups || 0)].join('\u0001');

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
  /* a slow first connection after the server starts, or a load that meets uploads being saved, can fail once: try again before giving up */
  const tries = async (what, fn) => { for (let i = 1; ; i++) { try { return await fn(); } catch (e) { if (i >= 4) throw e; API.show('load', `Loading from the local server… (${what}, try ${i + 1} of 4)`); await new Promise(r => setTimeout(r, 800 * i)); } } };
  try { await tries('server', async () => { const h = await API.req('GET', '/health'); if (!h.ok) throw new Error(h.error || 'the database could not be reached'); }); }
  catch (e) {
    API.on = false; API.show('off');
    setTimeout(() => toast('The local server or its database is not reachable, so nothing will be saved. Reload the page to try again. ' + e.message), 400);
    return;
  }
  try {
    const [cfg, list] = await tries('data', () => Promise.all([API.req('GET', '/config'), API.req('GET', '/pages')]));
    API.on = true;
    S.ws = 'ExtractIQ';   /* the brand name, whatever the database setting says */
    S.fieldDefs.splice(0, S.fieldDefs.length, ...cfg.fieldDefs);
    S.templates.splice(0, S.templates.length, ...cfg.templates);
    Object.assign(S.revCfg, cfg.revCfg);
    S.batches.splice(0, S.batches.length, ...cfg.batches);
    seq = Math.max(seq, cfg.nextId || 1);
    API.batchFloor = cfg.maxBatchNo || 0;
    S.templates.forEach(t => API.tplSent.set(t.id, JSON.stringify(t)));
    API.fdSent = JSON.stringify(S.fieldDefs); API.rvSent = JSON.stringify(S.revCfg);
    S.batches.forEach(b => API.batchSent.set(b.id, JSON.stringify(b)));
    API.loadMeasure(cfg.measure);
    for (const x of list) { const p = API.hydrate(x); if (p) S.pages.push(p); }
    API.mapTruth();
    S.pages.forEach(p => API.sent.set(p.id, API.sig(p)));
    seq = S.pages.reduce((m, p) => Math.max(m, p.id + 1), S.templates.reduce((m, t) => Math.max(m, (+t.id || 0) + 1), seq));
    S.log.unshift([`Loaded ${S.pages.length} page${S.pages.length === 1 ? '' : 's'} and ${S.templates.length} template${S.templates.length === 1 ? '' : 's'} from the local server`, 'ExtractIQ', now()]);
    API.show('ok');
  } catch (e) {
    API.on = false; API.show('off', 'Could not load: ' + e.message);
    setTimeout(() => toast('Loading from the local server failed, so nothing will be saved. Reload the page to try again. ' + e.message), 400);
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
    for (const id of [...API.tplSent.keys()]) if (!S.templates.some(t => t.id === id)) { API.show('saving'); await API.req('DELETE', '/templates/' + id).catch(e => { if (!/not found|404/i.test(String(e && e.message))) throw e; }); API.tplSent.delete(id); }   // deleted in the app
    if (API.measureOn) { const s = JSON.stringify(S.synonyms); if (s !== API.synSent) { await API.req('PUT', '/synonyms', API.synRows(S.synonyms)); API.synSent = s; } }   // e.g. synonyms merged by a template import

    const changed = [];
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
        if (c.full) { API.full.add(c.p.id); c.p.raw = null; }   // saved: the raw PDF items are loaded back from the server when needed (memory)
        if (c.pl.cellLines) API.linesSent.add(c.p.id);
        if (API.apply(c.p, r)) changed.push(c.p);
      }
      API.repaintAll(changed); changed.length = 0;
    }
    if (todo.length) { RG.rows = null; if (location.hash === '#register' && API.on) API.paintRegDb(); }
    API.show(err ? 'err' : 'ok', err ? 'Some pages were not saved: ' + err : undefined);
  } catch (e) {
    API.show('err', 'Not saved: ' + e.message + ' · retrying');
  } finally { API.busy = false; }
};

/* the server's checks and drawing info come back with every save */
/* the server's checks and drawing info come back with every save; true when something changed (the caller repaints once) */
API.apply = (p, r) => {
  const before = JSON.stringify([p.sflags || [], p.intel || null, !!p.inReg]);
  p.sflags = r.sflags || []; p.intel = r.intel || null; p.inReg = !!r.inRegister;
  if (before === JSON.stringify([p.sflags, p.intel, p.inReg])) return false;
  if (p.status !== 'Verified') ENG.checks(p, CTX());
  return true;
};
API.repaintAll = ps => {
  if (!ps.length) return;
  badges();
  if (!$('#ws')) return;
  ps.forEach(p => updateItem(p)); paintChips();
  if (ps.some(p => p.id === WS.sel) && !($('#wsd') && $('#wsd').contains(document.activeElement))) paintData();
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
  /* one summary per drop. A file dropped again into the same batch (the workspace) is skipped by the server and keeps its pages
     and edits; after Clear workspace it comes in a new batch and replaces the earlier copy (register sheets stay until accepted). */
  readFiles = async files => {
    if (UP.running) return _readFiles(files);   // joins the files being read; the summary at the end covers every drop
    API.dup = []; API.rep = [];
    await _readFiles(files);
    API.mapTruth();
    const d = API.dup.length, r = API.rep.length, ex = [];
    if (d) ex.push(`${d} already in this batch, skipped`);
    if (r) ex.push(`${r} replaced an earlier copy`);
    if (ex.length) {
      UP.extra = ex.concat(UP.extra ? [UP.extra] : []).join(' · '); schedWs();
      toast(`${UP.note} · ${UP.extra}${d ? ': ' + API.dup.slice(0, 2).join(', ') + (d > 2 ? '…' : '') : ''}${r ? '. Sheets already in the register stay there until you accept the new ones.' : ''}`);
    }
    API.kick();
  };
  const _openRaw = openRaw;
  openRaw = async p => { if (p && !p.raw) await API.ensureRaw([p]); _openRaw(p); };
  const _dlPages = dlPages;
  dlPages = async (ps, name) => { await API.ensureRaw(ps); _dlPages(ps, name); };
  const _exportDB = exportDB;
  exportDB = async (RR, extra) => { await API.ensureRaw((RR || S.pages).filter(p => !p._light)); _exportDB(RR, extra); };
  /* register pages listed without their words (p._light = word count) are counted from the server's word count */
  const _dbEstimate = dbEstimate;
  dbEstimate = R => {
    const L = R.filter(p => p._light); if (!L.length) return _dbEstimate(R);
    const e = _dbEstimate(R.filter(p => !p._light)), w = L.reduce((a, p) => a + p._light, 0);
    return { words: e.words + w, text_lines: e.text_lines + Math.round(w * 0.35), text_items: e.text_items + Math.round(w * 0.8), vector_lines: e.vector_lines + L.reduce((a, p) => a + (p.cellLines ? p.cellLines.h.length + p.cellLines.v.length : 0), 0), approx: true };
  };
  /* the same tables, built 25 pages at a time: each group's words and raw PDF data are loaded, written into the tables and let go */
  const _buildDB = buildDB;
  buildDB = async (R, inc) => {
    if (!R.some(p => p._light)) return _buildDB(R, inc);
    const T = {}, prog = window.XPROG, seen = new Set(), N = 25;
    try {
      for (let i = 0; i < R.length; i += N) {
        const C = R.slice(i, i + N), L = C.filter(p => p._light);
        if (L.length) {
          const list = await API.req('GET', '/pages?keys=' + L.map(p => p.id).join(','));
          for (const x of list) { const p = L.find(q => q.id === x.id); if (p) { p.words = Array.isArray(x.words) ? x.words : []; finishPage(p); } }
        }
        await API.ensureRaw(C);
        window.XPROG = (n, t) => prog && prog(i + n, R.length);
        const t = await _buildDB(C, inc);
        for (const k in t) {
          if (k === 'templates' || k === 'template_boxes') { T[k] = t[k]; continue; }
          const dst = T[k] || (T[k] = []);
          for (const row of t[k]) { if (k === 'documents') { if (seen.has(row[0])) continue; seen.add(row[0]); } dst.push(row); }
        }
        for (const p of L) { p.words = []; p.raw = null; p.fullText = ''; p.normText = ''; }
        if (prog) prog(Math.min(i + N, R.length), R.length);
      }
    } finally { window.XPROG = prog; }
    return T;
  };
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
API.regDbHTML = tog => `<div class="wrap full"><div class="vh"><div><h1>Register</h1></div><div class="row">${tog}<div class="seg xp"><span>Export</span><button id="rdbX">Excel</button><button id="rdbP">PDF</button><button id="rdbC">CSV</button><button id="rdbA" title="Register, PDF details, every word and its position, fields, revisions, templates: one workbook">All data</button></div><button class="btn sm" id="rdbR">Refresh</button></div></div>
  <div class="flt"><input id="rdq" placeholder="Filter by number, title, discipline, sheet type, level or batch" value="${esc(RG.q)}" aria-label="Filter">
    <select class="sel" id="rdw" aria-label="Received">${[['', 'Any time'], ['24h', 'Last 24 hours'], ['7d', 'Last 7 days']].map(([v, l]) => `<option value="${v}" ${RG.win === v ? 'selected' : ''}>Received: ${l}</option>`).join('')}</select>
<span id="rdtiles" class="rdsel"></span></div>
  <div class="sample" id="rdbS" style="margin:0 0 10px"></div>
  <div class="panel" style="padding:6px 10px"><div class="tw regw"><table class="regt nb"><thead id="rdh"></thead><tbody id="rdb"><tr><td style="padding:20px;color:var(--mute)">Loading…</td></tr></tbody></table></div></div>
  </div>`;
const RCOLS = [['DrawingNumber', 'Drawing Number', 'mono nw'], ['Title', 'Title', ''], ['LatestRevision', 'Latest rev', 'nw'], ['LatestStage', 'Stage', 'nw'], ['Discipline', 'Discipline', 'nw'], ['SheetTypeCode', 'Sheet type', 'nw'], ['TemplateName', 'Template', 'nw'], ['Levels', 'Levels', 'nw'], ['IssueCount', 'Revisions received', 'n'], ['Markups', 'Markups', 'n'], ['FileName', 'File', ''], ['PdfPath', 'PDF path', ''], ['Sheet', 'Sheet', 'nw'], ['Received', 'Received', 'nw'], ['BatchKey', 'Batch', 'nw']];
/* the server sends UTC times without a Z */
const utcDate = s => s ? new Date(/(Z|[+-]\d\d:?\d\d)$/i.test(String(s)) ? s : s + 'Z') : null;
const fmtRecv = s => { const d = utcDate(s); return d && !isNaN(d) ? d.toLocaleString([], { day: '2-digit', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' }) : ''; };
const RWIN = { '24h': 864e5, '7d': 7 * 864e5 };
const lvTxt = j => {
  let L; try { L = JSON.parse(j || '[]') || []; } catch (e) { return ''; }
  const out = []; let a = null, b = null;
  const flush = () => { if (a != null) out.push(a === b ? String(a) : b === a + 1 ? a + ', ' + b : a + '–' + b); a = b = null; };
  for (const v of L) { const n = /^\d+$/.test(String(v)) ? +v : null; if (n != null && b != null && n === b + 1) { b = n; continue; } flush(); if (n != null) a = b = n; else out.push(String(v)); }
  flush(); return out.join(', ');
};
/* filter dropdowns beside the search box; each count allows for the other filters chosen */
const RTILES = [['Discipline', r => r.Discipline || r.DisciplineCode || 'Unknown'], ['Stage', r => r.LatestStage || 'No stage'], ['Sheet type', r => r.SheetTypeCode || 'Unknown'],
  ['Template', r => r.TemplateName || 'No template'], ['Batch', r => r.BatchKey || 'No batch']];
const regBase = () => {
  const q = RG.q.trim().toLowerCase(), since = RWIN[RG.win] ? Date.now() - RWIN[RG.win] : 0;
  return (RG.rows || []).filter(r => (!since || r._t >= since) && (!q || r._q.includes(q)));
};
const regTiles = (R, skip) => R.filter(r => RTILES.every(([g, fn]) => g === skip || !RG.tf[g] || fn(r) === RG.tf[g]));
const regSort = R => {
  const k = RG.sk || 'Received', dir = RG.sd || 1, none = v => v == null || v === '';
  const key = k === 'Received' ? r => (r._t || null) : k === 'IssueCount' || k === 'Sheet' ? r => (none(r[k]) ? null : +r[k]) : r => (none(r[k]) ? null : String(r[k]));
  return R.map(r => [key(r), r]).sort((a, b) => {
    const x = a[0], y = b[0]; if (none(x) || none(y)) return none(x) === none(y) ? 0 : none(x) ? 1 : -1;   // empty values always last
    return dir * (typeof x === 'number' && typeof y === 'number' ? x - y : x.localeCompare(y, undefined, { numeric: true, sensitivity: 'base' }));
  }).map(a => a[1]);
};
const regDbRows = () => regSort(regTiles(regBase()));
/* every field read from the latest sheet becomes a column (Scale, Drawn by, Client, …) */
const rcols = () => RCOLS.concat(RG.fcols || []).filter(c => !(RG.hide && RG.hide.has(c[0])));
API.regPrep = () => {
  const skip = new Set(['drawing number', 'title', 'revision', 'stage', 'revision history']), by = {}, order = [];
  (RG.fl || []).forEach(x => {
    let v = x.Value; if (v == null && x.ValuesJson) { try { v = (JSON.parse(x.ValuesJson) || []).join('\n'); } catch (e) { v = ''; } }
    (by[x.PageId] = by[x.PageId] || {})[x.FieldName] = v ?? '';
    if (!skip.has(String(x.FieldName).toLowerCase()) && !order.includes(x.FieldName)) order.push(x.FieldName);
  });
  RG.fb = by; RG.fcols = order.map(n => ['F:' + n, n, 'nw']);
  const cs = rcols();
  RG.rows = (RG.rows || []).map(r => {
    const x = { ...r, Markups: r.Markups || '', Levels: lvTxt(r.LevelsJson), Sheet: r.PageNo ?? '', PdfPath: r.RelativePath || r.FileName || '', Received: fmtRecv(r.LastIssuedUtc), _t: r.LastIssuedUtc ? +utcDate(r.LastIssuedUtc) : 0 };
    RG.fcols.forEach(c => { x[c[0]] = (by[r.LatestPageId] || {})[c[1]] ?? ''; });
    x._q = cs.map(c => x[c[0]] ?? '').join(' ').toLowerCase();
    return x;
  });
  RG.hide = new Set(RCOLS.concat(RG.fcols).slice(3).map(c => c[0]).filter(k => RG.rows.length && RG.rows.every(r => r[k] == null || r[k] === '' || (k === 'PdfPath' && r.PdfPath === r.FileName))));
  RG.issues = RG.rows.reduce((n, r) => n + (+r.IssueCount || 0), 0);
};
const regDbN = R => { let n = 0; R.forEach(r => { for (let i = 15; i >= 1; i--) if (r['R' + i]) { n = Math.max(n, i); break; } }); return n; };
API.paintRegDb = async () => {
  const body = $('#rdb'); if (!body) return;
  if (!RG.rows) {
    try { [RG.rows, RG.gaps, RG.fl] = await Promise.all([API.req('GET', '/register'), Promise.resolve([]), API.req('GET', '/register/fields').catch(() => [])]); API.regPrep(); }
    catch (e) { body.innerHTML = `<tr><td style="padding:20px;color:var(--red)">The register could not be loaded: ${esc(e.message)}</td></tr>`; return; }
    if (!$('#rdb')) return;
  }
  const base = regBase();
  {
    $('#rdtiles').innerHTML = RTILES.map(([g, fn]) => {
      const m = new Map(); regTiles(base, g).forEach(r => { const v = fn(r); m.set(v, (m.get(v) || 0) + 1); });
      if (RG.tf[g] && !m.has(RG.tf[g])) m.set(RG.tf[g], 0);
      const vals = [...m.entries()].sort(g === 'Batch' ? (x, y) => String(y[0]).localeCompare(String(x[0]), undefined, { numeric: true }) : (x, y) => y[1] - x[1] || String(x[0]).localeCompare(String(y[0]), undefined, { numeric: true }));
      return '<select class="sel' + (RG.tf[g] ? ' on' : '') + '" data-rtile="' + esc(g) + '" aria-label="' + esc(g) + '" title="' + esc(RG.tf[g] ? g + ': ' + RG.tf[g] : g) + '"><option value="">' + esc(g) + ': All</option>' +
        vals.map(([v, c]) => '<option value="' + esc(v) + '"' + (RG.tf[g] === v ? ' selected' : '') + '>' + esc(v) + ' (' + c + ')</option>').join('') + '</select>';
    }).join('') + (Object.values(RG.tf).some(Boolean) ? '<button class="btn sm" id="rdtX">Clear filters</button>' : ''); }
  const R = regSort(regTiles(base)), n = regDbN(R), shown = R.slice(0, RG.lim || 500);
  const th = c => `<th class="${c[2] === 'n' ? 'n' : ''}${RG.sk === c[0] ? ' on' : ''}" data-rsort="${esc(c[0])}" title="Sort by ${esc(c[1])}">${esc(c[1])}${RG.sk === c[0] ? (RG.sd > 0 ? ' ▲' : ' ▼') : ''}</th>`;
  $('#rdh').innerHTML = `<tr><th class="n sn">#</th>${RCOLS.slice(0, 3).map(th).join('')}${Array.from({ length: n }, (_, i) => `<th class="rc">R${i + 1}</th>`).join('')}${rcols().slice(3).map(th).join('')}</tr>`;
  const td = (r, c) => `<td class="${c[2]}" ${c[0] === 'FileName' || c[0] === 'PdfPath' ? 'style="min-width:440px"' : ''}>${esc(r[c[0]] ?? '')}</td>`;
  $('#rdb').innerHTML = shown.map((r, ri) => `<tr data-rdw="${r.DrawingId}" style="cursor:pointer" title="Show everything read from this drawing"><td class="n sn">${ri + 1}</td>${RCOLS.slice(0, 3).map(c => td(r, c)).join('')}${(() => { const pp = pageById(r.LatestPageKey), o = pp ? oldestFirst(pp) : [], L = pp && pp.revs && pp.revs.latest; return Array.from({ length: n }, (_, i) => { const x = o[i], code = x ? x.rev : r['R' + (i + 1)]; return code ? `<td class="rc ${(x ? x === L : code === r.LatestRevision) ? 'lt' : ''}" title="${esc(x ? [x.desc, x.by].filter(Boolean).join(' · ') : '')}"><b>${esc(code)}</b><span>${esc(x ? String(x.date || '').replace(/\s+/g, '') : '')}</span></td>` : '<td class="rc"></td>'; }).join(''); })()}${rcols().slice(3).map(c => td(r, c)).join('')}</tr>`).join('')
    + (R.length > shown.length ? `<tr><td colspan="${rcols().length + n + 1}" style="padding:12px 16px"><button class="btn sm" id="rdMore">Show ${Math.min(500, R.length - shown.length)} more</button> <span class="sample">${shown.length} of ${R.length} shown</span></td></tr>` : '')
    || `<tr><td colspan="${rcols().length + n + 1}" style="color:var(--mute);padding:20px">${RG.rows.length ? 'No drawings match.' : 'Nothing saved yet. Accept pages in the Workspace and they are saved here.'}</td></tr>`;
  $('#rdbS').textContent = `${R.length} of ${RG.rows.length} drawings · ${RG.issues || 0} revisions received · R columns come from the revision table of the latest sheet`;
  const G = RG.gaps || [];
  if ($('#rdgap')) $('#rdgap').innerHTML = G.length ? `<div class="panel" style="margin-top:14px"><h3 style="margin:0 0 6px">Gaps in sheet numbers</h3><p class="sample" style="margin:0 0 8px">Sheet numbers missing between verified drawings of the same series.</p>${G.map(g => `<div class="gap"><span class="mono">${esc([g.ProjectCode, g.DisciplineCode, g.ZoneCode, g.SeriesCode].filter(Boolean).join('-'))}</span><b>${g.MissingFrom === g.MissingTo ? 'sheet ' + g.MissingFrom : 'sheets ' + g.MissingFrom + '–' + g.MissingTo}</b></div>`).join('')}</div>` : '';
};
/* a drawing of the register: the sheet beside everything read from it, and every revision received (no checks or warnings) */
API.regPopup = async (id, pageKey) => {
  const d = (RG.rows || []).find(r => r.DrawingId === id) || {}, key = pageKey || d.LatestPageKey;
  mo.classList.add('rp'); mo.dataset.rpd = id;
  $('#moT').textContent = (d.DrawingNumber || 'Drawing') + (d.Title ? ' · ' + d.Title : '');
  $('#moB').innerHTML = '<p class="sample" style="padding:20px">Loading the drawing…</p>'; mo.classList.add('show');
  let H = [], p = pageById(key);
  try {
    const [h, list] = await Promise.all([API.req('GET', '/register/' + id + '/history').catch(() => []), p && p.words && p.words.length ? null : API.req('GET', '/pages?key=' + key)]);
    H = h || []; if (list && list[0]) p = API.hydrate(list[0]);
  } catch (e) { $('#moB').innerHTML = '<p class="sample" style="padding:20px;color:var(--red)">The drawing could not be loaded: ' + esc(e.message) + '</p>'; return; }
  if (!mo.classList.contains('show') || mo.dataset.rpd !== String(id)) return;
  if (!p) { $('#moB').innerHTML = '<p class="sample" style="padding:20px">This sheet is no longer on the server.</p>'; return; }
  const cur = H.find(h => h.PageKey === key) || {}, I = p.intel || {}, tpl = p.tplId && S.templates.find(t => t.id === p.tplId);
  const kv = rows => { const r = rows.filter(([, v]) => v != null && String(v) !== ''); return r.length ? '<dl>' + r.map(([k, v]) => '<dt>' + esc(k) + '</dt><dd>' + v + '</dd>').join('') + '</dl>' : '<p class="sample">Nothing read.</p>'; };
  const e = v => esc(v == null ? '' : String(v)), list = a => (Array.isArray(a) ? a : []).join(', ');
  const fields = Object.entries(p.fields || {}).filter(([k, f]) => (fd(k) || {}).type !== 'Table' && (Array.isArray(f.v) ? f.v.length : String(f.v ?? '').length));
  const revs = oldestFirst(p), L = p.revs && p.revs.latest;
  $('#moT').textContent = (val(p, 'Drawing Number') || d.DrawingNumber || p.file) + (val(p, 'Title') || d.Title ? ' · ' + (val(p, 'Title') || d.Title) : '');
  /* where a value sits on the sheet, in mm from the top-left corner as shown */
  const mm = bx => bx ? 'x ' + Math.round(bx[0] * p.wMm) + '–' + Math.round(bx[2] * p.wMm) + ' mm, y ' + Math.round(bx[1] * p.hMm) + '–' + Math.round(bx[3] * p.hMm) + ' mm' : '';
  const how = f => [f.src, f.conf != null ? Math.round(f.conf * 100) + '%' : '', f.box ? 'at ' + mm(f.box) : 'no position'].filter(Boolean).join(' · ');
  const T = p.revs, rsum = T && revs.length ? revs.length + ' row' + (revs.length > 1 ? 's' : '') + ' · latest ' + e(L ? L.rev : '') + (L && L.date ? ' · ' + e(L.date) : '') + (p.revsManual ? ' · edited' : '') : T ? 'Header found, no rows read' : 'No revision table found on this sheet';
  const docId = p.docId || d.DocumentId;
  mo.rpPage = p;
  /* the same parts as the Workspace data panel, read-only, plus where the drawing sits in the register */
  const cols = fieldColors(p), ro = (k, v, mode) => mode === 'List' || v.includes('\n') ? '<textarea readonly rows="' + Math.min(8, Math.max(2, v.split('\n').length)) + '">' + e(v) + '</textarea>' : '<input readonly value="' + e(v) + '">';
  const row = (k, v) => v != null && String(v) !== '' ? '<div><span>' + e(k) + '</span><b>' + v + '</b></div>' : '';
  const fieldsHTML = Object.entries(p.fields || {}).filter(([k]) => k !== 'Revision History').map(([k, f]) => { const v = Array.isArray(f.v) ? f.v.join('\n') : String(f.v ?? '');
    return '<div class="fld' + (f.box ? ' rpf' : '') + '"' + (f.box ? ' data-rpf="' + e(k) + '" title="Click to show where it is on the sheet"' : '') + '><label><span>' + (cols[k] ? '<i class="cd" style="background:' + cols[k] + '"></i>' : '') + e(k) + (f.req ? ' *' : '') + '</span><span>' + e(srcLbl(f)) + '</span></label>' + ro(k, v, f.mode) +
      '<div class="cb"><i style="width:' + ((f.conf || 0) * 100) + '%;background:' + confCol(f.conf || 0) + '"></i></div>' + (f.box || (f.src === 'Manual' && f.orig != null) ? '<small class="rploc">' + e([f.box ? 'at ' + mm(f.box) : '', f.src === 'Manual' && f.orig != null ? 'read as ' + f.orig : ''].filter(Boolean).join(' · ')) + '</small>' : '') + '</div>'; }).join('');
  const revsHTML = '<div class="rvb"><div class="rvh"><b>Revisions</b><span>' + rsum + '</span></div>' + (revs.length ? '<div class="rvw"><table class="rvt"><thead><tr><th>Rev</th><th>Description</th><th>Date</th><th>By</th></tr></thead><tbody>' +
    revs.map((x, i) => '<tr class="' + (x === L ? 'lt' : '') + '"' + (x.box ? ' data-rpr="' + i + '" style="cursor:pointer" title="Show on the sheet: ' + e(mm(x.box)) + '"' : '') + '><td><input readonly value="' + e(x.rev) + '"></td><td><input readonly value="' + e(x.desc) + '"></td><td><input readonly value="' + e(x.date) + '"></td><td><input readonly value="' + e(x.by) + '"></td></tr>').join('') + '</tbody></table></div>' : '') + '</div>';
  $('#moB').innerHTML = viewerHTML(p, { id: 'mvb' }) + '<aside class="glass rpd" aria-label="Drawing data"><div class="rptab"><button class="btn sm pri" data-rptab="data">Sheet data</button><button class="btn sm" data-rptab="ver" title="Every accepted version of this drawing, and comparing two of them">Versions &amp; compare</button></div><div class="wdb" id="rpdata">' +
    '<div class="wdh"><div style="min-width:0"><span class="sample">' + (p.pages > 1 ? 'Page ' + p.pageNo + ' of ' + p.pages + ' · ' : '') + e(p.iso) + ' ' + Math.round(p.wMm) + '×' + Math.round(p.hMm) + ' mm · ' + (p.words || []).length + ' words</span><h3>' + e(val(p, 'Drawing Number') || d.DrawingNumber || p.file) + '</h3><span class="sample" style="overflow-wrap:anywhere">' + e(p.file) + '</span></div>' +
      (cur.IsLatest === 0 ? '<span class="pill p-mute">' + (cur.IsConflict ? 'Earlier copy of this revision' : 'Earlier issue') + '</span>' : '<span class="pill p-ok">Latest · Rev ' + e(cur.Revision ?? d.LatestRevision ?? '') + '</span>') + '</div>' +
    '<div class="wact"><button class="btn" data-rpraw="1" title="Every word, text item, line and annotation with its position on the sheet">Raw data &amp; locations</button>' + (docId ? '<a class="btn" href="' + API.url + '/documents/' + docId + '/pdf" target="_blank" rel="noopener" style="justify-content:center">Open the PDF</a>' : '') + '</div>' +
    '<div class="fld"><label><span>Template</span><span>' + (p.tplId ? 'score ' + (p.score || 0).toFixed(2) : p.method === 'Pairing' ? 'none · read by labels' : 'none') + '</span></label><input readonly value="' + e(tpl ? tplName(p.tplId) : p.tplId ? 'Template deleted' : '') + '" placeholder="No template"></div>' +
    API.intelHTML(p) +
    (p.projNum ? '<div class="fld"><label><span>Project number</span><span>from the drawing number</span></label><div class="mono">' + e(p.projNum) + '</div></div>' : '') +
    revsHTML + mkHTML(p, 'data-rpm') + (fieldsHTML || '<p class="sample">No fields.</p>') +
    '<div class="ibox"><div class="ih"><b>Revision</b></div><div class="igrid">' + row('On the title block', e(val(p, 'Revision') || cur.Revision || d.LatestRevision)) + row('Latest in the revision table', e(L ? L.rev : I.revTableLatest)) + row('Date', e(L ? L.date : '')) + row('Description', e(L ? L.desc : '')) + row('By', e(L ? L.by : '')) +
      row('Stage', e(I.stageName || I.stage || cur.StageCode)) + row('Issue date', e((cur.IssueDate || d.IssueDate) ? String(cur.IssueDate || d.IssueDate).slice(0, 10) : '')) + row('Revisions received', e(H.length || d.IssueCount)) + '</div></div>' +
    '<div class="ibox"><div class="ih"><b>Location</b></div><div class="igrid">' + row('File', e(p.file)) + row('Folder path', e(d.RelativePath || (p.docMeta || {}).path || '')) + row('Sheet', e(p.pageNo + (p.pages > 1 ? ' of ' + p.pages : ''))) + row('Batch', e(p.batch || d.BatchKey)) +
      row('Accepted', e(fmtRecv(cur.ReceivedAtUtc || d.LastIssuedUtc))) + row('Size', e(Math.round(p.wMm) + ' × ' + Math.round(p.hMm) + ' mm' + (p.iso ? ' · ' + p.iso : '') + (p.orient ? ' · ' + p.orient : ''))) + row('Text layer', e(p.quality)) + '</div></div>' +
    (H.length ? '<div class="rvb"><div class="rvh"><b>Revisions received</b><span>' + H.length + '</span></div><div class="rvw"><table class="rpt"><thead><tr><th>Rev</th><th>Stage</th><th>Accepted</th><th>File</th><th></th></tr></thead><tbody>' + H.map(h => '<tr' + (h.PageKey === key ? ' class="lt"' : '') + '><td class="mono"><b>' + e(h.Revision) + '</b></td><td>' + e(h.StageCode) + '</td><td class="nw">' + e(fmtRecv(h.ReceivedAtUtc)) + '</td><td style="overflow-wrap:anywhere">' + e(h.FileName) + '</td><td class="nw">' +
      (h.IsLatest ? '<span class="pill p-ok">Latest</span>' : h.IsConflict ? '<span class="pill p-mute">Earlier copy</span>' : '') + (h.PageKey !== key ? ' <button class="btn sm" data-rpshow="' + h.PageKey + '">Show</button>' : '') + '</td></tr>').join('') + '</tbody></table></div></div>' : '') +
    '</div><div class="wdb" id="rpver" hidden></div></aside>';
  mo.rpHotM = null;
  const boxes = () => Object.entries(p.fields || {}).filter(([, f]) => f.box && f.v && String(f.v).length).map(([k, f], i) => ({ box: f.box, name: k, c: COLORS[i % COLORS.length] })).concat(mkBoxes(p, mo.rpHotM));
  mo.rpV = mountViewer($('#mvb'), p, { boxes, start: 'tb' });
  $('#moB').querySelectorAll('[data-rpm]').forEach(x => x.onclick = () => { mo.rpHotM = +x.dataset.rpm; const m = (p.markups || [])[mo.rpHotM]; mo.rpV.paint(); if (m && m.box) mo.rpV.focus(padBox(m.box, .05)); });
};
/* ---------- accepted versions of a drawing, and comparing two of them ----------
   Every acceptance is a version (Revision.Copy: 2.1, 2.2 …), kept for good. Compare by revision (the current copy of each),
   copies of one revision, or any two ticked. The differences are exact (worked out on the server, no AI); Download for AI
   saves the same comparison as JSON, to give to an AI later. */
/* the comparison for an AI chat: a small file (differences and the key facts of both sheets), the same as text on the clipboard
   for when a file cannot be uploaded, and the large all-data file (full text, every word with its position, PDF items) */
API.aiLinks = (a, b) => { const u = API.url + '/versions/compare?a=' + a + '&b=' + b + '&download='; return '<a class="btn sm" href="' + u + '1" title="The differences and the key facts of both sheets as a small JSON file, to give to an AI (never the PDF)">Download for AI</a>' +
  '<button class="btn sm" data-aicopy="' + u + '1" title="Copy the same comparison as text, to paste into an AI chat when a file cannot be uploaded">Copy for AI</button>' +
  '<a class="btn sm" href="' + u + '2" title="Everything kept about both sheets: full text, every word with its position, PDF text items, drawn lines. Several MB, too large for most AI chats">All data</a>'; };
document.addEventListener('click', async e => {
  const b = e.target.closest && e.target.closest('[data-aicopy]'); if (!b) return;
  const was = b.textContent; b.disabled = true; b.textContent = 'Copying…';
  try { const r = await fetch(b.dataset.aicopy); if (!r.ok) throw new Error('the server answered ' + r.status); const t = await r.text(); await navigator.clipboard.writeText(t); toast('Comparison copied (' + Math.max(1, Math.round(t.length / 1024)) + ' KB of text). Paste it into the AI chat.'); }
  catch (err) { toast('Could not copy the comparison: ' + ((err && err.message) || err)); }
  finally { b.disabled = false; b.textContent = was; }
});
const VS = { id: null, list: [], mode: 'rev', a: null, b: null, rev: null, tick: new Set(), res: null, all: {} };
const vRev = v => v.Revision == null ? '' : String(v.Revision);
const vCurOf = r => VS.list.find(v => vRev(v) === r && v.IsCurrent) || VS.list.find(v => vRev(v) === r && !v.WithdrawnAtUtc) || VS.list.find(v => vRev(v) === r);
const vRevs = () => [...new Set(VS.list.map(vRev))];
API.verDefaults = () => {
  const revs = vRevs(), byRev = r => VS.list.filter(v => vRev(v) === r);
  VS.rev = revs.slice().sort((x, y) => byRev(y).length - byRev(x).length)[0] ?? '';
  if (revs.length >= 2) { VS.mode = 'rev'; VS.b = vCurOf(revs[0]).VersionId; VS.a = vCurOf(revs[1]).VersionId; }
  else { VS.mode = 'copy'; const c = byRev(VS.rev); VS.b = c[0] && c[0].VersionId; VS.a = c[1] && c[1].VersionId; }
};
API.verLoad = async id => {
  const el = $('#rpver'); if (!el) return;
  el.innerHTML = '<p class="sample">Loading the versions…</p>';
  try { VS.list = await API.req('GET', '/register/' + id + '/versions'); }
  catch (e) { el.innerHTML = '<p class="sample" style="color:var(--red)">The versions could not be loaded: ' + esc(e.message) + '</p>'; return; }
  VS.id = id; VS.res = null; VS.tick = new Set(); VS.all = {}; API.verDefaults(); API.verPaint();
};
API.verPair = () => VS.mode === 'tick' ? (VS.tick.size === 2 ? [...VS.tick] : null) : (VS.a && VS.b && VS.a !== VS.b ? [VS.a, VS.b] : null);
API.verPaint = () => {
  const el = $('#rpver'); if (!el) return;
  const L = VS.list;
  if (!L.length) { el.innerHTML = '<p class="sample">No accepted versions yet. A sheet becomes a version when it is accepted.</p>'; return; }
  const e = v => esc(v == null ? '' : String(v)), revs = vRevs();
  const vopt = (vs, sel, lab) => vs.map(v => '<option value="' + v.VersionId + '"' + (v.VersionId === sel ? ' selected' : '') + '>' + e(lab ? lab(v) : v.Label) + (v.WithdrawnAtUtc ? ' (withdrawn)' : v.IsCurrent ? ' (current)' : '') + ' · ' + e(fmtRecv(v.AcceptedAtUtc)) + '</option>').join('');
  const curs = revs.map(vCurOf), copies = L.filter(v => vRev(v) === VS.rev), pair = API.verPair();
  const pick = VS.mode === 'rev'
    ? '<div class="row"><select class="sel" data-vs="a" aria-label="Earlier">' + vopt(curs, VS.a, v => 'Rev ' + (vRev(v) || '–') + ' (' + v.Label + ')') + '</select><span>→</span><select class="sel" data-vs="b" aria-label="Later">' + vopt(curs, VS.b, v => 'Rev ' + (vRev(v) || '–') + ' (' + v.Label + ')') + '</select></div>'
    : VS.mode === 'copy'
    ? '<div class="row"><select class="sel" data-vs="rev" aria-label="Revision">' + revs.map(r => '<option value="' + e(r) + '"' + (r === VS.rev ? ' selected' : '') + '>Revision ' + e(r || '–') + ' · ' + L.filter(v => vRev(v) === r).length + ' cop' + (L.filter(v => vRev(v) === r).length === 1 ? 'y' : 'ies') + '</option>').join('') + '</select></div>' +
      '<div class="row"><select class="sel" data-vs="a" aria-label="Earlier copy">' + vopt(copies, VS.a) + '</select><span>→</span><select class="sel" data-vs="b" aria-label="Later copy">' + vopt(copies, VS.b) + '</select></div>'
    : '<p class="sample" style="margin:0">Tick two versions in the list below (' + VS.tick.size + ' of 2 ticked).</p>';
  const cmp = '<div class="vcmp"><div class="row"><b>Compare</b><select class="sel" id="vMode" aria-label="Compare what">' +
    [['rev', 'Revision vs revision'], ['copy', 'Copies of one revision'], ['tick', 'Any two (tick them)']].map(([k, l]) => '<option value="' + k + '"' + (VS.mode === k ? ' selected' : '') + '>' + l + '</option>').join('') + '</select></div>' + pick +
    '<div class="row"><button class="btn sm pri" id="vGo"' + (pair ? '' : ' disabled') + '>Compare</button>' +
    (pair ? API.aiLinks(pair[0], pair[1]) : '') +
    '<span class="sample">' + L.length + ' version' + (L.length === 1 ? '' : 's') + ' · ' + revs.length + ' revision' + (revs.length === 1 ? '' : 's') + '</span></div></div>';
  const rows = L.map(v => '<div class="vitem' + (v.WithdrawnAtUtc ? ' wd' : '') + '"><div class="vtop"><input type="checkbox" data-vt="' + v.VersionId + '"' + (VS.tick.has(v.VersionId) ? ' checked' : '') + ' aria-label="Tick ' + e(v.Label) + '">' +
    '<b class="mono">' + e(v.Label) + '</b>' + (v.IsCurrent ? '<span class="pill p-ok">Current</span>' : '') + (v.WithdrawnAtUtc ? '<span class="pill p-mute">Withdrawn</span>' : '') + (v.IdenticalTo ? '<span class="pill p-mute">Identical to ' + e(v.IdenticalTo) + '</span>' : '') +
    '<span class="vsum" style="margin-left:auto">' + e(fmtRecv(v.AcceptedAtUtc)) + '</span>' + (v.HasPdf ? '<a class="btn sm" href="' + API.url + '/versions/' + v.VersionId + '/pdf" target="_blank" rel="noopener">PDF</a>' : '') + '</div>' +
    '<div>' + e(v.Summary || '') + (v.ComparedWith && v.Summary && !v.IdenticalTo ? ' <span class="vsum">(from ' + e(v.ComparedWith) + ')</span>' : '') + '</div>' +
    '<div class="vsum vfile" title="' + e(v.FileName) + '">' + e(v.FileName) + (v.BatchKey ? ' · ' + e(v.BatchKey) : '') + '</div></div>').join('');
  el.innerHTML = cmp + '<div id="vRes">' + API.verMini() + '</div>' +
    '<div class="rvb"><div class="rvh"><b>Accepted versions</b><span>newest revision first</span></div><div class="vlist">' + rows + '</div></div>';
};
API.verResHTML = () => {
  const R = VS.res; if (!R) return '';
  if (R.error) return '<p class="sample" style="color:var(--red)">' + esc(R.error) + '</p>';
  const e = v => esc(v == null ? '' : String(v)), A = R.a || {}, B = R.b || {};
  const head = '<h4>' + e(A.label) + ' → ' + e(B.label) + '</h4><p style="margin:0">' + (R.identical ? '<span class="pill p-ok">Identical</span> ' : '') + e(R.summary) + '</p>';
  const F = R.fields || [];
  const fields = F.length ? '<h4>Values</h4><table class="rpt"><thead><tr><th>Field</th><th>' + e(A.label) + '</th><th>' + e(B.label) + '</th></tr></thead><tbody>' + F.map(f => '<tr><td>' + e(f.field) + '</td><td class="vrem">' + e(f.a) + '</td><td class="vadd">' + e(f.b) + '</td></tr>').join('') + '</tbody></table>' : '';
  const RV = R.revisions || {}, rr = (x, cls, sign) => '<div class="vline ' + cls + '"><span>' + sign + ' ' + e([x.rev, x.date, x.description, x.by].filter(Boolean).join(' · ')) + '</span></div>';
  const revs = (RV.added || []).length + (RV.removed || []).length + (RV.changed || []).length ? '<h4>Revision table</h4>' + (RV.added || []).map(x => rr(x, 'vadd', '+')).join('') + (RV.removed || []).map(x => rr(x, 'vrem', '−')).join('') +
    (RV.changed || []).map(c => '<div class="vline"><span>Rev ' + e(c.rev) + ': ' + e([c.a.date, c.a.description, c.a.by].filter(Boolean).join(' · ')) + ' → ' + e([c.b.date, c.b.description, c.b.by].filter(Boolean).join(' · ')) + '</span></div>').join('') : '';
  const T = R.text || {}, zones = z => Object.entries(z || {}).map(([k, n]) => k + ' ' + n).join(', ');
  const tl = (k, list, n, cls, sign) => { if (!n) return ''; const all = VS.all[k], show = all ? list : list.slice(0, 40);
    return '<h4>Text ' + (k === 'add' ? 'added' : 'removed') + ' · ' + n + (zones(k === 'add' ? T.addedByZone : T.removedByZone) ? ' <span class="sample">(' + e(zones(k === 'add' ? T.addedByZone : T.removedByZone)) + ')</span>' : '') + '</h4>' +
      show.map(p => '<div class="vline"><span class="' + cls + '">' + sign + ' ' + e(p.text) + '</span><span class="vz">' + e(p.zone) + ' · ' + Math.round(p.xMm) + ', ' + Math.round(p.yMm) + ' mm</span></div>').join('') +
      (list.length > show.length ? '<button class="btn sm" data-vall="' + k + '" style="margin-top:6px">Show all ' + list.length + '</button>' : n > list.length ? '<p class="sample">First ' + list.length + ' shown; the download has the same.</p>' : ''); };
  return '<div class="vres">' + head + fields + revs + tl('add', T.added || [], T.addedCount, 'vadd', '+') + tl('rem', T.removed || [], T.removedCount, 'vrem', '−') + '</div>';
};
mo.addEventListener('click', async e => {
  const tb = e.target.closest('[data-rptab]');
  if (tb) {
    e.stopPropagation(); const ver = tb.dataset.rptab === 'ver', d = $('#rpdata'), v = $('#rpver'); if (!d || !v) return;
    d.hidden = ver; v.hidden = !ver; mo.querySelectorAll('[data-rptab]').forEach(b => b.classList.toggle('pri', b === tb));
    if (ver && (VS.id !== +mo.dataset.rpd || !v.innerHTML)) API.verLoad(+mo.dataset.rpd);
    return;
  }
  if (e.target.closest('#vGo')) {
    e.stopPropagation(); const pr = API.verPair(); if (!pr) return;
    VS.all = {}; API.cmpOpen(pr[0], pr[1]);   /* the comparison opens in its own popup */
  }
});
mo.addEventListener('change', e => {
  const t = e.target;
  if (t.id === 'vMode') { VS.mode = t.value; VS.res = null; if (VS.mode === 'rev') { const r = vRevs(); VS.b = vCurOf(r[0]).VersionId; VS.a = r[1] != null ? vCurOf(r[1]).VersionId : null; } else if (VS.mode === 'copy') { const c = VS.list.filter(v => vRev(v) === VS.rev); VS.b = c[0] && c[0].VersionId; VS.a = c[1] && c[1].VersionId; } API.verPaint(); return; }
  if (t.dataset && t.dataset.vs) {
    if (t.dataset.vs === 'rev') { VS.rev = t.value; const c = VS.list.filter(v => vRev(v) === VS.rev); VS.b = c[0] && c[0].VersionId; VS.a = c[1] && c[1].VersionId; }
    else VS[t.dataset.vs] = +t.value;
    VS.res = null; API.verPaint(); return;
  }
  if (t.dataset && t.dataset.vt) {
    const id = +t.dataset.vt; if (t.checked) { VS.tick.add(id); if (VS.tick.size > 2) VS.tick.delete([...VS.tick][0]); } else VS.tick.delete(id);
    if (VS.mode !== 'tick' && VS.tick.size === 2) VS.mode = 'tick';
    VS.res = null; API.verPaint();
  }
});
/* ---------- the comparison popup ----------
   Compare opens its own popup over the register row popup. Right: what changed in plain words (a headline, a few sentences,
   then the changes grouped by kind: room names, areas, levels, dimensions, notes). Left: the sheet. With the PDFs of both
   versions stored, the two sheets lie on top of each other with a slider between them, and every change is marked on the
   sheet; without a PDF the marks are drawn on an empty sheet. The differences come from the server (no AI). */
const cmo = document.createElement('div'); cmo.className = 'mo cmo'; document.body.appendChild(cmo);
const CP = { R: null, kind: 'all', mode: 'b', slideOk: false, hl: true, pos: 50, z: 1, img: {}, urls: [], more: {}, sel: null, rawOpen: false, token: 0 };
const CTYPE = { changed: ['Changed', 'var(--gold)'], added: ['Added', 'var(--ok)'], removed: ['Removed', 'var(--red)'], moved: ['Moved', 'var(--blue)'] };
const CLEVEL = { None: ['No change', 'p-ok'], 'Title block only': ['Title block only', 'p-mute'], Minor: ['Small update', 'p-ok'], Moderate: ['Moderate update', 'p-warn'], Major: ['Large update', 'p-err'] };
const cRev = m => 'Rev ' + (m.revision == null || m.revision === '' ? '–' : m.revision);
API.verImg = async m => {
  const r = await fetch(API.url + '/versions/' + m.versionId + '/pdf'); if (!r.ok) throw new Error('No stored PDF');
  const doc = await PDF.getDocument({ data: new Uint8Array(await r.arrayBuffer()), ...wk() }).promise;
  try {
    const pg = await doc.getPage(Math.min(doc.numPages, m.pageNo || 1)), vp1 = pg.getViewport({ scale: 1 });
    const vp = pg.getViewport({ scale: Math.min(4000 / vp1.width, 4000 / vp1.height * 0.7, 4) });
    const c = document.createElement('canvas'); c.width = vp.width; c.height = vp.height;
    await pg.render({ canvasContext: c.getContext('2d', { alpha: false }), viewport: vp }).promise;
    return await toURL(c);
  } finally { try { doc.destroy(); } catch (e) { } }
};
API.cmpClose = () => { CP.token++; cmo.classList.remove('show'); cmo.innerHTML = ''; CP.urls.forEach(u => { if (String(u).startsWith('blob:')) URL.revokeObjectURL(u); }); CP.urls = []; CP.img = {}; CP.R = null; };
API.cmpOpen = async (a, b) => {
  const tk = ++CP.token;
  cmo.innerHTML = '<div class="in"><div class="mh"><b style="font:500 18px \'Red Hat Display\',Inter,sans-serif">Comparing…</b><button class="btn sm" data-cx="1">Close</button></div><div class="body"><p class="sample" style="padding:20px">Working out what changed between the two versions…</p></div></div>';
  cmo.classList.add('show');
  let R; try { R = await API.req('GET', '/versions/compare?a=' + a + '&b=' + b); } catch (err) { R = { error: 'The comparison failed: ' + err.message }; }
  if (tk !== CP.token) return;
  VS.res = R; const mini = $('#vRes'); if (mini) mini.innerHTML = API.verMini();
  if (R.error || !R.overview) { cmo.querySelector('.body').innerHTML = '<p class="sample" style="padding:20px;color:var(--red)">' + esc(R.error || 'The server did not return a summary. Restart the app so it runs the latest build.') + '</p>'; return; }
  const A = R.a, B = R.b, ar = m => (m.widthMm || 1189) / (m.heightMm || 841);
  Object.assign(CP, { R, kind: 'all', hl: true, pos: 50, z: 1, img: {}, more: {}, sel: null, rawOpen: false });
  CP.slideOk = !!(A.hasPdf && B.hasPdf) && Math.abs(ar(A) - ar(B)) / ar(B) < 0.02;
  CP.mode = CP.slideOk ? 'slide' : B.hasPdf || !A.hasPdf ? 'b' : 'a';
  API.cmpPaint();
  for (const s of ['a', 'b']) if (R[s].hasPdf) {
    try { const u = await API.verImg(R[s]); if (tk !== CP.token) { URL.revokeObjectURL(u); return; } CP.img[s] = u; CP.urls.push(u); }
    catch (e) { if (tk !== CP.token) return; R[s].hasPdf = false; if (CP.mode === 'slide') { CP.slideOk = false; CP.mode = s === 'a' ? 'b' : 'a'; } }
    API.cmpSheet();
  }
};
/* the changes shown: every place of every row, of the kind picked. Before shows what was there, After what is there now. */
API.cmpMarks = () => {
  const R = CP.R, out = [];
  (R.overview.groups || []).forEach(g => { if (CP.kind !== 'all' && CP.kind !== g.key) return;
    g.rows.forEach((r, ri) => r.at.forEach((p, pi) => {
      const side = CP.mode === 'slide' ? (r.type === 'removed' ? 'a' : 'b') : CP.mode, bx = p[side]; if (!bx) return;
      out.push({ g: g.key, ri, pi, type: r.type, side, bx, tip: (CTYPE[r.type] || [''])[0] + ': ' + (r.type === 'changed' ? r.a + ' → ' + r.b : r.b || r.a) });
    })); });
  return out;
};
API.cmpFrac = (bx, side) => { const m = CP.R[side], W = m.widthMm || 1189, H = m.heightMm || 841, pad = 1.2; return [(bx[0] - pad) / W, (bx[1] - pad) / H, (bx[2] + pad) / W, (bx[3] + pad) / H].map(v => Math.max(0, Math.min(1, v))); };
API.cmpSheet = () => {
  const el = cmo.querySelector('#cSheet'); if (!el || !CP.R) return;
  const R = CP.R, A = R.a, B = R.b, e = v => esc(v == null ? '' : String(v)), base = CP.mode === 'a' ? A : B;
  const keep = el.querySelector('.cvw'), sc = keep ? [keep.scrollLeft, keep.scrollTop] : null;
  const mb = (k, l, ok, t) => '<button class="btn sm' + (CP.mode === k ? ' on' : '') + '" data-cmode="' + k + '"' + (ok ? '' : ' disabled') + ' title="' + e(t) + '">' + l + '</button>';
  const wait = s => R[s].hasPdf && !CP.img[s];
  const note = !A.hasPdf && !B.hasPdf ? 'No PDF was stored for these versions (Save PDFs was off), so the changes are marked on an empty sheet.'
    : !A.hasPdf || !B.hasPdf ? 'No PDF was stored for ' + cRev(!A.hasPdf ? A : B) + ' (' + (!A.hasPdf ? A : B).label + '), so there is no slider. Its changes are marked on an empty sheet.'
    : !CP.slideOk ? 'The two sheets have different sizes, so they are shown one at a time instead of with the slider.' : '';
  const marks = API.cmpMarks();
  el.innerHTML = '<div class="vbar">' + mb('slide', 'Slider', CP.slideOk, 'Both sheets on top of each other: drag the line to see before and after') + mb('a', 'Before · ' + e(cRev(A)), true, 'The earlier sheet only') + mb('b', 'After · ' + e(cRev(B)), true, 'The later sheet only') +
    '<span style="width:8px"></span><button class="btn sm" data-cz="fit">Whole sheet</button><button class="btn sm" data-cz="in" aria-label="Zoom in">+</button><button class="btn sm" data-cz="out" aria-label="Zoom out">−</button>' +
    '<button class="btn sm' + (CP.hl ? ' on' : '') + '" data-chl="1" title="Show or hide the marks on the changes">Marks ' + (CP.hl ? 'on' : 'off') + '</button><span class="sp"></span>' +
    '<span class="clg">' + Object.entries(CTYPE).map(([k, [l, c]]) => '<span><i style="--c:' + c + '"></i>' + l + '</span>').join('') + '</span></div>' +
    (note ? '<p class="sample" style="margin:0 12px 6px">' + e(note) + '</p>' : '') +
    '<div class="cwrap"><div class="vw cvw"><div class="pg cpg" style="aspect-ratio:' + (base.widthMm || 1189) + '/' + (base.heightMm || 841) + ';width:' + (CP.z * 100) + '%">' +
    (CP.mode !== 'a' && CP.img.b ? '<img alt="" draggable="false" src="' + CP.img.b + '">' : '') +
    (CP.mode !== 'b' ? '<div class="cA">' + (CP.img.a ? '<img alt="" draggable="false" src="' + CP.img.a + '">' : '') + '</div>' : '') +
    ((CP.mode === 'slide' ? wait('a') || wait('b') : wait(CP.mode)) ? '<div class="rendering mini">Rendering the sheet…</div>' : '') +
    '<div class="ov pan cov' + (CP.hl ? '' : ' off') + '">' + marks.map(m => { const f = API.cmpFrac(m.bx, m.side), on = CP.sel && CP.sel.g === m.g && CP.sel.ri === m.ri && CP.sel.pi === m.pi;
      return '<div class="cm' + (on ? ' sel' : '') + '" data-mg="' + m.g + '" data-mr="' + m.ri + '" data-mp="' + m.pi + '" title="' + e(m.tip) + '" style="--c:' + CTYPE[m.type][1] + ';left:' + (f[0] * 100) + '%;top:' + (f[1] * 100) + '%;width:' + ((f[2] - f[0]) * 100) + '%;height:' + ((f[3] - f[1]) * 100) + '%"></div>'; }).join('') + '</div>' +
    '</div></div>' + (CP.mode === 'slide' ? '<div class="chd" title="Drag to slide between before and after"><i>‹›</i></div><span class="ctag l">Before · ' + e(cRev(A)) + '</span><span class="ctag r">After · ' + e(cRev(B)) + '</span>'
      : '<span class="ctag l">' + (CP.mode === 'a' ? 'Before · ' + e(cRev(A)) : 'After · ' + e(cRev(B))) + '</span>') + '</div>';
  const vw = el.querySelector('.cvw'); if (sc) { vw.scrollLeft = sc[0]; vw.scrollTop = sc[1]; }
  vw.addEventListener('scroll', API.cmpClip, { passive: true });
  vw.addEventListener('wheel', ev => { if (!ev.ctrlKey) return; ev.preventDefault(); API.cmpZoom(CP.z * (ev.deltaY < 0 ? 1.15 : 1 / 1.15)); }, { passive: false });
  API.cmpClip();
};
/* the slider: the earlier sheet is shown left of the line, the later sheet right of it. The line stays in view while zooming and panning. */
API.cmpClip = () => {
  const wrap = cmo.querySelector('.cwrap'), cA = cmo.querySelector('.cA'), hd = cmo.querySelector('.chd'); if (!wrap || !cA) return;
  if (CP.mode !== 'slide') { cA.style.clipPath = ''; return; }
  const wr = wrap.getBoundingClientRect(), pr = cmo.querySelector('.cpg').getBoundingClientRect(), x = wr.width * CP.pos / 100;
  if (hd) hd.style.left = x + 'px';
  cA.style.clipPath = 'inset(0 ' + Math.max(0, Math.min(pr.width, pr.right - (wr.left + x))) + 'px 0 0)';
};
API.cmpZoom = z => {
  const vw = cmo.querySelector('.cvw'), pg = cmo.querySelector('.cpg'); if (!vw) return;
  const cx = (vw.scrollLeft + vw.clientWidth / 2) / Math.max(1, pg.clientWidth), cy = (vw.scrollTop + vw.clientHeight / 2) / Math.max(1, pg.clientHeight);
  CP.z = Math.max(1, Math.min(16, z)); pg.style.width = (CP.z * 100) + '%';
  vw.scrollLeft = cx * pg.clientWidth - vw.clientWidth / 2; vw.scrollTop = cy * pg.clientHeight - vw.clientHeight / 2; API.cmpClip();
};
API.cmpFocus = (r, minSpan) => {
  const vw = cmo.querySelector('.cvw'), pg = cmo.querySelector('.cpg'); if (!vw) return;
  const m = CP.mode === 'a' ? CP.R.a : CP.R.b, ar = (m.heightMm || 841) / (m.widthMm || 1189), vwW = vw.clientWidth - 24, vwH = vw.clientHeight - 24;
  const cx = (r[0] + r[2]) / 2, cy = (r[1] + r[3]) / 2, rw = Math.max(minSpan || .02, r[2] - r[0]), rh = Math.max((minSpan || .02) * .6, r[3] - r[1]);
  CP.z = Math.max(1, Math.min(16, Math.min(.9 / rw, .9 * vwH / (rh * vwW * ar)))); pg.style.width = (CP.z * 100) + '%';
  requestAnimationFrame(() => { const W = pg.clientWidth, H = pg.clientHeight; vw.scrollLeft = cx * W - vw.clientWidth / 2 + 12; vw.scrollTop = cy * H - vw.clientHeight / 2 + 12; API.cmpClip(); });
};
API.cmpRowHTML = (g, r, ri) => {
  const e = v => esc(v == null ? '' : String(v)), [lab, col] = CTYPE[r.type] || ['', 'var(--mute)'], on = CP.sel && CP.sel.g === g.key && CP.sel.ri === ri;
  const tx = r.type === 'changed' ? '<s>' + e(r.a) + '</s> → <b>' + e(r.b) + '</b>' : r.type === 'removed' ? '<s>' + e(r.a) + '</s>' : '<b>' + e(r.b) + '</b>';
  return '<button class="crow' + (on ? ' on' : '') + '" data-cg="' + g.key + '" data-cr="' + ri + '" title="Show on the sheet' + (r.n > 1 ? ' (click again for the next place)' : '') + '"><span class="ctg" style="--c:' + col + '">' + lab + '</span><span class="ctx">' + tx + '</span><span class="cn">' +
    (r.n > 1 ? (on ? 'place ' + (CP.sel.pi + 1) + ' of ' + Math.min(r.n, r.at.length) : r.n + ' places') : '') + '</span></button>';
};
API.cmpPanel = () => {
  const el = cmo.querySelector('#cPanel'); if (!el || !CP.R) return;
  const R = CP.R, O = R.overview, A = R.a, B = R.b, e = v => esc(v == null ? '' : String(v)), top = el.scrollTop;
  const [ll, lc] = CLEVEL[O.level] || [O.level, 'p-mute'];
  const sum = '<div class="csum"><div class="row" style="justify-content:space-between"><b>What changed</b><span class="pill ' + lc + '">' + e(ll) + '</span></div><p class="chead">' + e(O.headline) + '</p>' +
    ((O.points || []).length ? '<ul>' + O.points.map(p => '<li>' + e(p) + '</li>').join('') + '</ul>' : '') + '</div>';
  const side = (t, m) => '<div class="cside"><span class="sample">' + t + '</span><b class="mono">' + e(cRev(m)) + ' <small>(' + e(m.label) + ')</small></b><span>' + e(m.issueDate ? 'Issued ' + m.issueDate : '') + (m.stage ? ' · ' + e(m.stage) : '') + '</span><span class="sample" style="overflow-wrap:anywhere">' + e(m.file) + '</span><span class="sample">Accepted ' + e(fmtRecv(m.acceptedUtc)) + (m.withdrawn ? ' · withdrawn' : '') + '</span></div>';
  const who = '<div class="cwho">' + side('Before', A) + '<span class="car">→</span>' + side('After', B) + '</div>';
  const F = R.fields || [], RV = R.revisions || {}, rl = x => [x.rev, x.date, x.description, x.by].filter(Boolean).join(' · ');
  const tbRows = F.map(f => '<tr><td>' + e(f.field) + '</td><td class="vrem">' + e(f.a) + '</td><td class="vadd">' + e(f.b) + '</td></tr>').join('') +
    (RV.added || []).map(x => '<tr><td>Revision table</td><td></td><td class="vadd">' + e(rl(x)) + '</td></tr>').join('') +
    (RV.removed || []).map(x => '<tr><td>Revision table</td><td class="vrem">' + e(rl(x)) + '</td><td></td></tr>').join('') +
    (RV.changed || []).map(c => '<tr><td>Revision table · ' + e(c.rev) + '</td><td class="vrem">' + e(rl(c.a)) + '</td><td class="vadd">' + e(rl(c.b)) + '</td></tr>').join('');
  const tb = tbRows ? '<div class="cgrp vres"><div class="cgh"><b>Title block</b><span>The values read from the title block and its revision table</span></div><table class="rpt"><thead><tr><th></th><th>Before</th><th>After</th></tr></thead><tbody>' + tbRows + '</tbody></table></div>' : '';
  const areas = (O.areas || []).filter(a => a.n >= 2);
  const where = areas.length ? '<div><h4>Where on the sheet</h4><div class="cchips">' + areas.map(a => '<button class="btn sm" data-carea="' + (O.areas || []).indexOf(a) + '" title="Zoom to this part of the sheet">' + e(a.name.charAt(0).toUpperCase() + a.name.slice(1)) + ' · ' + a.n + '</button>').join('') + '</div></div>' : '';
  const G = O.groups || [], tot = G.reduce((n, g) => n + g.total, 0);
  const chips = G.length ? '<div><h4>What changed on the sheet, by kind</h4><div class="cchips">' + [{ key: 'all', name: 'All', total: tot }].concat(G).map(g => '<button class="btn sm' + (CP.kind === g.key ? ' pri' : '') + '" data-ckind="' + g.key + '">' + e(g.name) + ' · ' + g.total + '</button>').join('') + '</div></div>' : '';
  const groups = G.filter(g => CP.kind === 'all' || CP.kind === g.key).map(g => { const all = CP.more[g.key] || CP.kind === g.key, rows = all ? g.rows : g.rows.slice(0, 8);
    const cnt = ['changed', 'added', 'removed', 'moved'].filter(k => g[k]).map(k => g[k] + ' ' + k).join(' · ');
    return '<div class="cgrp"><div class="cgh"><b>' + e(g.name) + '</b><span>' + e(g.hint) + '</span><span>' + e(cnt) + '</span></div>' + rows.map(r => API.cmpRowHTML(g, r, g.rows.indexOf(r))).join('') +
      (g.rows.length > rows.length ? '<button class="crow" data-cmore="' + g.key + '"><span class="ctx" style="color:var(--goldd)">Show all ' + g.rows.length + ' lines</span></button>' : '') + '</div>'; }).join('');
  const raw = '<details class="craw"' + (CP.rawOpen ? ' open' : '') + '><summary>Every text difference, word by word (exact list)</summary><div id="cRaw">' + API.verResHTML() + '</div></details>';
  el.innerHTML = sum + who + tb + where + chips + groups + (O.level === 'None' ? '' : raw);
  el.scrollTop = top;
};
API.cmpPaint = () => {
  const R = CP.R, A = R.a, B = R.b, e = v => esc(v == null ? '' : String(v));
  cmo.innerHTML = '<div class="in"><div class="mh"><div style="display:grid;min-width:0"><b style="font:500 18px \'Red Hat Display\',Inter,sans-serif">Compare · ' + e(R.drawingNumber) + '</b><span class="sample">' + e(B.title || A.title || '') + ' · ' + e(cRev(A)) + ' → ' + e(cRev(B)) + '</span></div>' +
    '<div class="row">' + API.aiLinks(A.versionId, B.versionId) + '<button class="btn sm" data-cx="1">Close</button></div></div>' +
    '<div class="body"><div class="vbox glass" id="cSheet"></div><aside class="glass cpd" id="cPanel" aria-label="What changed"></aside></div></div>';
  API.cmpSheet(); API.cmpPanel();
};
/* show one place of a row on the sheet; in slider mode the line moves so the sheet that holds it is the one in view */
API.cmpShow = (gk, ri, pi) => {
  const g = (CP.R.overview.groups || []).find(x => x.key === gk), r = g && g.rows[ri]; if (!r || !r.at.length) return;
  pi = ((pi % r.at.length) + r.at.length) % r.at.length; const p = r.at[pi], side = r.type === 'removed' ? 'a' : 'b';
  CP.sel = { g: gk, ri, pi }; CP.hl = true;
  if (CP.mode === 'slide') CP.pos = side === 'a' ? 82 : 18; else if (!p[CP.mode]) CP.mode = side;
  const use = CP.mode === 'slide' ? side : CP.mode;
  API.cmpSheet(); API.cmpPanel(); API.cmpFocus(API.cmpFrac(p[use], use), .14);
};
cmo.addEventListener('click', e => {
  if (e.target === cmo || e.target.closest('[data-cx]')) { API.cmpClose(); return; }
  const t = e.target.closest('[data-cmode],[data-cz],[data-chl],[data-ckind],[data-cmore],[data-cg],[data-carea],[data-mg],[data-vall]'); if (!t || !CP.R) return;
  const d = t.dataset;
  if (d.cmode) { CP.mode = d.cmode; API.cmpSheet(); }
  else if (d.cz) { if (d.cz === 'fit') API.cmpZoom(1); else API.cmpZoom(CP.z * (d.cz === 'in' ? 1.4 : 1 / 1.4)); }
  else if (d.chl) { CP.hl = !CP.hl; API.cmpSheet(); }
  else if (d.ckind) { CP.kind = d.ckind; CP.sel = null; API.cmpSheet(); API.cmpPanel(); }
  else if (d.cmore) { CP.more[d.cmore] = true; API.cmpPanel(); }
  else if (d.cg) { const same = CP.sel && CP.sel.g === d.cg && CP.sel.ri === +d.cr; API.cmpShow(d.cg, +d.cr, same ? CP.sel.pi + 1 : 0); }
  else if (d.carea) { const a = CP.R.overview.areas[+d.carea]; if (a) API.cmpFocus(API.cmpFrac(a.box, 'b')); }
  else if (d.mg) { CP.sel = { g: d.mg, ri: +d.mr, pi: +d.mp }; if (CP.kind !== 'all' && CP.kind !== d.mg) CP.kind = 'all'; if (+d.mr >= 8) CP.more[d.mg] = true;
    API.cmpSheet(); API.cmpPanel(); const row = cmo.querySelector('.crow.on'); if (row) row.scrollIntoView({ block: 'center', behavior: 'smooth' }); }
  else if (d.vall) { VS.all[d.vall] = true; CP.rawOpen = true; const r = cmo.querySelector('#cRaw'); if (r) r.innerHTML = API.verResHTML(); }
});
cmo.addEventListener('toggle', e => { if (e.target.classList && e.target.classList.contains('craw')) CP.rawOpen = e.target.open; }, true);
cmo.addEventListener('pointerdown', e => {
  if (e.button !== 0) return;
  const hd = e.target.closest('.chd'), wrap = cmo.querySelector('.cwrap');
  if (hd && wrap) { e.preventDefault(); const mv = ev => { const r = wrap.getBoundingClientRect(); CP.pos = Math.max(2, Math.min(98, (ev.clientX - r.left) / r.width * 100)); API.cmpClip(); }, up = () => { removeEventListener('pointermove', mv); removeEventListener('pointerup', up); }; addEventListener('pointermove', mv); addEventListener('pointerup', up); return; }
  if (e.target.closest('.cov') && !e.target.closest('.cm')) { const vw = cmo.querySelector('.cvw'), sx = e.clientX, sy = e.clientY, l = vw.scrollLeft, t = vw.scrollTop; const mv = ev => { vw.scrollLeft = l - (ev.clientX - sx); vw.scrollTop = t - (ev.clientY - sy); }, up = () => { removeEventListener('pointermove', mv); removeEventListener('pointerup', up); }; addEventListener('pointermove', mv); addEventListener('pointerup', up); }
});
addEventListener('resize', () => { if (cmo.classList.contains('show')) API.cmpClip(); });
/* Escape closes the comparison first, then the popups under it */
addEventListener('keydown', e => { if (e.key === 'Escape' && cmo.classList.contains('show')) { e.stopImmediatePropagation(); e.preventDefault(); API.cmpClose(); } }, true);
/* in the versions tab: the headline of the last comparison */
API.verMini = () => { const R = VS.res; if (!R) return ''; if (R.error) return '<p class="sample" style="color:var(--red)">' + esc(R.error) + '</p>';
  return '<div class="vres"><h4>' + esc((R.a || {}).label) + ' → ' + esc((R.b || {}).label) + '</h4><p style="margin:0">' + esc((R.overview || {}).headline || R.summary || '') + '</p></div>'; };
/* the sheet popup of the Workspace has no register layout */
{ const _op = openPage; openPage = (...a) => { mo.classList.remove('rp'); return _op(...a); }; }
/* and closing the popup always drops it, however the sheet popup is opened next. Only when it is there: classList.remove
   rewrites the class attribute even for a class that is absent, which would wake this observer again, for ever (the page froze). */
new MutationObserver(() => { if (!mo.classList.contains('show') && mo.classList.contains('rp')) mo.classList.remove('rp'); }).observe(mo, { attributes: true, attributeFilter: ['class'] });
/* the table of the Saved register as shown (also the first sheet of the all-data workbook) */
API.regTable = R => {
  const n = regDbN(R), fc = RG.fcols || [];
  const head = ['Drawing Number', 'Title', 'Latest revision', 'Stage', 'Discipline', 'Sheet type', 'Template', 'Levels', 'Revisions received', ...Array.from({ length: n }, (_, i) => 'R' + (i + 1)), 'Issue date', 'File', 'PDF path', 'Sheet', 'Received', 'Batch', ...fc.map(c => c[1])];
  const rows = R.map(r => [r.DrawingNumber, r.Title, r.LatestRevision, r.LatestStage, r.Discipline || r.DisciplineCode, r.SheetTypeCode, r.TemplateName, r.Levels, r.IssueCount, ...Array.from({ length: n }, (_, i) => r['R' + (i + 1)] || ''), r.IssueDate ? String(r.IssueDate).slice(0, 10) : '', r.FileName, r.PdfPath, r.Sheet, r.Received, r.BatchKey, ...fc.map(c => r[c[0]])].map(v => v ?? ''));
  const widths = [26, 44, 10, 10, 16, 12, 28, 20, 10, ...Array(n).fill(7), 12, 46, 40, 7, 20, 12, ...fc.map(() => 18)];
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
      const head = ['Drawing Number', 'Title', 'Rev', 'Stage', 'Discipline', 'Sheet type', 'Template', 'Levels', 'Revs', ...Array.from({ length: T.n }, (_, i) => 'R' + (i + 1)), 'File', 'PDF path', 'Sheet', 'Received', 'Batch'];
      const rows = R.map(r => [r.DrawingNumber, r.Title, r.LatestRevision, r.LatestStage, r.Discipline || r.DisciplineCode, r.SheetTypeCode, r.TemplateName, r.Levels, r.IssueCount, ...Array.from({ length: T.n }, (_, i) => r['R' + (i + 1)] || ''), r.FileName, r.PdfPath, r.Sheet, r.Received, r.BatchKey].map(v => v ?? ''));
      const w = [2.3, 3.4, .6, .7, 1.1, .8, 1.4, 1.2, .5, ...Array(T.n).fill(.55), 2.2, 2.6, .5, 1.4, .8];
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
    await pr.set('Loading the list of register pages from the server…', .1);
    /* without their words: those are loaded 25 pages at a time while the workbook is built (604 sheets were 150 MB at once) */
    const list = await API.req('GET', '/pages?register=true&words=false');
    if (!list.length) { pr.close(); toast('Nothing saved in the register yet'); return; }
    const R = [];
    for (const x of list) { let pg = pageById(x.id); if (!pg) { pg = API.hydrate(x); if (pg && x.wordCount) pg._light = x.wordCount; } if (pg) R.push(pg); }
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
  checkcodes: { label: 'Checks', key: 'Code', note: 'Every check with its weight in the "Needs attention first" order. Info checks never stop a page being auto-accepted. Turn a check off to stop it being raised.', cols: [['Code', 'Code', 150, 'mono'], ['Severity', 'Severity', 80], ['AttentionRank', 'Rank', 60, 'int'], ['ShortNote', 'Note on the list', 360], ['Stage', 'Where', 100], ['IsActive', 'On', 40, 'bool']] }
};   // no Scales tab: scales are not checked against a list of standard ones (15 Dec)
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
    const r = await API.req('POST', '/rules/rerun', undefined, false, 900000);
    RU.data = null; await API.refreshIntel();
    toast(`Rules saved. ${r.pages} page${r.pages === 1 ? '' : 's'} checked again.`);
  } catch (e) { msg(''); toast('Not saved: ' + e.message); }
  finally { RU.busy = false; if ($('#ruBody')) API.paintRules(); }
};
API.refreshIntel = async () => {
  const list = await API.req('GET', '/pages/intel'), byId = new Map(list.map(x => [x.id, x]));
  const changed = []; for (const p of S.pages) { const x = byId.get(p.id); if (x && API.apply(p, x)) changed.push(p); }
  API.repaintAll(changed); RG.rows = null;
};

/* ---------- measuring: correct values, search synonyms, benchmark runs (saved on the server) ---------- */
API.measureOn = false;   // false when the database has not had patch_2026-12-14 yet
API.truthRows = [];      // [{ file, page, field, value }] as saved
API.synSent = '';
const SY = { rows: null, msg: '' };   // Search synonyms editor: working copy
const BN = { rows: null, msg: '' };   // Benchmark editor: working copy
const ACC_FIELDS = ['Drawing Number', 'Title', 'Revision', 'Stage', 'Scale'];   // the fields accuracy() measures

API.loadMeasure = M => {
  API.measureOn = !!M;
  if (M) {
    for (const k of Object.keys(S.synonyms)) delete S.synonyms[k];
    for (const x of M.synonyms || []) S.synonyms[x.term] = x.alts || [];
    S.bench = (M.bench || []).map(API.benchIn);
    API.truthRows = M.truth || [];
  } else setTimeout(() => toast('Correct values, search synonyms and benchmark runs can\'t be saved yet: run db/patch_2026-12-14_truth_synonyms_bench.sql on the database.'), 900);
  API.synSent = JSON.stringify(S.synonyms);
};
API.benchIn = b => ({ m: b.method, pages: b.pages, min: +b.minutes, acc: b.acc == null ? null : +b.acc, edits: b.edits == null ? null : +b.edits, note: b.note || '' });
API.synRows = obj => Object.entries(obj).map(([term, alts]) => ({ term, alts }));

/* correct values are kept by file name and page number; S.truth (page id → field → value) is rebuilt from them */
API.mapTruth = () => {
  const names = Object.fromEntries(S.fieldDefs.map(f => [f.name.toLowerCase(), f.name])), by = new Map();
  for (const r of API.truthRows) {
    const k = String(r.file).toLowerCase() + '\u0001' + r.page;
    if (!by.has(k)) by.set(k, {});
    by.get(k)[names[String(r.field).toLowerCase()] || r.field] = r.value;
  }
  for (const k of Object.keys(S.truth)) delete S.truth[k];
  for (const p of S.pages) { const g = by.get(String(p.file || '').toLowerCase() + '\u0001' + p.pageNo); if (g) S.truth[p.id] = g; }
  return by.size;
};
{ const _d = V.dashboard; V.dashboard = () => { API.mapTruth(); return _d(); }; }

/* a small CSV reader: quoted values, "" inside quotes, line breaks inside quotes, comma or semicolon */
API.parseCsv = text => {
  text = String(text).replace(/^﻿/, '');
  const first = text.split(/\r?\n/, 1)[0], sep = !first.includes(',') && first.includes(';') ? ';' : ',';
  const rows = []; let row = [], cell = '', q = false;
  for (let i = 0; i < text.length; i++) {
    const ch = text[i];
    if (q) { if (ch === '"') { if (text[i + 1] === '"') { cell += '"'; i++; } else q = false; } else cell += ch; }
    else if (ch === '"') q = true;
    else if (ch === sep) { row.push(cell); cell = ''; }
    else if (ch === '\n' || ch === '\r') { if (ch === '\r' && text[i + 1] === '\n') i++; row.push(cell); rows.push(row); row = []; cell = ''; }
    else cell += ch;
  }
  if (cell !== '' || row.length) { row.push(cell); rows.push(row); }
  return rows.filter(r => r.some(c => c.trim() !== ''));
};
API.truthFromCsv = text => {
  const R = API.parseCsv(text); if (!R.length) throw new Error('the file is empty');
  const h = R[0].map(x => x.trim().toLowerCase()), ix = ['file', 'page', 'field', 'value'].map(k => h.indexOf(k));
  let body = R.slice(1), line0 = 2;
  if (ix.some(i => i < 0)) {
    if (h.some(x => ['file', 'page', 'field', 'value'].includes(x))) throw new Error('the header row must have the columns File, Page, Field and Value');
    ix.splice(0, 4, 0, 1, 2, 3); body = R; line0 = 1;   // no header row: the columns are in that order
  }
  return body.map((r, n) => {
    const file = String(r[ix[0]] || '').trim().split(/[\\/]/).pop(), ps = String(r[ix[1]] || '').trim(), field = String(r[ix[2]] || '').trim();
    if (!file) throw new Error(`line ${n + line0}: File is empty`);
    if (!/^\d+$/.test(ps) || +ps < 1) throw new Error(`line ${n + line0}: Page must be a whole number from 1 (found "${ps}")`);
    if (!field) throw new Error(`line ${n + line0}: Field is empty`);
    return { file, page: +ps, field, value: String(r[ix[3]] ?? '').trim() };
  });
};
API.uploadTruth = async f => {
  let rows;
  try { rows = API.truthFromCsv(await f.text()); } catch (e) { toast('The CSV was not loaded: ' + e.message); return; }
  if (API.on && API.measureOn) {
    try { await API.req('PUT', '/truth', rows); } catch (e) { toast('Correct values not saved: ' + e.message); return; }
  }
  API.truthRows = rows; API.mapTruth();
  const sheets = new Set(rows.map(r => r.file.toLowerCase() + '\u0001' + r.page)).size, n = Object.keys(S.truth).length;
  S.log.unshift([`Correct values loaded: ${rows.length} values for ${sheets} sheets`, 'You', now()]);
  render();
  toast(`${rows.length} correct values for ${sheets} sheet${sheets === 1 ? '' : 's'}${API.on && API.measureOn ? ' saved' : ' loaded (not saved: the server is not ready)'} · ${n} page${n === 1 ? '' : 's'} in the workspace ${n === 1 ? 'has' : 'have'} correct values now`);
};
API.clearTruth = async () => {
  if (!API.truthRows.length) { toast('No correct values to clear'); return; }
  if (!confirm(`Remove all ${API.truthRows.length} correct values? Accuracy on the Overview will be empty until a CSV is uploaded again.`)) return;
  if (API.on && API.measureOn) { try { await API.req('DELETE', '/truth'); } catch (e) { toast('Not cleared: ' + e.message); return; } }
  API.truthRows = []; API.mapTruth(); render(); toast('Correct values cleared');
};
/* a CSV of the loaded pages, filled in with what was read, to correct by hand and upload again */
API.truthTemplate = () => {
  const ps = S.pages.filter(p => p.quality !== 'None'); if (!ps.length) { toast('No pages loaded'); return; }
  const rows = [];
  for (const p of ps) for (const k of ACC_FIELDS) { const v = val(p, k); rows.push([p.file, p.pageNo, k, Array.isArray(v) ? v.join(' ') : String(v ?? '')]); }
  download(`ExtractIQ_correct_values_${stamp()}.csv`, X.csv(['File', 'Page', 'Field', 'Value'], rows), 'text/csv;charset=utf-8');
  toast(`${rows.length} rows downloaded. Check every value against the sheet before uploading it as correct values.`);
};
/* accuracy per template: where values are wrong, and whether they came from the box or from a fallback */
const accSame = (p, k, g) => ENG.norm(val(p, k)) === ENG.norm(g[k]);
API.tplLabel = p => p.tplId ? (tplName(p.tplId) || 'Template ' + p.tplId) : 'No template (read by labels)';
API.accByTemplate = () => {
  const by = new Map();
  for (const p of S.pages) {
    const g = S.truth[p.id]; if (!g) continue;
    const key = p.tplId || 0;
    if (!by.has(key)) by.set(key, { name: API.tplLabel(p), pages: 0, per: Object.fromEntries(ACC_FIELDS.map(k => [k, [0, 0]])), ok: 0, tot: 0 });
    const R = by.get(key); R.pages++;
    for (const k of ACC_FIELDS) { if (g[k] == null) continue; const c = accSame(p, k, g) ? 1 : 0; R.per[k][0] += c; R.per[k][1]++; R.ok += c; R.tot++; }
  }
  return [...by.values()].sort((a, b) => b.pages - a.pages);
};
API.accTplHTML = () => {
  const T = API.accByTemplate(); if (!T.length) return '';
  const cell = ([c, t]) => !t ? '<td class="n">—</td>' : `<td class="n" style="${c / t < .95 ? 'color:var(--amb,#a2600d);font-weight:600' : ''}" title="${c} of ${t} correct">${Math.round(c / t * 100)}%</td>`;
  return `<h3 style="margin:14px 0 4px;font-size:14px">By template</h3><p class="sub" style="margin:0 0 6px">Below 95% is shown in amber. Settings > Correct values > Download differences lists every wrong value and where it was read from.</p><div class="tw"><table><thead><tr><th>Template</th><th class="n">Pages</th>${ACC_FIELDS.map(k => `<th class="n">${esc(k)}</th>`).join('')}<th class="n">All</th></tr></thead><tbody>${T.map(R => `<tr><td>${esc(R.name)}</td><td class="n">${R.pages}</td>${ACC_FIELDS.map(k => cell(R.per[k])).join('')}${cell([R.ok, R.tot])}</tr>`).join('')}</tbody></table></div>`;
};
API.truthDiffs = () => {
  const rows = [];
  for (const p of S.pages) {
    const g = S.truth[p.id]; if (!g) continue;
    for (const k of ACC_FIELDS) if (g[k] != null && !accSame(p, k, g)) { const f = (p.fields || {})[k] || {}; rows.push([p.file, p.pageNo, API.tplLabel(p), k, String(val(p, k) ?? ''), g[k], f.src || '', f.conf != null ? Math.round(f.conf * 100) + '%' : '']); }
  }
  if (!Object.keys(S.truth).length) { toast('No page in the workspace has correct values yet'); return; }
  if (!rows.length) { toast('No differences: every checked value matches its correct value'); return; }
  download(`ExtractIQ_differences_${stamp()}.csv`, X.csv(['File', 'Page', 'Template', 'Field', 'Read', 'Correct', 'Read from', 'Confidence'], rows), 'text/csv;charset=utf-8');
  toast(`${rows.length} difference${rows.length === 1 ? '' : 's'} downloaded`);
};
API.truthHTML = () => {
  API.mapTruth();
  const sheets = new Set(API.truthRows.map(r => String(r.file).toLowerCase() + '\u0001' + r.page)).size, n = Object.keys(S.truth).length;
  return `<p class="sub">Correct values are what the sheets really say. Accuracy on the Overview compares them with what was read: ${ACC_FIELDS.join(', ')}. Upload a CSV with the columns <b>File, Page, Field, Value</b>, one row per value (Page is the sheet number in the PDF, from 1). Uploading again replaces the whole set.</p>
  <div class="panel" style="max-width:760px;display:grid;gap:12px"><div><b>${API.truthRows.length.toLocaleString()}</b> values for <b>${sheets}</b> sheet${sheets === 1 ? '' : 's'} ${API.on && API.measureOn ? 'saved on the local server' : '<span style="color:var(--red)">not saved: ' + (API.on ? 'run db/patch_2026-12-14_truth_synonyms_bench.sql' : 'the local server is not connected') + '</span>'} · <b>${n}</b> of the pages in the workspace have correct values</div>
  <div class="row"><label class="btn pri">Upload CSV<input type="file" id="gtUp" accept=".csv,text/csv" hidden></label><button class="btn" id="gtTpl" title="A CSV of the loaded pages with what was read. Correct it by hand, then upload it">Download a CSV to fill in</button><button class="btn" id="gtDiff" title="Every value that differs from its correct value, with the template and where it was read from" ${n ? '' : 'disabled'}>Download differences</button><button class="btn" id="gtClr" style="color:var(--red);border-color:var(--red)" ${API.truthRows.length ? '' : 'disabled'}>Clear correct values</button></div></div>`;
};

/* Settings > Search synonyms: editable when the server keeps them */
API.synHTML = () => {
  if (!SY.rows) SY.rows = Object.entries(S.synonyms).map(([term, alts]) => ({ term, alts: alts.join(', ') }));
  return `<p class="sub">Search treats these as the same thing. Towers and levels (T01, TOWER 1, L26) are expanded automatically. Separate the other words with commas.</p><div class="panel" style="padding:6px 10px;max-width:980px"><div class="tw set"><table class="fdt"><thead><tr><th>Term</th><th>Also matches</th><th></th></tr></thead><tbody>${SY.rows.map((r, i) => `<tr><td><input data-sy="${i}|term" value="${esc(r.term)}" style="width:220px" aria-label="Term"></td><td><input data-sy="${i}|alts" value="${esc(r.alts)}" style="width:560px" aria-label="Also matches"></td><td><button class="ic" data-sydel="${i}" aria-label="Remove row" title="Remove">✕</button></td></tr>`).join('')}</tbody></table></div><button class="btn sm" data-syadd="1" style="margin:8px 0 4px">+ Add term</button></div>
  <div class="row" style="margin-top:12px"><button class="btn pri" id="sySave">Save synonyms</button><button class="btn" id="syUndo">Undo changes</button><span class="sample" id="syMsg">${esc(SY.msg)}</span></div>`;
};
API.saveSyn = async () => {
  const obj = {}, msg = t => { SY.msg = t; const m = $('#syMsg'); if (m) m.textContent = t; };
  for (const [i, r] of SY.rows.entries()) {
    const term = String(r.term || '').trim().toUpperCase(), alts = [...new Set(String(r.alts || '').split(/[,|]/).map(x => x.trim().toUpperCase()).filter(x => x && x !== term))];
    if (!term && !alts.length) continue;
    if (!term) { msg(`Row ${i + 1}: the term is empty.`); return; }
    if (!alts.length) { msg(`Row ${i + 1}: ${term} has nothing it also matches.`); return; }
    if (obj[term]) { msg(`Row ${i + 1}: ${term} is listed twice.`); return; }
    obj[term] = alts;
  }
  try {
    msg('Saving…');
    await API.req('PUT', '/synonyms', API.synRows(obj));
    for (const k of Object.keys(S.synonyms)) delete S.synonyms[k];
    Object.assign(S.synonyms, obj); API.synSent = JSON.stringify(S.synonyms);
    SY.rows = null; SY.msg = ''; render(); toast(`${Object.keys(obj).length} search terms saved`);
  } catch (e) { msg('Not saved: ' + e.message); }
};

/* Settings > Benchmark: the measured runs on the Overview */
const BN_COLS = [['m', 'Method', 220], ['pages', 'Pages', 70, 'num'], ['min', 'Minutes', 80, 'num'], ['acc', 'Fields correct %', 110, 'num'], ['edits', 'Edits per page', 100, 'num'], ['note', 'Note', 260]];
API.benchHTML = () => {
  if (!API.measureOn) return `<p class="sub">Benchmark runs can't be saved yet. ${API.on ? 'Run db/patch_2026-12-14_truth_synonyms_bench.sql on the database, then reload this page.' : 'The local server is not connected.'}</p>`;
  if (!BN.rows) BN.rows = S.bench.map(b => ({ ...b }));
  return `<p class="sub">One row per method, measured on the same set of PDFs: minutes from upload to the last accepted sheet, the share of fields correct with no edit, and edits per page. Leave Fields correct empty on the ExtractIQ row to show the live accuracy from the correct values. A note of "placeholder" marks a figure that is not measured yet; it is removed when you change the figures.</p>
  <div class="panel" style="padding:6px 10px;max-width:1000px"><div class="tw set"><table class="fdt"><thead><tr>${BN_COLS.map(c => `<th>${c[1]}</th>`).join('')}<th></th></tr></thead><tbody>${BN.rows.map((r, i) => `<tr>${BN_COLS.map(c => `<td><input data-bn="${i}|${c[0]}" value="${esc(r[c[0]] ?? '')}" style="width:${c[2]}px" ${c[3] ? 'inputmode="decimal"' : ''} aria-label="${c[1]}"></td>`).join('')}<td><button class="ic" data-bndel="${i}" aria-label="Remove row" title="Remove">✕</button></td></tr>`).join('')}</tbody></table></div><button class="btn sm" data-bnadd="1" style="margin:8px 0 4px">+ Add run</button></div>
  <div class="row" style="margin-top:12px"><button class="btn pri" id="bnSave">Save benchmark</button><button class="btn" id="bnUndo">Undo changes</button><span class="sample" id="bnMsg">${esc(BN.msg)}</span></div>`;
};
API.saveBench = async () => {
  const msg = t => { BN.msg = t; const m = $('#bnMsg'); if (m) m.textContent = t; };
  const out = [];
  try {
    for (const [i, r] of BN.rows.entries()) {
      const num = (v, label, whole) => { const s = String(v ?? '').trim().replace(/%$/, ''); if (s === '') return null; const n = Number(s); if (!isFinite(n) || n < 0 || (whole && !Number.isInteger(n))) throw new Error(`Row ${i + 1}: ${label} must be a ${whole ? 'whole ' : ''}number of 0 or more.`); return n; };
      const method = String(r.m || '').trim(), pages = num(r.pages, 'Pages', true), minutes = num(r.min, 'Minutes');
      if (!method && pages == null && minutes == null) continue;
      if (!method) throw new Error(`Row ${i + 1}: the method is empty.`);
      if (!pages) throw new Error(`Row ${i + 1}: Pages must be a whole number from 1.`);
      if (minutes == null) throw new Error(`Row ${i + 1}: Minutes is empty.`);
      const acc = num(r.acc, 'Fields correct'); if (acc != null && acc > 100) throw new Error(`Row ${i + 1}: Fields correct is a percentage from 0 to 100.`);
      out.push({ method, pages, minutes, acc, edits: num(r.edits, 'Edits per page'), note: String(r.note || '').trim() });
    }
  } catch (e) { msg(e.message); return; }
  try {
    msg('Saving…');
    await API.req('PUT', '/benchmarks', out);
    S.bench = out.map(API.benchIn); BN.rows = null; BN.msg = '';
    S.log.unshift([`Benchmark saved: ${out.length} run${out.length === 1 ? '' : 's'}`, 'You', now()]);
    render(); toast('Benchmark saved. The Overview shows the new figures.');
  } catch (e) { msg('Not saved: ' + e.message); }
};
/* the benchmark panel on the Overview */
API.benchPlaceholder = () => !API.measureOn || !S.bench.length || S.bench.some(b => /placeholder/i.test(b.note || ''));
API.benchSub = () => API.benchPlaceholder() ? 'Placeholder figures until the measured runs are entered in Settings > Benchmark' : `Measured runs · ${S.bench.map(b => b.pages).filter((v, i, a) => a.indexOf(v) === i).join(' / ')} PDFs`;
API.benchTable = acc => {
  const isNum = v => typeof v === 'number' && isFinite(v), fmt = v => isNum(v) ? String(Math.round(v * 100) / 100) : '—';
  const live = acc && acc.all != null ? Math.round(acc.all * 100) + '% <span class="sample">live</span>' : '—';
  return `<thead><tr><th>Method</th><th class="n">Pages</th><th class="n">Minutes</th><th class="n">Fields correct</th><th class="n">Edits per page</th></tr></thead><tbody>${S.bench.map(b => `<tr><td>${esc(b.m)}${/placeholder/i.test(b.note || '') ? ' <span class="sample">placeholder</span>' : ''}</td><td class="n">${esc(b.pages ?? '')}</td><td class="n">${fmt(b.min)}</td><td class="n">${isNum(b.acc) ? fmt(b.acc) + '%' : b.m === 'ExtractIQ' ? live : '—'}</td><td class="n">${fmt(b.edits)}</td></tr>`).join('')
    || '<tr><td colspan="5" class="sample">No runs yet: add them in Settings > Benchmark</td></tr>'}</tbody>`;
};

/* ---------- events for the new parts ---------- */
view.addEventListener('click', e => {
  const t = e.target.closest('[data-rdw],[data-rsort],#rdtX,#rdMore,[data-rutab],[data-ruadd],[data-rudel],[data-syadd],[data-sydel],[data-bnadd],[data-bndel],#rdbX,#rdbP,#rdbA,#rdbC,#rdbR,#ruSave,#ruReload,#sySave,#syUndo,#bnSave,#bnUndo,#gtTpl,#gtClr,#gtDiff'); if (!t) return;
  const d = t.dataset;
  if (d.syadd) { SY.rows.push({ term: '', alts: '' }); render(); const i = document.querySelectorAll('[data-sy$="|term"]'); if (i.length) i[i.length - 1].focus(); return; }
  if (d.sydel != null) { SY.rows.splice(+d.sydel, 1); render(); return; }
  if (d.bnadd) { BN.rows.push({ m: '', pages: '', min: '', acc: '', edits: '', note: '' }); render(); return; }
  if (d.bndel != null) { BN.rows.splice(+d.bndel, 1); render(); return; }
  if (t.id === 'sySave') { API.saveSyn(); return; }
  if (t.id === 'syUndo') { SY.rows = null; SY.msg = ''; render(); return; }
  if (t.id === 'bnSave') { API.saveBench(); return; }
  if (t.id === 'bnUndo') { BN.rows = null; BN.msg = ''; render(); return; }
  if (t.id === 'gtTpl') { API.truthTemplate(); return; }
  if (t.id === 'gtClr') { API.clearTruth(); return; }
  if (t.id === 'gtDiff') { API.truthDiffs(); return; }
  if (d.rdw) { API.regPopup(+d.rdw); return; }
  if (d.rsort) { if (RG.sk === d.rsort) RG.sd = -RG.sd; else { RG.sk = d.rsort; RG.sd = d.rsort === 'Received' || d.rsort === 'IssueCount' ? -1 : 1; } API.paintRegDb(); return; }
  if (t.id === 'rdtX') { RG.tf = {}; RG.lim = 0; API.paintRegDb(); return; }
  if (t.id === 'rdMore') { RG.lim = (RG.lim || 500) + 500; API.paintRegDb(); return; }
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
  if (t.id === 'rdq') { RG.q = t.value; RG.lim = 0; clearTimeout(API.rdqT); API.rdqT = setTimeout(API.paintRegDb, 150); return; }
  if (t.id === 'ruTest') { RU.test = t.value; API.ruTest(); return; }
  if (t.dataset && t.dataset.sy) { const [i, k] = t.dataset.sy.split('|'); SY.rows[+i][k] = t.value; return; }
  if (t.dataset && t.dataset.bn) {
    const [i, k] = t.dataset.bn.split('|'), r = BN.rows[+i]; r[k] = t.value;
    if (k !== 'note' && k !== 'm' && /^placeholder$/i.test(String(r.note || '').trim())) { r.note = ''; const n = $(`[data-bn="${i}|note"]`); if (n) n.value = ''; }   // a changed figure is no longer a placeholder
    return;
  }
  if (t.dataset && t.dataset.ru) { const [i, k] = t.dataset.ru.split('|'), c = RU_DEF[RU.tab].cols.find(x => x[0] === k); RU.data[RU.tab][+i][k] = c[3] === 'bool' ? t.checked : c[3] === 'int' ? (t.value.trim() === '' ? null : +t.value) : t.value; if (RU.tab === 'numberformats') API.ruTest(); }
});
view.addEventListener('change', e => { const t = e.target; if (t.id === 'gtUp') { const f = t.files && t.files[0]; t.value = ''; if (f) API.uploadTruth(f); return; } if (t.id === 'rdw') { RG.win = t.value; API.paintRegDb(); return; } if (t.dataset && t.dataset.rtile != null) { RG.tf[t.dataset.rtile] = t.value; RG.lim = 0; API.paintRegDb(); return; } if (t.type === 'checkbox' && t.dataset && t.dataset.ru) { const [i, k] = t.dataset.ru.split('|'); RU.data[RU.tab][+i][k] = t.checked; } });
mo.addEventListener('click', e => {
  const r = e.target.closest('[data-rpshow]'); if (r) { e.stopPropagation(); API.regPopup(+mo.dataset.rpd, +r.dataset.rpshow); return; }
  if (e.target.closest('[data-rpraw]')) { e.stopPropagation(); openRaw(mo.rpPage); return; }
  const fv = e.target.closest('[data-rpf],[data-rpr]'), p = mo.rpPage;
  if (fv && p && mo.rpV) { e.stopPropagation(); const bx = fv.dataset.rpf != null ? (p.fields[fv.dataset.rpf] || {}).box : (oldestFirst(p)[+fv.dataset.rpr] || {}).box; if (bx) mo.rpV.focus(padBox(bx, .02)); return; } });

/* a re-upload replaced a stored document: drop its pages here. The server removed those not in the register; sheets in the
   register stay there (hidden from the workspace) until the new copy's sheet is accepted. */
API.dropDoc = docId => {
  const old = S.pages.filter(p => p.docId === docId); if (!old.length) return;
  const gone = new Set(old.map(p => p.id));
  for (let i = S.pages.length - 1; i >= 0; i--) if (gone.has(S.pages[i].id)) S.pages.splice(i, 1);
  PIX.n = -1;   // the page lookup must be rebuilt: the replacing pages can bring the count back to the same number
  old.forEach(p => { API.sent.delete(p.id); API.full.delete(p.id); API.linesSent.delete(p.id); API.failed.delete(p.id); if (p.docKey) { fileRefs.delete(p.docKey); docCache.delete(p.docKey); } });
  if (gone.has(WS.sel)) { WS.sel = null; WS.shownSel = null; }
  RG.rows = null; RG.gaps = null;
};

/* Clear the workspace: removes the pages of the batch shown (or of every batch) so a new set can be uploaded.
   On the server it also removes their register entries and stored PDFs. Templates, rules and settings stay. */
API.clearWorkspace = async () => {
  if (UP.running) { toast('Wait for the upload to finish first'); return; }
  const b = curBatch(), all = b === 'all';
  const ps = all ? S.pages.slice() : S.pages.filter(p => p.batch === b);
  if (!ps.length) { toast('Nothing to clear'); return; }
  const ver = ps.filter(p => p.status === 'Verified' && p.docId).length, n = ps.length, pl = k => `${k} page${k === 1 ? '' : 's'}`, open = n - ver;
  if (!confirm(`Clear ${all ? 'ALL batches' : 'batch ' + b} from the workspace?\n\n` +
    (API.on && ver ? `${pl(ver)} accepted: kept in the register with all their data.\n` : '') +
    (open ? `${pl(open)} NOT accepted: will be deleted. Use Accept… first to keep them.\n` : '') +
    '\nTemplates, drawing rules and settings are kept. The next drop starts a new batch.')) return;
  if (API.on) {                                   // anything verified but not yet saved must reach the server first
    for (let k = 0; k < 20 && API.pending(); k++) { await API.flush(); await new Promise(r => setTimeout(r, 150)); }
    if (API.pending()) { toast('Pages are still being saved. Try again in a moment.'); return; }
  }
  for (let k = 0; API.busy && k < 600; k++) await new Promise(r => setTimeout(r, 100));   // let a running save finish first (at most a minute)
  if (API.busy) { toast('A save is still running. Try again in a moment.'); return; }
  API.busy = true;
  try {
    let res = null;
    if (API.on) { API.show('saving', 'Clearing…'); res = await API.req('POST', '/workspace/clear', { batch: all ? null : b }); }
    const gone = new Set(ps.map(p => p.id));
    for (let i = S.pages.length - 1; i >= 0; i--) if (gone.has(S.pages[i].id)) S.pages.splice(i, 1);
  PIX.n = -1;   // the page lookup must be rebuilt: the replacing pages can bring the count back to the same number
    ps.forEach(p => { API.sent.delete(p.id); API.full.delete(p.id); API.linesSent.delete(p.id); API.failed.delete(p.id); if (p.docKey) { fileRefs.delete(p.docKey); docCache.delete(p.docKey); } });
    for (let i = S.batches.length - 1; i >= 0; i--) if (all || S.batches[i].id === b) { API.batchSent.delete(S.batches[i].id); S.batches.splice(i, 1); }
    WS.sel = null; WS.shownSel = null; WS.batch = 'latest'; RG.rows = null; RG.gaps = null; RG.tf = {};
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

/* Settings > Controls: Save PDFs switch (kept on the server, off by default) and Clear register database (type CLEAR to confirm). */
API.ct = null;
API.controlsHTML = () => { setTimeout(API.paintControls); return '<div id="ctBody"><p class="sample">Loading…</p></div>'; };
API.paintControls = async () => {
  const el = $('#ctBody'); if (!el) return;
  if (!API.on) { el.innerHTML = '<p class="sample">The local server is not connected, so the controls are not available.</p>'; return; }
  try { API.ct = await API.req('GET', '/controls'); } catch (e) { el.innerHTML = `<p class="sample" style="color:var(--red)">Could not load the controls: ${esc(e.message)}</p>`; return; }
  if (!$('#ctBody')) return;
  const c = API.ct;
  el.innerHTML = `<div class="panel ctp"><div class="ctr"><div><h3>Save PDFs</h3><p class="sample">Keep a copy of every uploaded PDF on this computer (<span class="mono">${esc(c.storage)}</span>), so a sheet can show its drawing after the page is reloaded. Off: only the extracted data is kept. Applies to files uploaded from now on.</p></div>
    <label class="sw"><input type="checkbox" id="ctSave" ${c.savePdfs ? 'checked' : ''}><i></i><span>${c.savePdfs ? 'On' : 'Off'}</span></label></div></div>
  <div class="panel ctp ctd"><div class="ctr"><div><h3>Clear register database</h3><p class="sample">Deletes every drawing in the register, all its revision history and all accepted versions (${c.drawings} drawings, ${c.versions} versions). Accepted sheets in the workspace go back to Needs review. Templates, fields, drawing rules and settings are kept. This cannot be undone.</p></div></div>
    <div class="row" style="margin-top:10px"><input id="ctWord" placeholder="Type CLEAR to confirm" autocomplete="off" style="width:210px"><button class="btn dng" id="ctClear" disabled>Clear register database</button></div></div>`;
};
document.addEventListener('change', async e => {
  if (e.target.id !== 'ctSave') return;
  const on = e.target.checked; e.target.disabled = true;
  try { await API.req('PUT', '/controls/savepdfs', { on }); toast(on ? 'Save PDFs is on: new uploads are kept on this computer' : 'Save PDFs is off: PDFs are not kept'); }
  catch (x) { e.target.checked = !on; toast('Not changed: ' + x.message); }
  e.target.disabled = false; const s = e.target.parentElement.querySelector('span'); if (s) s.textContent = e.target.checked ? 'On' : 'Off';
});
document.addEventListener('input', e => { if (e.target.id === 'ctWord') { const b = $('#ctClear'); if (b) b.disabled = e.target.value.trim() !== 'CLEAR'; } });
document.addEventListener('click', async e => {
  const b = e.target.closest('#ctClear'); if (!b || b.disabled) return;
  e.preventDefault(); e.stopPropagation();
  if (UP.running || API.rescanning) { toast('Wait for the upload or rescan to finish first'); return; }
  b.disabled = true; b.textContent = 'Clearing…';
  try {
    for (let k = 0; k < 20 && API.pending(); k++) { await API.flush(); await new Promise(r => setTimeout(r, 150)); }
    const r = await API.req('POST', '/controls/clear-register', { confirm: $('#ctWord').value.trim() });
    toast(`Register cleared: ${r.drawings} drawings and ${r.versions} versions removed`);
    setTimeout(() => location.reload(), 900);
  } catch (x) { b.textContent = 'Clear register database'; b.disabled = false; toast('Not cleared: ' + x.message); }
}, true);

/* Remove one file from the workspace (the × on a page in the list, or More > Remove this file). Every page of that file goes:
   pages not accepted are deleted, accepted pages stay in the register with all their data and are only hidden here.
   The same file can be dropped again afterwards. */
API.removeFile = async id => {
  const p0 = S.pages.find(p => p.id === id); if (!p0) return;
  if (UP.running) { toast('Wait for the upload to finish first'); return; }
  if (API.rescanning) { toast('Wait for the rescan to finish first'); return; }
  const ps = p0.docKey ? S.pages.filter(p => p.docKey === p0.docKey && p.batch === p0.batch) : [p0];
  const pl = k => `${k} page${k === 1 ? '' : 's'}`;
  // no confirmation: the toast below says what happened (pages not accepted are deleted, accepted ones stay in the register)
  if (API.on) {
    for (let k = 0; k < 20 && API.pending(); k++) { await API.flush(); await new Promise(r => setTimeout(r, 150)); }
    if (API.pending()) { toast('Pages are still being saved. Try again in a moment.'); return; }
  }
  for (let k = 0; API.busy && k < 600; k++) await new Promise(r => setTimeout(r, 100));
  if (API.busy) { toast('A save is still running. Try again in a moment.'); return; }
  API.busy = true;
  try {
    let res = null;
    if (API.on) { API.show('saving', 'Removing…'); res = await API.req('POST', '/workspace/remove', { pageKeys: ps.map(p => p.id) }); }
    const list = wsPages(), at = list.findIndex(p => p.id === id), gone = new Set(ps.map(p => p.id));
    const next = list.slice(at + 1).find(p => !gone.has(p.id)) || list.slice(0, Math.max(0, at)).reverse().find(p => !gone.has(p.id));
    for (let i = S.pages.length - 1; i >= 0; i--) if (gone.has(S.pages[i].id)) S.pages.splice(i, 1);
    PIX.n = -1;
    ps.forEach(p => { API.sent.delete(p.id); API.full.delete(p.id); API.linesSent.delete(p.id); API.failed.delete(p.id); });
    if (p0.docKey && !S.pages.some(p => p.docKey === p0.docKey)) { fileRefs.delete(p0.docKey); docCache.delete(p0.docKey); }
    if (gone.has(WS.sel)) { WS.sel = next ? next.id : null; WS.shownSel = null; }
    RG.rows = null; RG.gaps = null;
    const kept = res ? res.kept : 0;
    S.log.unshift([`Removed ${p0.file} from the workspace${kept ? ` (${pl(kept)} stay in the register)` : ''}`, 'You', now()]);
    if (API.on) API.show('ok');
    render();
    toast(`Removed ${p0.file}${kept ? ` · ${pl(kept)} kept in the register` : ''}`);
  } catch (e) { API.show('err', 'Not removed: ' + e.message); toast('Not removed: ' + e.message); }
  finally { API.busy = false; }
};
/* the × sits inside the page's own button, so it is caught first; the More menu closes on a click outside it or on one of its items */
document.addEventListener('click', e => {
  const x = e.target.closest('[data-wx]');
  if (x) { e.preventDefault(); e.stopPropagation(); const m = x.closest('details.wmore'); if (m) m.open = false; API.removeFile(+x.dataset.wx); return; }
  document.querySelectorAll('details.wmore[open]').forEach(d => { if (!d.contains(e.target) || e.target.closest('.wmenu .btn')) d.open = false; });
}, true);

/* Rescan: read the pages of the batch shown (or of every batch) again from their stored words, with the current templates,
   fields and rules. The user picks whether accepted pages are left as they are or read again too. A rescanned accepted page
   is no longer accepted, so it leaves the register until it is accepted again. Hand edits and hand-picked templates are reset. */
API.rescan = () => {
  if (UP.running) { toast('Wait for the upload to finish first'); return; }
  if (API.rescanning) { toast('A rescan is already running'); return; }
  const b = curBatch(), all = b === 'all';
  const ps = all ? S.pages.slice() : S.pages.filter(p => p.batch === b);
  if (!ps.length) { toast('Nothing to rescan'); return; }
  const ver = ps.filter(p => p.status === 'Verified').length, pl = k => `${k} page${k === 1 ? '' : 's'}`;
  const box = document.createElement('div'); box.className = 'mo show';
  box.innerHTML = `<div class="panel" style="width:min(520px,100%);display:grid;gap:10px">
    <h3 style="margin:0">Rescan ${all ? 'all batches' : 'batch ' + esc(b)}?</h3>
    <p class="sample" style="margin:0">Pages are read again with the current templates, fields and rules. Values changed by hand and templates chosen by hand on the rescanned pages are reset.</p>
    <button class="btn pri" data-rsc="open" style="justify-content:space-between;text-align:left"${ps.length - ver ? '' : ' disabled'}>Rescan all except accepted<span class="sample" style="color:inherit">${pl(ps.length - ver)}</span></button>
    <button class="btn" data-rsc="all" style="justify-content:space-between;text-align:left">Complete rescan<span class="sample">${pl(ps.length)}</span></button>
    ${ver ? `<p class="sample" style="margin:0;color:var(--amb)">A complete rescan also reopens the ${pl(ver)} already accepted: they leave the register until they are accepted again.</p>` : ''}
    <button class="btn" data-rsc="0">Cancel</button></div>`;
  document.body.appendChild(box);
  box.onclick = e => {
    const x = e.target.closest('[data-rsc]'); if (!x && e.target !== box) return;
    if (x && x.disabled) return;
    box.remove(); if (!x || x.dataset.rsc === '0') return;
    const full = x.dataset.rsc === 'all';
    if (full && ver && !confirm(`Complete rescan: ${pl(ver)} already accepted will be reopened and taken out of the register until they are accepted again.\n\nContinue?`)) return;
    API.runRescan(full ? ps : ps.filter(p => p.status !== 'Verified'), full, all ? 'all batches' : 'batch ' + b);
  };
};
API.runRescan = async (ps, full, what) => {
  API.rescanning = true;
  const pl = k => `${k} page${k === 1 ? '' : 's'}`;
  let n = 0, skip = 0, reopened = 0;
  const autoBefore = ps.filter(p => p.status === 'Auto').length;
  // progress card at the top of the workspace (same place as the upload card)
  const R = API.rs = { what, total: ps.length, done: 0, t0: performance.now(), running: true, moved: 0, toTpl: 0, note: '' };
  let tick = performance.now();
  const fixed = repairTemplates();   // templates whose saved labels do not fit their own source page are learned again first
  schedWs();
  try {
    for (let i = 0; i < ps.length; i++) {
      const p = ps[i];
      if (p.quality !== 'None' && !(p.words && p.words.length)) { skip++; R.done++; continue; }   // no stored words: reading again would empty it
      if (p.status === 'Verified') reopened++;
      const was = p.tplId || null;
      // a hand-picked template is cleared, so ENG.extract scores every active template again (templates made since the upload included)
      p.status = null; p.forceTpl = null; p.revsManual = false; p.revs = null; p.cellRead = 0;
      ENG.extract(p, CTX()); n++; R.done++;
      if ((p.tplId || null) !== was) { R.moved++; if (!was && p.tplId) R.toTpl++; }
      /* a pause for the screen every 40 ms of work, through a message: timers are slowed to one a second when the window is not in front */
      if (performance.now() - tick > 40) { schedWs(); await new Promise(r => { const ch = new MessageChannel(); ch.port1.onmessage = () => r(); ch.port2.postMessage(0); }); tick = performance.now(); }
    }
    S.pages.forEach(p => ENG.checks(p, CTX()));   // duplicates and the like depend on the other pages
    if (reopened) { RG.rows = null; RG.gaps = null; }
    const autoAfter = ps.filter(p => p.status === 'Auto').length, nr = ps.filter(p => p.status === 'NeedsReview').length;
    R.note = `${pl(n)} read again · template changed on ${R.moved}${R.toTpl ? ` (${R.toTpl} now matched)` : ''} · Auto ${autoBefore} → ${autoAfter} · ${nr} need review`
      + (() => { const rl = fixed.filter(x => !x.labs), lk = fixed.filter(x => x.labs); return (rl.length ? ` · labels learned again for ${rl.length} template${rl.length > 1 ? 's' : ''} (${rl.map(x => x.before.toFixed(2) + ' → ' + x.after.toFixed(2)).join(', ')})` : '') + (lk.length ? ` · boxes linked to their own labels in ${lk.length} template${lk.length > 1 ? 's' : ''}` : ''); })() + (reopened ? ` · ${reopened} reopened, out of the register until accepted again` : '') + (skip ? ` · ${pl(skip)} skipped: no stored words` : '');
    S.log.unshift([`Rescanned ${what}: ${pl(n)}${full ? ' (complete)' : ', accepted pages kept'}, template changed on ${R.moved}`, 'You', now()]);
    R.running = false; R.sec = Math.round((performance.now() - R.t0) / 1000);
    render(); badges(); API.kick();
    toast(`Rescanned ${pl(n)} · template changed on ${R.moved}`);
  } finally { API.rescanning = false; R.running = false; }
};
/* the top card shows the rescan while it runs, and its result until the next upload */
{
  const _paintUpst = paintUpst;
  paintUpst = () => {
    const R = API.rs, el = $('#upst');
    if (!R || !el || (!R.running && UP.t0 > R.t0)) return _paintUpst();
    const sec = Math.round((performance.now() - R.t0) / 1000), fmt = s => s >= 60 ? Math.floor(s / 60) + ' min ' + (s % 60) + ' s' : s + ' s';
    const left = R.running && R.done ? Math.round((R.total - R.done) * sec / R.done) : 0;
    el.innerHTML = `<div class="upst"><div class="row" style="justify-content:space-between;gap:6px 14px"><b>Rescan ${esc(R.what)} · ${R.running ? `${R.done} of ${R.total} pages` : `done in ${fmt(R.sec)}`}</b><span class="sample">${R.running ? `template changed on ${R.moved} so far${left ? ' · about ' + fmt(left) + ' left' : ''}` : esc(R.note)}</span></div><div class="bar"><i style="width:${R.total ? R.done / R.total * 100 : 100}%"></i></div></div>`;
  };
}

/* the middle (preview) panel of the workspace can be collapsed, so the list and the data panel get its room */
API.midOff = () => { try { return localStorage.getItem('xiq.midOff') === '1'; } catch (e) { return false; } };
API.toggleMid = btn => {
  const off = !API.midOff();
  try { localStorage.setItem('xiq.midOff', off ? '1' : '0'); } catch (e) { }
  const ws = $('#ws'); if (ws) ws.classList.toggle('nov', off);
  if (btn) { btn.textContent = off ? 'Show middle panel' : 'Hide middle panel'; }
  if (!off && typeof paintPreview === 'function') { try { paintPreview(); } catch (e) { } }
};
