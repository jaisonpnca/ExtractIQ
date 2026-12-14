/* Builds wwwroot/index.html from the ExtractIQ v3 single-file app plus the local-server layer (sync.js).

    node build/build.js [path to ExtractIQ_v3.html]

Every change to the v3 file is an exact text replacement, so the build fails loudly if v3 changes underneath it.
*/
'use strict';
const fs = require('fs');
const path = require('path');

const ROOT = path.resolve(__dirname, '..');
const SRC = process.argv[2] ? path.resolve(process.argv[2]) : path.join(ROOT, 'build', 'ExtractIQ_v3.html');
const OUT = path.join(ROOT, 'src', 'ExtractIQ.Web', 'wwwroot', 'index.html');

let s = fs.readFileSync(SRC, 'utf8');
const sync = fs.readFileSync(path.join(ROOT, 'build', 'sync.js'), 'utf8');

/* plain text replacement (split/join: no $ patterns), with the number of matches checked */
function rep(old, neu, count = 1) {
  const n = s.split(old).length - 1;
  if (n !== count) { console.error(`Expected ${count} match(es), found ${n}: ${JSON.stringify(old.slice(0, 90))}`); process.exit(1); }
  s = s.split(old).join(neu);
}

// pdf.js is served from this server, so the app works without internet
rep('<link rel="preconnect" href="https://cdnjs.cloudflare.com" crossorigin>', '');
rep('<script src="https://cdnjs.cloudflare.com/ajax/libs/pdf.js/3.11.174/pdf.min.js"></script>', '<script src="lib/pdfjs/pdf.min.js"></script>');
rep("PDF.GlobalWorkerOptions.workerSrc = 'https://cdnjs.cloudflare.com/ajax/libs/pdf.js/3.11.174/pdf.worker.min.js';",
  "PDF.GlobalWorkerOptions.workerSrc = 'lib/pdfjs/pdf.worker.min.js';");

// name and server status in the menu
rep('<title>', '<title>', 1);
rep('<span class="lbl">ExtractIQ<small>SOBHA CDE · V3</small></span>', '<span class="lbl">ExtractIQ<small>Concept · local server</small></span>');
rep('<div class="me" title="Jaison Pallivilayil Raju">', '<div class="srv off" id="srv"><i></i><span class="lbl">Connecting…</span></div><div class="me" title="Jaison Pallivilayil Raju">');

// styles for the new parts
rep('</style>', [
  '.srv{display:flex;align-items:center;gap:8px;padding:6px 12px;margin:0 0 6px;border-radius:12px;font-size:12px;color:var(--mute);line-height:1.3}',
  '.srv i{width:8px;height:8px;border-radius:50%;background:#a9a9a9;flex:none}',
  '.srv.ok i{background:var(--ok)}.srv.saving i,.srv.load i{background:var(--gold);animation:srvp 1s ease-in-out infinite}.srv.err i{background:var(--red)}',
  '@keyframes srvp{50%{opacity:.3}}',
  '@media (prefers-reduced-motion:reduce){.srv i{animation:none!important}}',
  '.ibox{border:1px solid var(--line);border-radius:14px;padding:10px 12px;margin:10px 0;background:rgba(255,255,255,.55)}',
  '.ibox .ih{display:flex;justify-content:space-between;align-items:center;gap:8px;margin-bottom:6px}',
  '.igrid{display:grid;grid-template-columns:1fr 1fr;gap:6px 12px;font-size:12.5px}',
  '.igrid div{display:flex;flex-direction:column;min-width:0}.igrid span{color:var(--mute);font-size:11.5px}.igrid b{font-weight:500;overflow-wrap:anywhere}',
  '.gap{display:flex;gap:14px;padding:5px 0;border-top:1px solid var(--line);font-size:13px}',
  '</style>'].join('\n'), 1);

// server checks count in the status: Info checks never stop a page being auto-accepted
rep("(page.minConf >= 0.9 && !flags.some(x => !isLogic(x))) ? 'Auto' : 'NeedsReview'",
  "(page.minConf >= 0.9 && !flags.some(x => !isLogic(x)) && !(page.sflags || []).some(x => x.sev !== 'Info' && !isLogic(x))) ? 'Auto' : 'NeedsReview'");

// server checks in "What to check"
rep("    const low = Object.entries(p.fields || {}).filter(([, f]) => f.req && f.conf < 0.9",
  "    (p.sflags || []).forEach(f => add(f.rank || 50, f.sev === 'Error' ? 'err' : 'warn', f.note || f.code.toLowerCase().replace(/_/g, ' '), f.msg));\n" +
  "    const low = Object.entries(p.fields || {}).filter(([, f]) => f.req && f.conf < 0.9");

