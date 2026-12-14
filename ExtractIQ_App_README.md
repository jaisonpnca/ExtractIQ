# ExtractIQ: concept app

ExtractIQ reads drawing title blocks and revision tables from PDFs, checks them, and keeps a drawing register. Everything stays on your local server: the PDFs are kept in a local folder and all data is stored in a local SQL Server database. There is no connection to ACC or any other outside system. AI comes in phase 2.

| Part | What it is |
|---|---|
| `db/ExtractIQ_Database.sql` | Creates the `ExtractIQ` database (schema `xiq`) with seed data |
| `src/ExtractIQ.Web` | ASP.NET Core .NET 10 app: the API plus the web page (`wwwroot/index.html`) |
| `build/` | Source of the web page: the v3 app, the local-server layer (`sync.js`) and `build.js` (Node), which joins them |
| `docs/` | Workflow and drawing intelligence |

## 1. Set up the database (SSMS)

1. You need SQL Server Express, Developer edition or LocalDB on your machine, and SSMS.
2. In SSMS, open `db/ExtractIQ_Database.sql` and run it (F5). It creates the `ExtractIQ` database.
   **Running it again deletes that database and creates it again.**
3. Check the database: `SELECT * FROM xiq.FieldDefs; SELECT * FROM xiq.Templates;` should return 11 fields and 1 template.

## 2. Configure

Edit `src/ExtractIQ.Web/appsettings.json`:

```json
"ConnectionStrings": { "ExtractIQ": "Server=localhost\\SQLEXPRESS;Database=ExtractIQ;Trusted_Connection=True;TrustServerCertificate=True" },
"Storage": { "Root": "C:\\ExtractIQ\\Storage" }
```

- **Server:**
  - `localhost\\SQLEXPRESS` for SQL Express
  - `localhost` for Developer edition
  - `(localdb)\\MSSQLLocalDB` for LocalDB
- **Storage.Root:** the folder where the PDFs are kept. Each one is saved as `{batch}\{SHA-256}.pdf`. The folder is created if it does not exist.
- **Storage.SavePdfs:** `false` by default. The PDFs are not kept; the register keeps the file name and the path of each PDF (the folder path inside a dropped folder). Set `"SavePdfs": true` to keep a copy of every PDF again (needed to open a sheet after the page is reloaded).
- **Clear workspace** removes the pages shown in the Workspace. Pages already saved to the register stay in the database with all their data and in the register; they are only hidden from the Workspace. Uploading the same PDF again in a later batch replaces the earlier copy and its register entries.

## 3. Run

- **Visual Studio:** open `ExtractIQ.sln` (needs a Visual Studio version with .NET 10) and press F5.
- **Command line:**
  ```
  cd src/ExtractIQ.Web
  dotnet run
  ```

Then open **http://localhost:5080**.

The dot at the bottom of the menu shows the state:

| Message | Meaning |
|---|---|
| *Saved on the local server* | Everything is working. |
| *Not connected: nothing is saved* | The database could not be reached. Check the connection string. `http://localhost:5080/api/health` shows the error. |

## How it works

| # | Step | Where |
|---|---|---|
| 1 | Upload PDFs (files or folders, up to 500). Each file is fingerprinted, and files already stored are skipped. | Browser → server |
| 2 | Read every word with its position, the sheet size and the PDF details. | Browser (pdf.js) |
| 3 | Find the title block template: positions are measured from the title block corner, and labels are checked in their cells. If no template fits, values are found from their labels and a template can be drafted from the page's cell lines. | Browser |
| 4 | Extract title block fields and the revision table, with a confidence score for each value. | Browser |
| 5 | Save the page and work out what kind of drawing it is (drawing intelligence). | Server + SQL |
| 6 | Run the checks and sort the pages so the ones needing attention come first. | Server + browser |
| 7 | Review: edit values (the value that was read is kept as well) and accept. | Browser |
| 8 | An accepted page is saved to the register. Every revision received is kept, and nothing is superseded. | SQL |
| 9 | Register, revision history, sheet number gaps and exports. | Browser |

**Drawing intelligence** (step 5) uses rules that you can edit in *Settings > Drawing rules*. It works out:

- the drawing number parts (project, discipline, zone, series, sheet)
- the discipline, checked against the title
- the sheet type and the stage
- the levels, read from the title (`LEVEL 37-44,46-48` gives 37…44, 46, 47, 48)
- the towers
- whether the scale is a standard one
- the revision order (C01 comes after P09)

**Register checks** compare each page with the register:

- the same revision already received from a different file
- an older revision than one already in the register
- a title that changed since the last revision

## Changing the web page

`wwwroot/index.html` is generated, so don't edit it directly. Change `build/ExtractIQ_v3.html` or `build/sync.js`, then run:

```
node build/build.js build/ExtractIQ_v3.html
```

## API (all local)

| Route | Purpose |
|---|---|
| `GET /api/health` | Server and database check |
| `GET /api/config` | Fields, templates, revision table settings, checks, batches |
| `PUT /api/fielddefs` · `PUT /api/templates/{id}` · `PUT /api/settings` · `PUT /api/batches/{id}` | Save configuration |
| `POST /api/documents` · `GET /api/documents/{id}/pdf` | Upload a PDF (duplicates are skipped by SHA-256) · get a stored PDF |
| `PUT /api/pages` · `GET /api/pages` · `GET /api/pages/intel` · `GET /api/pages/{id}/raw` | Save pages · load everything back · server checks and drawing info · raw PDF items |
| `GET /api/register` · `/{drawingId}/history` · `/gaps` · `/summary` | Register views |
| `GET /api/rules` · `PUT /api/rules/{table}` · `PUT /api/rules/scales` · `POST /api/rules/rerun` | Drawing rules: view, edit, check every page again |

## Not in this build

- Sign-in: one local user (JR) is recorded in the audit log.
- Project matching: the project number is kept on each page and will be linked to the projects table later.
- Password-protected PDFs.
- AI (phase 2).
- OCR for scanned sheets: these are flagged "Sheet has no text".
