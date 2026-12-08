# ExtractIQ concept app: workflow and drawing intelligence

**Version:** 1.0 · 8 December 2026
**Scope:** drawings only. Concept build: no sign-in (one local user, JR), local SQL Server database `ExtractIQ` (script: `claude/ExtractIQ_Database.sql`). Project matching is provisioned only (`ProjectNumber` kept as text). Password-protected PDFs are out of scope.

**Everything stays on the local server:** PDFs in a local folder, all data in the local `ExtractIQ` database. No connection to ACC or any other outside system, and nothing is pushed or superseded anywhere.

---

## 1. Stack

| Part | Choice |
|---|---|
| Front end | v3 UI (`ExtractIQ_v3.html`) split into static files under `wwwroot`; pdf.js 3.11.174; engine (ENG) unchanged |
| API | ASP.NET Core .NET 10 minimal API, no auth; user `JR` written to the audit log |
| Database | SQL Server Express / Developer / LocalDB in SSMS: database `ExtractIQ`, schema `xiq` |
| Data access | Dapper (simple, matches the CDE); EF Core can come later |
| Files | Local folder `C:\ExtractIQ\Storage\{BatchId}\{Sha256}.pdf` |
| Exports | Browser exports stay as they are (no libraries); server ClosedXML later |

Rule of thumb: **the browser reads and extracts; the server understands and remembers.**

---

## 2. Workflow

| # | Step | Where | What happens | Tables |
|---|---|---|---|---|
| 1 | Drop PDFs | Browser | Files or folders, up to 500. SHA-256 per file; `POST /api/documents/check` skips files already stored | Batches, Documents |
| 2 | Read page | Browser | Words with positions, text items, fonts, annotations, vector lines (on demand), PDF info, size, rotation, text quality | PageRaw, PageText |
| 3 | Match template | Browser | Corner-mm matching, anchors within 30 mm agreeing within 3 mm, keyword in cell; size only breaks ties | Templates, TemplateBoxes |
| 3b | No template | Browser | Read cell lines, pair labels to values, draft a template for this layout; user saves it, batch re-matches | TemplateVersions |
| 4 | Extract fields | Browser | Title block fields (Box / Cell / Pairing / Rules) with confidence; revision table rows (up to 15) | PageFields, PageRevisions |
| 5 | Save page | API | File to disk, page + raw data + fields + revisions to SQL in one transaction | Pages and children |
| 6 | Drawing intelligence | API | See section 3 | PageDrawingInfo |
| 7 | Checks and attention | API | Extraction flags from the browser + intelligence and register checks; page gets the highest open `AttentionRank` and its short note; status Auto (≥ 0.90, no flags) or NeedsReview | PageFlags, CheckCodes |
| 8 | Review and verify | Browser | List sorted by attention; edit (keeps `OriginalValue`), accept | PageFields, AuditLog |
| 9 | Save to register | API → `xiq.usp_SaveToRegister` | Accepting a page saves it to the local register (reopening takes it out): creates the drawing if new, adds the issue; every revision kept, nothing superseded | Drawings, DrawingIssues |
| 10 | Register and exports | Browser + views | `xiq.vRegister` (latest saved revision + R1–R15), `xiq.vDrawingHistory`, `xiq.vSheetGaps`; Excel / CSV / PDF / all data | views |

---

## 3. Drawing intelligence (step 6)

All rules are rows in the database, editable in Settings. Nothing is hard-coded for PNCA.