// keep the value that was read before a person changed it
rep("const def = fd(k) || {}, tf = ((S.templates.find(t => t.id === p.tplId) || {}).fields || []).find(x => x.name === k) || {}, pat = tf.pattern || def.pattern; f.v = nv; f.src = 'Manual'; f.conf = 1;",
  "const def = fd(k) || {}, tf = ((S.templates.find(t => t.id === p.tplId) || {}).fields || []).find(x => x.name === k) || {}, pat = tf.pattern || def.pattern; if (f.orig === undefined && f.src !== 'Manual') f.orig = ov; f.v = nv; f.src = 'Manual'; f.conf = 1;");

// drawing info in the data panel
rep('<div id="wflags">${flagsHTML(p)}</div>', '<div id="wflags">${flagsHTML(p)}</div>${API.intelHTML(p)}');

// settings: drawing rules tab; AI comes in phase 2; projects are provisioned only
rep("[['fields', 'Fields'], ['projects', 'Projects'], ['synonyms', 'Search synonyms'], ['revs', 'Revision table'], ['ai', 'AI'], ['truth', 'Correct values']]",
  "[['fields', 'Fields'], ['rules', 'Drawing rules'], ['revs', 'Revision table'], ['synonyms', 'Search synonyms'], ['projects', 'Projects'], ['ai', 'AI'], ['truth', 'Correct values'], ['bench', 'Benchmark']]");
rep("  : ST === 'ai' ? `", "  : ST === 'rules' ? API.rulesHTML()\n  : ST === 'ai' ? `");
rep('<div class="row" style="margin-bottom:12px"><button class="btn pri" id="impCde">Import projects from CDE</button><span class="sample">Reads dbo.HubProjects (number and name) from the shared database</span></div>',
  '<p class="sub">Provisioned only: each page keeps the project number read from its drawing number. Matching to the projects table comes later.</p>');
{
  const a = "  : ST === 'ai' ? `", ai_start = s.indexOf(a) + a.length;
  const ai_end = s.indexOf('`\n  : `<p class="sub">Upload a CSV of correct values', ai_start);
  if (ai_start < a.length || ai_end < 0) { console.error('AI tab body not found'); process.exit(1); }
  s = s.slice(0, ai_start) + '<div class="panel" style="max-width:620px"><h3 style="margin:0 0 6px">AI comes in phase 2</h3>' +
    '<p class="sample" style="margin:0">The connection to an AI model (local or company-approved) will be added next. ' +
    'Until then everything runs on rules, and nothing leaves this server.</p></div>' + s.slice(ai_end);
}
// correct values, search synonyms and benchmark runs are saved on the server (patch_2026-12-14); the tab bodies come from sync.js
rep('`<p class="sub">Upload a CSV of correct values (File, Page, Field, Value) to measure accuracy. ${Object.keys(S.truth).length} sample pages have correct values loaded.</p><label class="btn">Upload CSV<input type="file" id="gt" accept=".csv" hidden></label>`',
  "(ST === 'bench' ? API.benchHTML() : API.truthHTML())");
rep("  : ST === 'synonyms' ? `", "  : ST === 'synonyms' && API.measureOn ? API.synHTML()\n  : ST === 'synonyms' ? `");
// overview accuracy: a table by template under the bars by field
rep('<div class="n">${pct(v)}</div></div>`).join(\'\')}</div>', '<div class="n">${pct(v)}</div></div>`).join(\'\')}${API.accTplHTML()}</div>');
// overview benchmark: the saved runs, and the placeholder note only while a figure is not measured
rep('<p class="sub">Fill in with the measured runs on Day 6</p>', '<p class="sub">${API.benchSub()}</p>');
rep('<thead><tr><th>Method</th><th class="n">Minutes</th><th class="n">Fields correct</th></tr></thead><tbody>${S.bench.map(b => `<tr><td>${esc(b.m)}</td><td class="n">${b.min}</td><td class="n">${b.m === \'ExtractIQ\' ? pct(acc.all) : b.acc}</td></tr>`).join(\'\')}</tbody>',
  '${API.benchTable(acc)}');
rep('Benchmark minutes are placeholders until the measured runs." :',
  "\" + (API.benchPlaceholder() ? 'Benchmark minutes are placeholders until the measured runs.' : '') :");
