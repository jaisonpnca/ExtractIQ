ExtractIQ: Project Plan

Version: 5.0 · 14 December 2026
Developer and owner: Jaison Pallivilayil Raju
Event: SOBHA AI Impact Awards 2026. Development 4–17 Dec 2026, evaluation from 18 Dec 2026.
Repository: https://github.com/jaisonpnca/ExtractIQ
Code state described here: branch JaisonWorkSpace/V1.1, commit 6058313 (12 Dec 2026). main is older (8 Dec).

This file merges the earlier planning documents with the code on that branch. Where they disagree, this file follows the latest decisions and the code. Section 14 lists what was replaced.

0. Instructions for Claude Code
Start from branch JaisonWorkSpace/V1.1, not main. Check for newer commits first.
Read sections 3 (decisions), 4 (architecture), 5 (current state) and 12 (remaining work) before changing anything.
Do not edit src/ExtractIQ.Web/wwwroot/index.html. It is generated. Edit build/ExtractIQ_v3.html or build/sync.js, then run:
node build/build.js build/ExtractIQ_v3.html

build.js (Node, no Python needed) works by exact text replacement and fails if the text it expects in v3 has changed. Update build.js together with v3.

Do not re-run db/ExtractIQ_Database.sql on a database with data. It drops and recreates the database. For schema changes, add db/patch_YYYY-MM-DD_name.sql and also update the main script.
Follow the conventions in section 6.
Never commit PDFs, databases, Storage/, secrets or real server names.
1. Purpose

Construction projects produce thousands of PDF drawings. Each sheet prints its own data in the title block, yet teams retype it into registers and Excel.

Skilled time is wasted: about 5 minutes per sheet by hand, about 500 hours for 6,000 drawings. With about 30 seconds of review per sheet this is about 50 hours (estimate).
Typed values drift from the drawing.
Notes, room names and schedules inside PDFs can't be searched.

ExtractIQ reads each PDF once, captures the title block and revision table, checks them, keeps a drawing register and stores the page text for search and AI. "Extract once. Use everywhere."

Judging weights: Impact 40% · Scalability 25% · Ease of setup 20% · Innovation and originality 15%. Only company-approved AI tools may be used.

Users
User	Need
Document controller	Register hundreds of incoming drawings quickly and correctly
Design / BIM team	Find any sheet, note or room
Project managers	See status, gaps and what changed
Admin (Design Technology)	Set up templates, fields and rules
2. What the hackathon proposal promised
Promise	State in the code
Teach once: draw and name boxes, save a template	Built
Automatic template choice by sheet size and keywords	Built (also uses label anchors)
Extract drawing number, title, revision, stage and more	Built
Store the whole PDF's text and metadata	Built
Ask AI in plain words, with summaries	Not built. Search is rule-based
Drag, drop, verify, publish	Built as verify and save to a local register. No Forma filing or transmittal
Floor QR codes	Dropped from scope
ACC / Forma / Sobha CDE connection	Later

The presentation also shows finance, HR, procurement and other document types. The build currently covers drawings only.