| Feature | How it works | Rule table | Flag |
|---|---|---|---|
| **Drawing number parts** | First matching `NumberFormats` regex (named groups `project`, `discipline`, `zone`, `series`, `sheet`, `suffix`) splits the number. `22017-AR-APT-02-100` → project 22017, discipline AR, zone APT, series 02, sheet 100 | NumberFormats | NUM_FORMAT |
| **Discipline** | Code from the number → `Disciplines`; also guessed from title keywords; disagreement is flagged | Disciplines | DISC_MISMATCH |
| **Sheet type** | Title keywords → PLAN, RCP, SECTION, ELEVATION, DETAIL, SCHEDULE, NOTES, COVER, SITE, 3D (highest priority wins) | SheetTypes | – |
| **Levels** | From the title, not the number (finding from real sheets): `LEVEL 37-44,46-48` → 37…44, 46, 47, 48; `LEVEL 50&51`; GROUND, BASEMENT B1–B4, ROOF, MEZZANINE | – | – |
| **Towers / zones** | `TOWER 01`, `T1`, `T01` normalised to `T01`, from title and zone segment | – | – |
| **Scale** | `1:100` → 100; NTS / AS SHOWN recognised; value checked against the standard list | Settings `Scale.Standard` | SCALE_CHECK |
| **Revision rank** | `P03` → prefix P (rank 1) + 3; `C01` → prefix C (rank 3) + 1; `00`, `01` → numbered; `A`…`Z` → letter order. Rank = stage × 1000 + number, so C01 is later than P09 | RevisionPrefixes | – |
| **Revision table vs title block** | Latest row of the revision table must equal the title block revision | – | REV_MATCH |
| **Stage** | Stage text → `Stages` (CONCEPT … IFC, AS BUILT); checked against the revision prefix (e.g. IFC with a P revision) | Stages | STAGE_REV |

### Register checks (need history, so server-side)

| Check | Rule | Flag |
|---|---|---|
| Duplicate | Same drawing number, different title in the same batch | DUPLICATE |
| Same revision, different file | Number + revision already saved from a file with another SHA-256 | SAME_REV_CHANGED |
| Older revision | Revision rank lower than one already in the register | REV_OLDER |
| Title changed | Title differs from the previous issue | TITLE_CHANGED |
| Sheet gaps | Missing sheet numbers in a project / discipline / zone / series run (`vSheetGaps`) | SEQ_GAP |

### Attention ranks (`xiq.CheckCodes`)
NO_TEXT 100 · MISSING 95 · DUPLICATE 90 · SAME_REV_CHANGED 89 · REV_MATCH 88 · REV_OLDER 85 · TPL_NONE 80 · TPL_PARTIAL 70 · PATTERN 65 · NUM_FORMAT 60 · REV_ORDER / REV_DATE / REV_EMPTY / REV_LIMIT 55 · DISC_MISMATCH / STAGE_REV 50 · SCALE_CHECK / TITLE_CHANGED 45 · LOW_CONF 40 · SEQ_GAP 30. Auto 10, Verified 0.

Switched off for now: drawing number pattern check, file name check (`Settings`).

---

## 4. API

See the API table in `README.md`. Pages are saved in batches from the browser (`PUT /api/pages`); each answer returns the server checks, drawing info and whether the page is in the register.

## 5. Database objects (script `ExtractIQ_Database.sql`)

- **Settings and people:** Users, Settings, Projects (provision only)
- **Fields and templates:** FieldDefs, Templates (with `Corner`), TemplateBoxes (fields and anchors, with anchor cell), TemplateVersions
- **Intelligence rules:** NumberFormats, Disciplines, SheetTypes, RevisionPrefixes, Stages, CheckCodes
- **Uploads:** Batches, Documents (unique SHA-256), Pages, PageText, PageRaw (compressed JSON), PageFields, PageRevisions, PageDrawingInfo, PageFlags
- **Register:** Drawings, DrawingIssues, AuditLog
- **Views:** vAttentionQueue, vRegister (R1–R15), vDrawingHistory, vSheetGaps
- **Procedures:** usp_SaveToRegister, usp_RemoveFromRegister, usp_RefreshDrawing
- **Seeds:** user JR, settings, the 11 v3 fields, the PNCA A0 vertical strip template (v3), 3 number formats, 17 disciplines, 10 sheet types, 5 revision prefixes, 7 stages, 20 check codes
- Full-text index on PageText is created only if Full-Text Search is installed

---

## 6. Status

Built: database script, .NET 10 API, v3 web page connected to the local server (load on start, autosave every change, duplicate skip, saved register with revision history and sheet gaps, drawing info panel, Settings > Drawing rules with a number tester). Next: AI (phase 2), projects table, OCR.