rep('standalone · files stored in a local folder', 'local server · files and data stay on this server · developed and owned by Jaison Pallivilayil Raju');

// workspace: Rescan and Clear buttons at the top, next to Choose files / Choose folder (the register itself has no clear button)
rep('<span class="btn sm" id="pickD">Choose folder</span></div></div>',
  '<span class="btn sm" id="pickD">Choose folder</span>' +
  '<button class="btn sm" id="wMid" title="Hide the middle (preview) panel to give the list and the data panel more room">Hide middle panel</button>' +
  '<button class="btn sm" id="wRsc" title="Read the pages again with the current templates, fields and rules (all except accepted, or a complete rescan)">Rescan</button>' +
  '<button class="btn sm" id="wClr" title="Remove everything loaded in the workspace (the batch shown, or all batches) so a new set can be uploaded" style="color:var(--red);border-color:var(--red)">Clear workspace</button></div></div>');
// register export: the all-data workbook can take the pages and extra sheets from the Saved register, and reports progress
rep('function exportDB() {\n  const R = regRows();', 'function exportDB(RR, extra) {\n  const R = RR || regRows();');
rep("const sheets = [{ name: 'schema',", "const sheets = [...(extra || []), { name: 'schema',");
rep('    if (n % 20 === 19) await new Promise(r => setTimeout(r));\n  }\n  for (const t of S.templates) {', "    if (n % 20 === 19) { if (typeof XPROG === 'function') XPROG(n + 1, R.length); await new Promise(r => setTimeout(r)); }\n  }\n  for (const t of S.templates) {");

rep("  if (id === 'wDlB') {", "  if (id === 'wClr') API.clearWorkspace();\n  if (id === 'wRsc') API.rescan();\n  if (id === 'wDlB') {");

// collapsible middle panel: the list (left) and the data (right) get the room
rep('.ws.big{grid-template-columns:440px minmax(0,1fr) 410px}',
  '.ws.big{grid-template-columns:440px minmax(0,1fr) 410px}\n.ws.nov{grid-template-columns:minmax(320px,.8fr) minmax(460px,1.2fr)}.ws.nov .wv{display:none}.ws.nov .wd{grid-column:auto!important}.ws.nov .wl{height:auto!important}');
rep('<div class="ws" id="ws">', '<div class="ws${API.midOff() ? \' nov\' : \'\'}" id="ws">');
rep("  if (id === 'wClr') API.clearWorkspace();", "  if (id === 'wClr') API.clearWorkspace();\n  if (id === 'wMid') API.toggleMid(t);");
rep('id="wMid" title="Hide the middle (preview) panel to give the list and the data panel more room">Hide middle panel</button>', 'id="wMid" title="Hide the middle (preview) panel to give the list and the data panel more room">${API.midOff() ? \'Show middle panel\' : \'Hide middle panel\'}</button>');

// brand: ExtractIQ everywhere (not the PNCA team name); the developer and owner is credited in the app
rep("  ws: 'PNCA Design Technology',", "  ws: 'ExtractIQ',");
rep('<small>Design Technology</small>', '<small>Developer · Owner</small>');
rep('(PW - M - 60).toFixed(2)} ${(M - 8).toFixed(2)} Td (${pe(`Page ${i + 1} of ${pages.length}`)})', '(PW - M - 150).toFixed(2)} ${(M - 8).toFixed(2)} Td (${pe(`ExtractIQ · Page ${i + 1} of ${pages.length}`)})');

rep('<h1>Workspace</h1><p>Upload, match and review in one place</p>', '<h1>ExtractIQ</h1><p>Workspace · upload, match and review in one place</p>');

// batch ids must stay unique after a batch is cleared (they used to be counted from the number of batches)
rep("'B-0' + (194 + S.batches.length)",
  "'B-0' + Math.max(194 + S.batches.length, 1 + Math.max((typeof API !== 'undefined' && API.batchFloor) || 0, ...S.batches.map(b => parseInt(String(b.id).slice(3)) || 0)))", 2);

// start: load from the local server first, then draw the app
rep('window.XIQ = { S, UP, WS, val, pageRecord, cells: id => cellsFor(pageById(id)) }; /* handle for the browser console */\nrender();',
  sync + '\nwindow.XIQ = { S, UP, WS, API, val, pageRecord, cells: id => cellsFor(pageById(id)) }; /* handle for the browser console */\n' +
  'API.boot().finally(() => { render(); });');

fs.writeFileSync(OUT, s, 'utf8');
console.log(`wrote ${OUT} (${s.length.toLocaleString('en')} characters)`);