3. Current decisions
Topic	Decision
Product shape	Standalone concept web app now; merge into Sobha CDE later
Scope	Drawings only for now; general document types later
Generality	General app for any team: user-named fields, editable rules
Back end	ASP.NET Core, .NET 10 minimal API, built in Visual Studio
Database	Own local SQL Server database ExtractIQ, schema xiq (SSMS)
Data access	Dapper
Extraction	In the browser with pdf.js 3.11.174, served locally
Sign-in	None. One local user, JR, written to the audit log
Data location	Everything stays on the local server. No ACC connection and no superseding of drawings
Projects	Project number is kept as text on each page. Matching to a projects table comes later
AI	Phase 2
OCR, password-protected PDFs, QR codes	Out of scope
Register	No Clear button in the Register screen. The register is cleared from the back end if needed
Workspace	Has a Clear button so a new set can be uploaded
Re-upload	Uploading a file again replaces the sheets that were never accepted. Accepted sheets stay for good (15 Dec)
Accepted versions	Only accepted data is permanent. Every acceptance is a frozen version in xiq.DrawingVersions (Revision.Copy: 2.1, 2.2 …), also the same file accepted again; an unchanged copy is marked identical. Reopening marks the version withdrawn (kept); accepting again makes a new one. Nothing deletes or replaces a version. The newest accepted copy is current (15 Dec)
Compare	Register row popup > Versions & compare: revision vs revision, copies of one revision, or any two. Exact differences (values, revision rows, text added/removed with zone and position) worked out on the server; Download for AI gives the same as JSON. The AI summary comes later (15 Dec). Compare opens its own popup (16 Dec): what changed in plain sentences, changes grouped by kind (room names, areas, levels, dimensions, notes, tags; fixed list in VersionOverview.cs), each marked on the sheet; with both PDFs stored, a before/after slider
Duplicates	Same number with a different title, and another copy of an accepted revision, are Info notes: Auto allowed, nothing merged (15 Dec)
Register view	Saved register only. Each sheet of a multi-sheet PDF counts as its own drawing. # column, Template column (empty when no template), filter dropdowns on one line with the search box, column headings to sort, click a row for the sheet and everything read from it (no warnings) (14 Dec)
Markups	Comments put on a sheet after it was issued are read as markups (17 Dec): PDF annotations, and markups burned into the page (notes, clouds, boxes, arrows). Found by drawing order and how they are drawn, never by colour. Shown in review, the sheet popups, the register (Markups column) and the exports. A markup never blocks Auto. Section 8.5
Brand	ExtractIQ (not the PNCA team name), in the app and in exports

Rule of thumb: the browser reads and extracts; the server understands and remembers.

4. Architecture
Browser (wwwroot/index.html)                ASP.NET Core .NET 10            SQL Server
┌──────────────────────────────┐  JSON +    ┌──────────────────────┐       ┌──────────────┐
│ pdf.js: words, positions     │  files     │ Api/*.cs             │ Dapper│ ExtractIQ    │
│ ENG engine: match, extract,  │ ─────────► │ PageService          │ ────► │ schema xiq   │
│   checks, autodraft, search  │            │ IntelService         │       └──────────────┘
│ Views: Overview, Workspace,  │ ◄───────── │ RuleCache            │
│   Register, Search,          │            │ StorageService       │──► C:\ExtractIQ\Storage
│   Templates, Settings        │            └──────────────────────┘    (only if SavePdfs)
│ API layer (sync.js)          │
└──────────────────────────────┘
Repository layout
ExtractIQ/
├─ ExtractIQ.sln
├─ ExtractIQ_App_README.md
├─ build/
│  ├─ ExtractIQ_v3.html      UI and ENG engine (source)
│  ├─ sync.js                local-server layer (source)
│  └─ build.js               joins them (Node) into wwwroot/index.html
├─ db/
│  ├─ ExtractIQ_Database.sql
│  ├─ patch_2026-12-10_register_recent.sql
│  ├─ patch_2026-12-10b_register_all_data.sql
│  ├─ patch_2026-12-14_truth_synonyms_bench.sql
│  ├─ patch_2026-12-14b_read_committed_snapshot.sql
│  ├─ patch_2026-12-14c_register_replace_and_template.sql
│  ├─ patch_2026-12-14d_document_indexes.sql
│  ├─ patch_2026-12-15_accepted_versions.sql
│  ├─ patch_2026-12-15b_extraction_rules.sql
│  ├─ patch_2026-12-15c_pdf_test_rules.sql
│  └─ patch_2026-12-17_page_comments.sql
├─ docs/ExtractIQ_Concept_Workflow.md
└─ src/ExtractIQ.Web/
   ├─ Program.cs
   ├─ Api/             Config, Documents, Pages, Register, Rules, Workspace
   ├─ Services/        PageService, IntelService, RuleCache
   ├─ Infrastructure/  Db, J, StorageService
   ├─ appsettings.json
   └─ wwwroot/         index.html (generated), lib/pdfjs
Setup and run
SQL Server Express, Developer or LocalDB, plus SSMS.
New database: run db/ExtractIQ_Database.sql (F5). Check that SELECT * FROM xiq.FieldDefs; SELECT * FROM xiq.Templates; returns 11 fields and 1 template.
Existing database from before 10 Dec: run db/patch_2026-12-10b_register_all_data.sql (it includes the earlier patch). Then run the 14 Dec patches in order: patch_2026-12-14_truth_synonyms_bench.sql, patch_2026-12-14b_read_committed_snapshot.sql (stop the app first), patch_2026-12-14c_register_replace_and_template.sql, patch_2026-12-14d_document_indexes.sql. Then patch_2026-12-15_accepted_versions.sql (makes a version of every sheet already in the register), then patch_2026-12-15b_extraction_rules.sql (Scale "As indicated", drawing numbers ending in a letter), then patch_2026-12-15c_pdf_test_rules.sql (drawing numbers like 22017-EE-APT-03AB-118A-01 and -200, Stage DM, lift and slide door titles). Then patch_2026-12-17_page_comments.sql (table for markups; the app runs without it, but the register then has no Markups column).
Set appsettings.json:
json
"ConnectionStrings": { "ExtractIQ": "Server=(localdb)\\MSSQLLocalDB;Database=ExtractIQ;Trusted_Connection=True;TrustServerCertificate=True" },
"Storage": { "Root": "C:\\ExtractIQ\\Storage", "SavePdfs": false }

SavePdfs is false when the key is absent (the case in the committed file). With it off, a sheet can't be opened after the page is reloaded.

Run with F5 in Visual Studio, or cd src/ExtractIQ.Web && dotnet run. Open http://localhost:5080.

The status dot reads Saved on the local server when working. Otherwise check http://localhost:5080/api/health.

5. Current state
5.1 Built
Upload of files or folders (up to 500), SHA-256 fingerprint per file
Word positions, sheet size and PDF details read in the browser
Template matching by corner measurements and anchors; draft a template from an unmatched page
Field extraction with confidence; revision table rows (up to 15)
Drawing intelligence and register checks on the server
Review, edit (original value kept), accept; accepted pages go to the register
Register with revision history, sheet gaps, extra columns for all read fields, batch and upload time
Excel, CSV, PDF and all-data exports
Clear workspace (registered pages are hidden, not deleted); re-upload replaces the earlier copy (its register sheets stay until the new ones are accepted)
Search: term expansion and scan of all loaded pages, highlighted snippets
Overview dashboard; template editor and template export; Settings including Drawing rules with a number tester
Markups: PDF comments and markups burned into the sheet, listed per sheet with colour, position and the sheet text they surround
Browser opens automatically in Development
5.2 Gaps found in the code
Gap	Effect
Correct values (ground truth), search synonyms and benchmark figures are not saved to the server	Lost on reload
Benchmark figures on the Overview are placeholders	No measured comparison yet
SavePdfs off by default	Stored sheets can't be reopened after reload
Settings > AI is a "phase 2" note	No AI answer or summary
No automated tests in the repository	Changes are checked by hand
No import of the old tool's title_block_configurations.json / naming_formats.json	Old calibrations don't carry over
6. Conventions
Coordinates are fractions of the page (0–1), top-left origin, after rotation: x0, y0, x1, y1. Template positions are measured in mm from the title block corner (Corner = BR, BL, TR, TL).
A page (sheet) is the unit of work. A document is only the file that holds pages.
Field values are never truncated, in the UI, database or exports.
Fields are user-defined. The seeded list is a starter preset.
Rules live in database rows and are editable in Settings. Nothing is hard-coded for PNCA.
A corrected value keeps what was read in OriginalValue.
Every revision received is kept as its own issue. Nothing is superseded. Every acceptance is also kept for good as a version (xiq.DrawingVersions).
When AI is added: send short snippets only, never whole PDFs; company-approved AI only.
7. Workflow
#	Step	Where	What happens	Tables
1	Drop PDFs	Browser	Files or folders; SHA-256 per file. The same file twice in one drop is skipped; in a later batch it replaces the earlier copy; the earlier copy's register sheets stay (Documents.ReplacedUtc) until the new sheet is accepted	Batches, Documents
2	Read page	Browser	Words with positions, text items, fonts, annotations, PDF info, size, rotation, text quality	PageRaw, PageText
3	Match template	Browser	Corner-mm matching; anchors within 30 mm agreeing within 3 mm; keyword in cell; size only breaks ties	Templates, TemplateBoxes
3b	No template	Browser	Read cell lines, pair labels to values, draft a template; the user saves it and the batch re-matches	TemplateVersions
4	Extract	Browser	Title block fields (Box / Cell / Pairing / Rules) with confidence; revision table rows	PageFields, PageRevisions
5	Save page	API	Page, raw data, fields and revisions saved	Pages and child tables
6	Drawing intelligence	API	Section 8	PageDrawingInfo
7	Checks	Browser + API	Page takes the highest open AttentionRank and its note; Auto if every required field is at least 0.90 and there are no flags (Info-level server checks don't block), else NeedsReview	PageFlags, CheckCodes
8	Review	Browser	List sorted by attention; edit and accept	PageFields, AuditLog
9	Save to register	xiq.usp_SaveToRegister	Creates the drawing if new and adds the issue. Reopening a page takes it out	Drawings, DrawingIssues
10	Register and export	Browser + views	vRegister, vDrawingHistory, vSheetGaps; Excel / CSV / PDF / all data	views
8. Extraction and drawing intelligence
8.1 Engine (ENG in build/ExtractIQ_v3.html)
Text quality: Good / Poor / None. A page with no text is flagged NO_TEXT.
Line modes: Join (lines joined with spaces, hyphen breaks re-joined), Lines (keep breaks), List (one value per line), Table (revision history).
Box reading: words whose centre is inside the box, rotated by the text angle, grouped into lines, top to bottom and left to right.
Pairing: when no template fits, find a label or one of its synonyms and take the value below or right of it.
Autodraft: turns found values into boxes and printed labels into anchors.
8.2 Server intelligence
Feature	How it works	Rule table	Flag
Drawing number parts	First matching regex with groups project, discipline, zone, series, sheet, suffix	NumberFormats	NUM_FORMAT
Discipline	Code from the number, also guessed from title keywords	Disciplines	DISC_MISMATCH
Sheet type	Title keywords; highest priority wins	SheetTypes	–
Levels	From the title, not the number: LEVEL 37-44,46-48 → 37…44, 46, 47, 48; LEVEL 50&51; GROUND, BASEMENT B1–B4, ROOF, MEZZANINE	–	–
Towers	TOWER 01, T1, T01 → T01	–	–
Scale	1:100 → 100; NTS / AS SHOWN; checked against the standard list	Settings Scale.Standard	SCALE_CHECK
Revision rank	Stage rank × 1000 + number, so C01 is later than P09	RevisionPrefixes	–
Revision table	Latest row must equal the title block revision	–	REV_MATCH
Stage	Stage text → stage code, checked against the revision prefix	Stages	STAGE_REV
8.3 Register checks
Check	Rule	Flag
Duplicate	Same drawing number, different title in the same batch (Info, listed under Logic review)	DUPLICATE
Another copy	Number and revision already accepted (Info: kept as a new version)	SAME_REV_CHANGED
Older revision	Lower rank than one already in the register	REV_OLDER
Title changed	Differs from the previous issue	TITLE_CHANGED
Sheet gaps	Missing numbers in a project / discipline / zone / series run	SEQ_GAP

The drawing number pattern check and the file name check are switched off in Settings.

8.4 Check codes and attention ranks
Rank	Code	Severity	Note
100	NO_TEXT	Error	Sheet has no text
95	MISSING	Error	Required value missing
45	DUPLICATE	Info	Same drawing number with a different title (kept as it is)
35	SAME_REV_CHANGED	Info	Another copy of a revision already accepted
88	REV_MATCH	Error	Title block revision differs from the revision table
85	REV_OLDER	Warn	Older than a revision already in the register
80	TPL_NONE	Warn	Template not found
70	TPL_PARTIAL	Warn	Template partly matched
65	PATTERN	Warn	Value does not look right
60	NUM_FORMAT	Warn	Drawing number does not fit a known format
55	REV_ORDER	Warn	Revision table is out of order
55	REV_DATE	Warn	Revision dates go backwards
55	REV_EMPTY	Warn	Revision table not found
55	REV_LIMIT	Info	More revision rows than the limit
50	DISC_MISMATCH	Info	Discipline code and title disagree
50	STAGE_REV	Warn	Stage and revision code disagree
45	SCALE_CHECK	Info	Scale is not a standard value
45	TITLE_CHANGED	Info	Title changed since the previous revision
40	LOW_CONF	Info	Low confidence
30	SEQ_GAP	Info	Gap in the sheet numbers of this series
8.5 Markups (comments on a sheet)
Read in the browser (findMarkups, annotMarkups, setMarkups in build/ExtractIQ_v3.html), kept on the page as p.markups and saved to xiq.PageComments.
PDF annotations: every annotation except links, form fields and pop-ups, with type, text, author, date, colour and position.
Flattened markups (burned into the page by ACC and similar): the reader goes back from the end of the page's drawing commands and takes the whole top-level blocks that only draw (no clipping, no layers, no images) and loose text. A shape counts when its block sets transparency or its line is at least 0.5 mm; text counts when its font is used nowhere earlier on the page. More than 300 such blocks means the page is simply drawn that way, and nothing is reported.
Kinds: Note, Rectangle, Cloud, Ellipse, Polygon, Arrow, Line, Polyline, Freehand, Highlight (annotations keep their PDF type where there is no match). A rectangle drawn round a note belongs to the note.
Each shape records the sheet text inside it (about); a note records the nearest shape within 40 mm (near).
When: at upload for PDFs changed more than 2 minutes after they were made (ModDate against CreationDate), because the pass reads every drawing command of the page. Any other sheet: More > Read markups in the Workspace. p.mkRead = 1 once a page has been searched.
Tested on one ACC export (three markups found) and five sheets without markups (none reported). Other exporters, arrows and freehand are not tested yet. Handwritten or scanned comments need OCR (out of scope).
Not built yet: markups in the version comparison (note text already shows there as added text), and approval stamps (e.g. APPROVED BY) as their own kind.

9. Database (ExtractIQ, schema xiq)

The full definition is db/ExtractIQ_Database.sql.

Group	Objects
Settings and people	Users, Settings, Projects (provision only)
Fields and templates	FieldDefs, Templates, TemplateBoxes, TemplateVersions
Rules	NumberFormats, Disciplines, SheetTypes, RevisionPrefixes, Stages, CheckCodes
Uploads	Batches, Documents, Pages, PageText, PageRaw, PageFields, PageRevisions, PageDrawingInfo, PageFlags, PageComments (markups)
Register	Drawings, DrawingIssues, DrawingVersions (every acceptance, frozen), AuditLog
Views	vAttentionQueue, vRegister (R1–R15), vDrawingHistory, vSheetGaps
Procedures	usp_SaveToRegister, usp_AddVersion, usp_RemoveFromRegister, usp_RefreshDrawing

A full-text index on PageText is created only if Full-Text Search is installed.

9.1 Seeded fields
Field	Type	Line mode	Pattern	Required	Other labels
Drawing Number	Code	Join	–	Yes (project number source, system)	DWG NO, DRAWING NO, DRG NO, SHEET NO
Title	Text	Join, max 3 lines	–	Yes	DRAWING TITLE, SHEET TITLE
Revision	Code	Join	^[A-Z0-9]{1,3}$	Yes	Rev, REVISION, REV NO
Stage	Text	Join	–	No	STATUS, PURPOSE OF ISSUE
Scale	Text	Join	^(1:\d{1,4}|NTS|AS SHOWN)$	No	SCALE
Date	Date	Join	^\d{1,2}[/.-]\d{1,2}[/.-]\d{2,4}$	No	ISSUE DATE
Project	Text	Join	–	No	PROJECT NAME
Drawn By	Text	Join	–	No	DRAWN
Checked By	Text	Join	–	No	CHECKED
Approved By	Text	Join	–	No	APPROVED
Revision History	Table	Table	–	No	–
9.2 Seeded template: PNCA A0 vertical strip (v3, 1197 × 841 mm, landscape, corner BR)
Field	x0	y0	x1	y1
Project	.918	.911	.995	.922
Title	.918	.941	.995	.962
Stage	.918	.967	.934	.974
Drawn By	.934	.967	.946	.974
Checked By	.946	.967	.959	.974
Approved By	.959	.967	.970	.974
Scale	.970	.967	.984	.974
Drawing Number	.918	.978	.972	.988
Revision	.983	.978	.997	.988
Revision History	.915	.7935	.998	.8005

Anchors: Drawing Number, Title, Project, Consultant, STAGE, SCALE.

9.3 Seeded rules
Number formats: PNCA 6 parts (24026-AR-T01-02-120-00), PNCA 5 parts (22017-AR-APT-02-100), ISO 19650 style (PRJ-PNC-T1-L02-DR-A-0001)
Disciplines (17): AR, A, ID, ST, S, ME, M, EL, E, PL, FF, FA, LS, CV, FC, VT, GN
Sheet types (10): COVER, NOTES, SCHEDULE, RCP, DETAIL, SECTION, ELEVATION, 3D, SITE, PLAN
Revision prefixes (5): numbered (rank 1), P (1), T (2), C (3), A (4)
Stages (7): CONCEPT, SCHEMATIC, DD, AUTH, TENDER, IFC, ASBUILT
10. API
Method	Route	Purpose
GET	/api/health	Server and database check
GET	/api/config	Fields, templates, revision table settings, checks, batches
PUT	/api/fielddefs	Save fields
PUT	/api/templates/{key}	Save a template
GET	/api/templates/{key}/versions	Template versions
PUT	/api/settings	Save settings
PUT	/api/batches/{key}	Save a batch
POST	/api/documents	Upload a PDF
GET	/api/documents/{id}/pdf	Get a stored PDF
PUT	/api/pages	Save pages
GET	/api/pages	Load pages (?register=true every registered page; ?keys=1,2 those pages; &words=false without words, for the All data export which loads words 25 pages at a time)
GET	/api/pages/intel	Server checks and drawing info
GET	/api/pages/{key}/raw	Raw PDF items
GET	/api/register	Register
GET	/api/register/fields	All field values of the latest sheets
GET	/api/register/{drawingId}/history	Revision history
GET	/api/register/{drawingId}/versions	Accepted versions (also /api/versions?number=)
GET	/api/versions/compare?a=&b=	Differences between two versions (&download=1: small JSON file for AI, with every difference and the key facts of both sheets (file, sheet, extraction, drawing info, checks, fields, revision rows); about 70 KB, so it can be uploaded or pasted into an AI chat. Copy for AI puts the same text on the clipboard. &download=2: the All data file, several MB, which adds under sheets all data kept about both sheets: file and PDF details, sheet, extraction, drawing info, checks, fields, revision rows, full text, words with positions, PDF text items and fonts, drawn lines when read)
GET	/api/versions/{id}/pdf	Stored PDF of a version
GET	/api/register/gaps	Sheet number gaps
GET	/api/register/summary	Summary
POST	/api/workspace/clear	Clear the workspace (one batch or all)
GET	/api/rules	Drawing rules
PUT	/api/rules/{table} · /api/rules/scales	Edit rules
POST	/api/rules/rerun	Check every page again
GET	/api/controls	Save PDFs switch and register counts
PUT	/api/controls/savepdfs	Turn Save PDFs on or off (kept in xiq.Settings, read at start-up; overrides appsettings)
POST	/api/controls/clear-register	Clear the register database (body {confirm:"CLEAR"}): drawings, issues, versions; accepted sheets reopen
11. Screens and design
Screen	Purpose
Overview	Hours saved (4.5 min per sheet), accuracy, template match, pipeline, activity
Workspace	Upload, match and review in one place; Clear workspace; hide/show middle panel
Register	Saved register with history, gaps and exports
Search	Term chips, count of pages checked, grouped results with highlights
Templates	Template cards, designer, export
Settings	Fields, Drawing rules, Revision table, Search synonyms, Projects, AI, Correct values, Benchmark, Controls (Save PDFs, Clear register database)

Design: glass style; warm grey background; ink #151515; accent Sobha gold #b48a3c; ok #2f7d4f, warn #a2600d, error #b42318; headings Red Hat Display, text Inter, drawing numbers JetBrains Mono; active item is a black pill; every value shown in full; collapsible sidebar.

12. Remaining work

The priority order below is a proposal, to be confirmed by the owner.

12.1 Before submission (by 17 Dec)
P	Task	Done when
1	Keep SavePdfs off: PDFs are not stored (decided 16 Dec)	Done
2	Save correct values, synonyms and benchmark runs to the database (new tables, API, patch script)	They survive a reload
3	Measure: 100 PDFs, manual vs ACC vs ExtractIQ; replace placeholder figures	Overview shows measured numbers
4	AI search, if an approved AI and API key are available (section 12.2)	Cited answer; works with AI off
5	Test on other layouts, disciplines, multi-page and scanned sheets; fix bugs	No blocking errors in the demo set
6	Freeze, tag, rehearse three times, record a backup video	Submitted

If time is short, drop task 4 and show AI as the next phase. Keep tasks 3 and 6.

12.2 AI design (phase 2)
Interface IAiService with ExpandAsync(question) and SummariseAsync(question, snippets).
OpenAiService (OpenAI API; key in user secrets or an environment variable, never in Git) and NullAiService (rule expansion, no summary).
The database scan decides the matches, not the AI. AI only expands terms and summarises.
Send snippets of ±120 characters around hits plus key fields, at most 40 pages.
The answer uses only the snippets and cites [drawing number · page].
Log each question.
12.3 Backlog
Full-text search in SQL, with filters for project, level, discipline and stage
OCR for scanned or SHX sheets
Import of the old tool's template and naming configurations
Automated tests for the ENG engine using word data from real sheets
Split the single HTML source into modules
Projects table and project matching (one job number can map to several ACC projects)
Sign-in and roles
Other document types (datasheets, submittals, certificates, O&M manuals)
12.4 Merge into Sobha CDE (later)
Move the xiq schema into the CDE database; read dbo.HubProjects for projects. Keep CDE tables read-only until publishing is designed.
Entra sign-in and ACC permissions.
Push verified rows to reg.Drawings / reg.Revisions and into the upload and approval flow.
ACC / Forma: extract on new version, file to folders, prepare transmittals, write attributes back.
Server-side extraction queue for very large batches.
Floor QR access, revision visual diff, cross-reference graph, schedule and room index.
13. Proof, demo and risks
13.1 Measures
Measure	How
Field accuracy without edits	Extracted vs correct values: Drawing Number, Title, Revision, Stage, Scale, Date, Project, Discipline
Auto-accept rate and precision	Share of Auto pages; share of those fully correct
Template coverage	Pages matched automatically / total
Time for 100 PDFs	Upload to last accept
Edits per page	Fields changed / pages
New layout setup time	Draft template to saved
Search recall	Expected vs found for 5 questions
Text quality mix	Good / Poor / None

Early engine check on three Sobha Central A0 sheets (4 Dec, prototype engine): template score 1.00 and 10/10 fields correct on each. Repeat this on the current build.

Slide line: "100 PDFs · __ pages · __% fields correct with no edit · __ min vs __ h by hand · new layout in __ s · every page searchable."

13.2 Demo script (about 6 minutes)
Overview: measured numbers (30 s).
Drop a mixed batch: live reading (45 s).
Unknown layout: draft a template, adjust a box, save, batch re-matches (75 s).
Review flagged pages, correct, accept (60 s).
Register: history, gaps, Excel export (40 s).
Search "fire pump rooms in Tower 1" (60 s).
Manual vs ACC vs ExtractIQ, then roadmap (50 s).
13.3 Risks
Risk	Mitigation
Scanned or SHX sheets have no text	Flag NO_TEXT; say OCR is on the roadmap
Large A0 batches use much browser memory	Test with the full demo set beforehand
Judges say ACC already does this	Show automatic template choice on mixed batches, exact native text, own searchable store, measured comparison
Confidential drawings	Never commit PDFs or data; review what the public repository contains
Late changes break the build	Freeze before rehearsal
14. Replaced decisions from earlier documents
Earlier plan (4 Dec)	Now
Use the restored Sobha CDE database	Own local ExtractIQ database
Import projects from CDE	Project number kept as text
EF Core 10 and migrations	Dapper and SQL scripts
engine.js as a separate file, reused unchanged	Engine is ENG inside ExtractIQ_v3.html
Separate Match and Review screens	One Workspace screen
OpenAI search in the hackathon build	Phase 2
QR codes and floor access	Dropped (roadmap)
Workspaces per team	Not built
Brand "PNCA Design Technology"	ExtractIQ
