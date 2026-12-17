/* =====================================================================
   ExtractIQ concept app - local database
   Run in SSMS against your local SQL Server (Express / Developer / LocalDB).
   Creates database ExtractIQ, schema xiq, tables, seed data, views and
   the publish procedure. Safe to re-run: drops and recreates the database.

   Concept build: no sign-in. One local user (JR) is used for audit.
   Projects: provisioned only (ProjectNumber kept as text, no matching yet).
   Everything stays on the local server: PDFs in a local folder, data in this
   database. No connection to ACC or any other outside system.
   Password-protected PDFs: out of scope.
   ===================================================================== */

USE master;
GO
IF DB_ID(N'ExtractIQ') IS NOT NULL
BEGIN
    ALTER DATABASE ExtractIQ SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE ExtractIQ;
END
GO
CREATE DATABASE ExtractIQ;
GO
-- readers see the last committed rows instead of waiting for writers: loading the app while uploads are saved never blocks or deadlocks
ALTER DATABASE ExtractIQ SET READ_COMMITTED_SNAPSHOT ON;
GO
USE ExtractIQ;
GO
-- needed for the filtered unique index on Documents, and saved with every procedure that writes to that table
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
CREATE SCHEMA xiq;
GO

/* ---------------------------------------------------------------------
   1. Settings and people
   --------------------------------------------------------------------- */
CREATE TABLE xiq.Users (
    UserId        int IDENTITY PRIMARY KEY,
    Initials      nvarchar(10)  NOT NULL,
    FullName      nvarchar(200) NOT NULL,
    IsDefault     bit NOT NULL DEFAULT 0
);

CREATE TABLE xiq.Settings (
    [Key]         nvarchar(100) NOT NULL PRIMARY KEY,
    Value         nvarchar(max) NULL,
    Note          nvarchar(400) NULL
);

/* Provision only: will be linked to the CDE projects table later */
CREATE TABLE xiq.Projects (
    ProjectId     int IDENTITY PRIMARY KEY,
    ProjectNumber nvarchar(20)  NOT NULL,
    Name          nvarchar(255) NULL,
    ExternalId    nvarchar(100) NULL,           -- e.g. dbo.HubProjects.ProjectId later
    CONSTRAINT UX_Projects_Number UNIQUE (ProjectNumber)
);

/* ---------------------------------------------------------------------
   2. Fields and templates (same model as ExtractIQ v3)
   --------------------------------------------------------------------- */
CREATE TABLE xiq.FieldDefs (
    FieldDefId        int IDENTITY PRIMARY KEY,
    Name              nvarchar(100) NOT NULL,
    DataType          nvarchar(10)  NOT NULL DEFAULT 'Text',   -- Text / Code / Date / Number / Table
    LineMode          nvarchar(10)  NOT NULL DEFAULT 'Join',   -- Join / Lines / List / Table
    Pattern           nvarchar(400) NULL,                      -- value check (regex)
    Synonyms          nvarchar(800) NULL,                      -- other labels, separated by |
    IsRequired        bit NOT NULL DEFAULT 0,
    IsProjectNoSource bit NOT NULL DEFAULT 0,
    IsSystem          bit NOT NULL DEFAULT 0,                  -- cannot be removed (Drawing Number)
    MaxLines          int NULL,
    SortOrder         int NOT NULL DEFAULT 0,
    CONSTRAINT UX_FieldDefs_Name UNIQUE (Name)
);

CREATE TABLE xiq.Templates (
    TemplateId      int IDENTITY PRIMARY KEY,
    TemplateKey     int NOT NULL,                              -- id used by the app
    Name            nvarchar(200) NOT NULL,
    Version         int NOT NULL DEFAULT 1,
    WidthMm         decimal(7,1) NOT NULL,
    HeightMm        decimal(7,1) NOT NULL,
    Orientation     nvarchar(10) NOT NULL,                     -- Landscape / Portrait
    Corner          char(2) NOT NULL DEFAULT 'BR',             -- positions measured in mm from this corner: BR BL TR TL
    ToleranceMm     decimal(4,1) NOT NULL DEFAULT 5,           -- size only breaks ties
    Keyword         nvarchar(200) NULL,
    Priority        int NOT NULL DEFAULT 10,
    IsActive        bit NOT NULL DEFAULT 1,
    SourceDocumentId int NULL,                                 -- PDF it was drawn on (set after first upload)
    SourcePageNo    int NULL,
    ConfigJson      nvarchar(max) NULL,                        -- the template exactly as the app holds it
    CreatedBy       nvarchar(10) NOT NULL DEFAULT 'JR',
    CreatedAtUtc    datetime2 NOT NULL DEFAULT sysutcdatetime(),
    UpdatedAtUtc    datetime2 NOT NULL DEFAULT sysutcdatetime(),
    CONSTRAINT UX_Templates_Key UNIQUE (TemplateKey)
);

/* Field boxes and anchors. Fractions of the sheet, top-left origin, after rotation.
   An anchor can carry the cell it sits in: the full label must be inside that cell. */
CREATE TABLE xiq.TemplateBoxes (
    TemplateBoxId   int IDENTITY PRIMARY KEY,
    TemplateId      int NOT NULL REFERENCES xiq.Templates(TemplateId) ON DELETE CASCADE,
    Kind            nvarchar(10)  NOT NULL,                    -- Field / Anchor
    Name            nvarchar(100) NOT NULL,                    -- field name or anchor label
    FieldDefId      int NULL REFERENCES xiq.FieldDefs(FieldDefId),
    LineMode        nvarchar(10)  NULL,                        -- override of the field's line mode
    X0 float NOT NULL, Y0 float NOT NULL, X1 float NOT NULL, Y1 float NOT NULL,
    CellX0 float NULL, CellY0 float NULL, CellX1 float NULL, CellY1 float NULL,
    SortOrder       int NOT NULL DEFAULT 0
);
CREATE INDEX IX_TemplateBoxes_Template ON xiq.TemplateBoxes(TemplateId);

CREATE TABLE xiq.TemplateVersions (
    TemplateVersionId int IDENTITY PRIMARY KEY,
    TemplateId      int NOT NULL REFERENCES xiq.Templates(TemplateId) ON DELETE CASCADE,
    Version         int NOT NULL,
    SnapshotJson    nvarchar(max) NOT NULL,
    SavedBy         nvarchar(10) NOT NULL DEFAULT 'JR',
    SavedAtUtc      datetime2 NOT NULL DEFAULT sysutcdatetime(),
    CONSTRAINT UX_TemplateVersions UNIQUE (TemplateId, Version)
);

/* ---------------------------------------------------------------------
   3. Drawing intelligence - rules (editable in Settings)
   --------------------------------------------------------------------- */

/* Drawing number formats. .NET regex with named groups:
   project, discipline, zone, series, sheet, suffix (any you use). */
CREATE TABLE xiq.NumberFormats (
    NumberFormatId  int IDENTITY PRIMARY KEY,
    Name            nvarchar(100) NOT NULL,
    Pattern         nvarchar(600) NOT NULL,
    Example         nvarchar(100) NULL,
    Priority        int NOT NULL DEFAULT 10,
    IsActive        bit NOT NULL DEFAULT 1
);

CREATE TABLE xiq.Disciplines (
    Code            nvarchar(10)  NOT NULL PRIMARY KEY,
    Name            nvarchar(100) NOT NULL,
    TitleKeywords   nvarchar(800) NULL                         -- words in titles that suggest this discipline, |
);

CREATE TABLE xiq.SheetTypes (
    Code            nvarchar(20)  NOT NULL PRIMARY KEY,
    Name            nvarchar(100) NOT NULL,
    TitleKeywords   nvarchar(800) NOT NULL,                    -- |
    Priority        int NOT NULL DEFAULT 10                    -- higher wins when several match
);

/* Revision code meaning. Rank orders revisions: StageRank * 1000 + number. */
CREATE TABLE xiq.RevisionPrefixes (
    Prefix          nvarchar(5)   NOT NULL PRIMARY KEY,        -- '' = plain numbers 00, 01 ...
    Meaning         nvarchar(100) NOT NULL,
    StageRank       int NOT NULL
);

CREATE TABLE xiq.Stages (
    Code            nvarchar(20)  NOT NULL PRIMARY KEY,
    Name            nvarchar(100) NOT NULL,
    Keywords        nvarchar(400) NOT NULL,                    -- printed forms, |
    StageRank       int NOT NULL,
    IsForConstruction bit NOT NULL DEFAULT 0
);

/* Every check the app can raise, with its weight in the "needs attention" sort */
CREATE TABLE xiq.CheckCodes (
    Code            nvarchar(30)  NOT NULL PRIMARY KEY,
    Severity        nvarchar(10)  NOT NULL,                    -- Error / Warn / Info
    AttentionRank   int NOT NULL,
    ShortNote       nvarchar(200) NOT NULL,                    -- shown on the list row
    Stage           nvarchar(20)  NOT NULL,                    -- Read / Extract (browser) · Intelligence / Register (server)
    IsActive        bit NOT NULL DEFAULT 1
);

/* ---------------------------------------------------------------------
   4. Uploads, pages and everything read from them
   --------------------------------------------------------------------- */
CREATE TABLE xiq.Batches (
    BatchId         int IDENTITY PRIMARY KEY,
    BatchKey        nvarchar(40) NOT NULL,                     -- id used by the app, e.g. B-0194
    Label           nvarchar(100) NULL,                        -- e.g. Today 10:42
    Name            nvarchar(200) NOT NULL,
    FileCount       int NOT NULL DEFAULT 0,
    PageCount       int NOT NULL DEFAULT 0,
    DuplicateCount  int NOT NULL DEFAULT 0,
    Status          nvarchar(20) NOT NULL DEFAULT 'Reading',   -- Reading / Ready / Done
    CreatedBy       nvarchar(10) NOT NULL DEFAULT 'JR',
    CreatedAtUtc    datetime2 NOT NULL DEFAULT sysutcdatetime(),
    CONSTRAINT UX_Batches_Key UNIQUE (BatchKey)
);

CREATE TABLE xiq.Documents (
    DocumentId      int IDENTITY PRIMARY KEY,
    BatchId         int NOT NULL REFERENCES xiq.Batches(BatchId),
    FileName        nvarchar(400) NOT NULL,
    RelativePath    nvarchar(800) NULL,                        -- path inside a dropped folder
    StoragePath     nvarchar(800) NOT NULL,                    -- Storage\{BatchId}\{Sha256}.pdf; empty when PDFs are not stored (Storage:SavePdfs off)
    Sha256          char(64) NOT NULL,                         -- same file = same value
    FileSizeBytes   bigint NOT NULL,
    LastModifiedUtc datetime2 NULL,
    PageCount       int NOT NULL,
    PdfInfoJson     nvarchar(max) NULL,                        -- Title, Author, Creator, Producer, dates
    MetaJson        nvarchar(max) NULL,                        -- everything the app read about the file
    UploadedAtUtc   datetime2 NOT NULL DEFAULT sysutcdatetime(),
    ReplacedUtc     datetime2 NULL                             -- set when the same file is uploaded again: this copy then keeps only its
                                                               -- register pages, until the new copy's page is accepted
);
/* one current copy per file; replaced copies wait for their pages to be accepted again */
CREATE UNIQUE INDEX UX_Documents_Sha ON xiq.Documents(Sha256) WHERE ReplacedUtc IS NULL;
CREATE INDEX IX_Documents_Sha_Replaced ON xiq.Documents(Sha256) WHERE ReplacedUtc IS NOT NULL;   -- usp_SaveToRegister finds the replaced copies of a file
CREATE INDEX IX_Documents_Batch ON xiq.Documents(BatchId);

CREATE TABLE xiq.Pages (
    PageId          int IDENTITY PRIMARY KEY,
    PageKey         int NOT NULL,                              -- id used by the app
    DocumentId      int NOT NULL REFERENCES xiq.Documents(DocumentId),
    BatchKey        nvarchar(40) NULL,
    PageNo          int NOT NULL,
    WidthMm         decimal(7,1) NOT NULL,
    HeightMm        decimal(7,1) NOT NULL,
    WidthPt         decimal(9,2) NOT NULL,
    HeightPt        decimal(9,2) NOT NULL,
    IsoSize         nvarchar(10) NULL,
    Orientation     nvarchar(10) NOT NULL,
    Rotation        int NOT NULL DEFAULT 0,
    TextQuality     nvarchar(10) NOT NULL,                     -- Good / Poor / None
    WordCount       int NOT NULL DEFAULT 0,
    -- matching
    Method          nvarchar(20) NULL,                         -- Template / Cells / Pairing / None
    TemplateKey     int NULL,                                  -- xiq.Templates.TemplateKey
    TemplateVersion int NULL,
    MatchScore      decimal(4,3) NULL,
    AnchorsFound    int NULL,
    AnchorsTotal    int NULL,
    ShiftXMm        decimal(6,2) NULL,
    ShiftYMm        decimal(6,2) NULL,
    CellsRead       bit NOT NULL DEFAULT 0,
    -- key values (copies of PageFields for fast lists)
    DrawingNumber   nvarchar(400) NULL,
    Revision        nvarchar(100) NULL,
    Title           nvarchar(max) NULL,
    ProjectNumber   nvarchar(50)  NULL,                        -- from the drawing number; no matching yet
    -- review
    MinConfidence   decimal(4,3) NULL,
    Status          nvarchar(20) NOT NULL DEFAULT 'Read',      -- Auto / NeedsReview / Verified (verified pages are in the register)
    AttentionRank   int NOT NULL DEFAULT 0,                    -- highest rank of open flags (100 = no text)
    AttentionNote   nvarchar(300) NULL,                        -- short note shown on the row
    VerifiedBy      nvarchar(10) NULL,
    VerifiedAtUtc   datetime2 NULL,
    ExtractedAtUtc  datetime2 NOT NULL DEFAULT sysutcdatetime(),
    WorkspaceClearedUtc datetime2 NULL,                        -- set when Clear workspace hides a page that is in the register (the page and its data stay)
    CONSTRAINT UX_Pages UNIQUE (DocumentId, PageNo),
    CONSTRAINT UX_Pages_Key UNIQUE (PageKey)
);
CREATE INDEX IX_Pages_Attention ON xiq.Pages(Status, AttentionRank DESC);
CREATE INDEX IX_Pages_Dwg ON xiq.Pages(DrawingNumber, Revision);

/* Full text for search (and later AI) */
CREATE TABLE xiq.PageText (
    PageId          int NOT NULL PRIMARY KEY REFERENCES xiq.Pages(PageId) ON DELETE CASCADE,
    FullText        nvarchar(max) NULL,                        -- line by line
    NormText        nvarchar(max) NULL                         -- upper case, T 01 -> T01
);

/* Raw data kept for AI and re-extraction without re-reading the PDF.
   Stored with COMPRESS(); read with CAST(DECOMPRESS(x) AS nvarchar(max)). */
CREATE TABLE xiq.PageRaw (
    PageId          int NOT NULL PRIMARY KEY REFERENCES xiq.Pages(PageId) ON DELETE CASCADE,
    StateJson       nvarchar(max) NULL,                        -- the page as the app holds it (fields, revisions, flags, status)
    WordsJson       varbinary(max) NULL,                       -- [{t,x0,y0,x1,y1,a,h,f,ii}]
    RawJson         varbinary(max) NULL,                       -- pdf.js items with transform, fonts, annotations, page info
    VectorLinesJson varbinary(max) NULL                        -- {h:[[from,to,at]], v:[...]} cell lines
);

CREATE TABLE xiq.PageFields (
    PageFieldId     int IDENTITY PRIMARY KEY,
    PageId          int NOT NULL REFERENCES xiq.Pages(PageId) ON DELETE CASCADE,
    FieldDefId      int NULL REFERENCES xiq.FieldDefs(FieldDefId),
    FieldName       nvarchar(100) NOT NULL,
    Value           nvarchar(max) NULL,                        -- never cut short
    ValuesJson      nvarchar(max) NULL,                        -- List mode
    Source          nvarchar(10) NOT NULL,                     -- Box / BoxS / Cell / Pairing / Rules / Table / Manual / None
    Confidence      decimal(4,3) NOT NULL DEFAULT 0,
    PatternOk       bit NULL,
    X0 float NULL, Y0 float NULL, X1 float NULL, Y1 float NULL,
    OriginalValue   nvarchar(max) NULL,                        -- value before a person changed it
    CorrectedBy     nvarchar(10) NULL,
    CorrectedAtUtc  datetime2 NULL,
    CONSTRAINT UX_PageFields UNIQUE (PageId, FieldName)
);

/* Revision table rows printed on the sheet, oldest first (R1 = oldest) */
CREATE TABLE xiq.PageRevisions (
    PageRevisionId  int IDENTITY PRIMARY KEY,
    PageId          int NOT NULL REFERENCES xiq.Pages(PageId) ON DELETE CASCADE,
    Seq             int NOT NULL,                              -- 1 = oldest
    RevCode         nvarchar(50)  NULL,
    Description     nvarchar(max) NULL,
    DatePrinted     nvarchar(100) NULL,
    DateIso         date NULL,
    ByText          nvarchar(200) NULL,
    IsLatest        bit NOT NULL DEFAULT 0,
    RevRank         int NULL,                                  -- from RevisionPrefixes
    X0Mm float NULL, Y0Mm float NULL, X1Mm float NULL, Y1Mm float NULL,
    IsManual        bit NOT NULL DEFAULT 0,
    CONSTRAINT UX_PageRevisions UNIQUE (PageId, Seq)
);

/* What the drawing intelligence step worked out for each page */
CREATE TABLE xiq.PageDrawingInfo (
    PageId          int NOT NULL PRIMARY KEY REFERENCES xiq.Pages(PageId) ON DELETE CASCADE,
    NumberFormatId  int NULL,                                  -- xiq.NumberFormats (no key: rules can be replaced)
    ProjectCode     nvarchar(20)  NULL,
    DisciplineCode  nvarchar(10)  NULL,
    DisciplineFromTitle nvarchar(10) NULL,
    ZoneCode        nvarchar(20)  NULL,                        -- building / tower / zone segment
    SeriesCode      nvarchar(20)  NULL,
    SheetSeq        int NULL,
    Suffix          nvarchar(10)  NULL,
    SheetTypeCode   nvarchar(20)  NULL,                        -- PLAN, SECTION, ELEVATION ...
    LevelsJson      nvarchar(400) NULL,                        -- ["37","38",...,"44","46","47","48"]
    TowersJson      nvarchar(200) NULL,                        -- ["T01"]
    ScaleText       nvarchar(40)  NULL,
    ScaleDenominator int NULL,                                 -- 1:100 -> 100
    IsNts           bit NOT NULL DEFAULT 0,
    StageCode       nvarchar(20)  NULL,
    RevPrefix       nvarchar(5)   NULL,
    RevNumber       int NULL,
    RevRank         int NULL,
    RevTableLatest  nvarchar(20)  NULL,                        -- latest code in the revision table
    WorkedOutAtUtc  datetime2 NOT NULL DEFAULT sysutcdatetime()
);

CREATE TABLE xiq.PageFlags (
    PageFlagId      int IDENTITY PRIMARY KEY,
    PageId          int NOT NULL REFERENCES xiq.Pages(PageId) ON DELETE CASCADE,
    Code            nvarchar(30) NOT NULL,                     -- see xiq.CheckCodes
    FieldName       nvarchar(100) NULL,
    Message         nvarchar(max) NOT NULL,
    Source          nvarchar(10) NOT NULL DEFAULT 'App',       -- App (browser checks) / Server (intelligence, register)
    IsResolved      bit NOT NULL DEFAULT 0,
    RaisedAtUtc     datetime2 NOT NULL DEFAULT sysutcdatetime()
);
CREATE INDEX IX_PageFlags_Page ON xiq.PageFlags(PageId, IsResolved);

/* Comments and markups put on a sheet after it was issued: PDF annotations, and markups burned into the page (notes, clouds, boxes, arrows).
   Read in the browser; positions are fractions of the page (0-1, top-left origin). */
CREATE TABLE xiq.PageComments (
    PageCommentId   int IDENTITY PRIMARY KEY,
    PageId          int NOT NULL REFERENCES xiq.Pages(PageId) ON DELETE CASCADE,
    Seq             int NOT NULL,                              -- number on the sheet, top to bottom
    Kind            nvarchar(30) NOT NULL,                     -- Note, Comment, Rectangle, Cloud, Ellipse, Arrow, Line, Freehand, Highlight…
    Source          nvarchar(12) NOT NULL,                     -- Drawn (burned into the page) / Annotation (PDF comment)
    CommentText     nvarchar(max) NULL,
    AboutText       nvarchar(max) NULL,                        -- sheet text the markup surrounds
    NearSeq         int NULL,                                  -- a note next to another markup
    Author          nvarchar(200) NULL,                        -- PDF comments only
    CommentDate     nvarchar(40) NULL,                         -- PDF comments only (ISO)
    Colour          nvarchar(9) NULL,                          -- #rrggbb
    LineWidthMm     float NULL,
    X0 float NULL, Y0 float NULL, X1 float NULL, Y1 float NULL,
    CONSTRAINT UX_PageComments UNIQUE (PageId, Seq)
);

/* ---------------------------------------------------------------------
   5. Register: one row per drawing, one row per issue (revision received)
   --------------------------------------------------------------------- */
CREATE TABLE xiq.Drawings (
    DrawingId       int IDENTITY PRIMARY KEY,
    DrawingNumber   nvarchar(400) NOT NULL,
    ProjectNumber   nvarchar(50)  NULL,
    DisciplineCode  nvarchar(10)  NULL,
    ZoneCode        nvarchar(20)  NULL,
    SheetTypeCode   nvarchar(20)  NULL,
    LevelsJson      nvarchar(400) NULL,
    Title           nvarchar(max) NULL,                        -- from the current issue
    LatestRevision  nvarchar(100) NULL,                        -- highest revision saved so far (display only)
    LatestStage     nvarchar(20)  NULL,
    LatestIssueId   int NULL,
    IssueCount      int NOT NULL DEFAULT 0,
    FirstSeenUtc    datetime2 NOT NULL DEFAULT sysutcdatetime(),
    LastIssuedUtc   datetime2 NULL,
    CONSTRAINT UX_Drawings_Number UNIQUE (DrawingNumber)
);

CREATE TABLE xiq.DrawingIssues (
    DrawingIssueId  int IDENTITY PRIMARY KEY,
    DrawingId       int NOT NULL REFERENCES xiq.Drawings(DrawingId),
    PageId          int NOT NULL REFERENCES xiq.Pages(PageId),
    Revision        nvarchar(100) NULL,
    RevRank         int NULL,
    StageCode       nvarchar(20)  NULL,
    Title           nvarchar(max) NULL,
    IssueDate       date NULL,
    IsConflict      bit NOT NULL DEFAULT 0,                    -- replaced: a later file of the same revision was accepted (kept in the history)
    ReceivedAtUtc   datetime2 NOT NULL DEFAULT sysutcdatetime(),
    CONSTRAINT UX_DrawingIssues_Page UNIQUE (PageId)
);
CREATE INDEX IX_DrawingIssues_Drawing ON xiq.DrawingIssues(DrawingId, RevRank DESC);

/* Every acceptance kept for good: a frozen copy of the sheet (fields, revision table, text, word positions, file).
   Reopening, editing, Clear workspace or uploading again never change it. Label: Revision.CopyNo (2.1, 2.2 …). */
CREATE TABLE xiq.DrawingVersions (
    VersionId       int IDENTITY PRIMARY KEY,
    DrawingNumber   nvarchar(400) NOT NULL,                    -- as accepted (a corrected number files the version under the corrected one)
    Revision        nvarchar(100) NULL,
    RevRank         int NULL,
    CopyNo          int NOT NULL,                              -- 1, 2, 3 … per drawing number and revision: label Revision.CopyNo
    StageCode       nvarchar(20)  NULL,
    Title           nvarchar(max) NULL,
    IssueDate       date NULL,
    -- where it came from (no foreign keys: the page and document may be gone later, the version stays)
    PageId          int NULL,
    PageKey         int NULL,
    PageNo          int NULL,
    DocumentId      int NULL,
    FileName        nvarchar(400) NULL,
    RelativePath    nvarchar(800) NULL,
    StoragePath     nvarchar(800) NULL,                        -- the stored PDF; kept while any version uses it
    Sha256          char(64) NULL,
    BatchKey        nvarchar(40) NULL,
    TemplateKey     int NULL,
    WidthMm         decimal(7,1) NULL,
    HeightMm        decimal(7,1) NULL,
    -- the frozen data
    FieldsJson      nvarchar(max) NULL,                        -- [{FieldName, Value, ValuesJson, OriginalValue, Source, Confidence, X0..Y1}]
    RevisionsJson   nvarchar(max) NULL,                        -- revision table rows
    FullText        nvarchar(max) NULL,
    WordsJson       varbinary(max) NULL,                       -- COMPRESS(words with positions), as xiq.PageRaw
    ContentHash     char(64) NOT NULL,                         -- fields + revision table + text: equal hash = identical content
    IdenticalToId   int NULL,                                  -- an earlier version of the same revision with the same content
    PrevVersionId   int NULL,                                  -- the version ChangeJson compares with
    ChangeJson      nvarchar(max) NULL,                        -- differences from PrevVersionId, worked out when accepted
    AcceptedBy      nvarchar(10) NOT NULL DEFAULT N'JR',
    AcceptedAtUtc   datetime2 NOT NULL DEFAULT sysutcdatetime(),
    WithdrawnAtUtc  datetime2 NULL                             -- the page was reopened: kept, but no longer current
);
CREATE INDEX IX_DrawingVersions_Number ON xiq.DrawingVersions(DrawingNumber, RevRank, CopyNo);
CREATE INDEX IX_DrawingVersions_Page ON xiq.DrawingVersions(PageId) WHERE WithdrawnAtUtc IS NULL;
CREATE INDEX IX_DrawingVersions_Storage ON xiq.DrawingVersions(Sha256) INCLUDE (StoragePath);

CREATE TABLE xiq.AuditLog (
    AuditId         bigint IDENTITY PRIMARY KEY,
    UserInitials    nvarchar(10) NOT NULL DEFAULT 'JR',
    Action          nvarchar(60) NOT NULL,                     -- Upload, Extract, EditField, Verify, SaveToRegister, SaveTemplate ...
    Entity          nvarchar(60) NOT NULL,
    EntityId        int NOT NULL,
    BeforeJson      nvarchar(max) NULL,
    AfterJson       nvarchar(max) NULL,
    AtUtc           datetime2 NOT NULL DEFAULT sysutcdatetime()
);
CREATE INDEX IX_AuditLog_Entity ON xiq.AuditLog(Entity, EntityId);

/* Measurement: correct values (ground truth), search synonyms and benchmark runs (also in patch_2026-12-14_truth_synonyms_bench.sql) */
CREATE TABLE xiq.CorrectValues (
    CorrectValueId  int IDENTITY PRIMARY KEY,
    FileName        nvarchar(260) NOT NULL,                    -- PDF file name, as uploaded
    PageNo          int NOT NULL,                              -- sheet (page) number in the file, from 1
    FieldName       nvarchar(100) NOT NULL,                    -- Drawing Number, Title, Revision ...
    Value           nvarchar(max) NULL,
    CreatedBy       nvarchar(10) NOT NULL DEFAULT 'JR',
    CreatedAtUtc    datetime2 NOT NULL DEFAULT sysutcdatetime(),
    CONSTRAINT UX_CorrectValues_Key UNIQUE (FileName, PageNo, FieldName)
);

CREATE TABLE xiq.SearchSynonyms (
    SearchSynonymId int IDENTITY PRIMARY KEY,
    Term            nvarchar(200) NOT NULL,                    -- upper case, e.g. FIRE PUMP ROOM
    Alternatives    nvarchar(800) NOT NULL,                    -- separated by |, e.g. FIRE PUMP|PUMP ROOM|FPR
    SortOrder       int NOT NULL DEFAULT 0,
    CreatedBy       nvarchar(10) NOT NULL DEFAULT 'JR',
    UpdatedAtUtc    datetime2 NOT NULL DEFAULT sysutcdatetime(),
    CONSTRAINT UX_SearchSynonyms_Term UNIQUE (Term)
);

CREATE TABLE xiq.BenchmarkRuns (
    BenchmarkRunId  int IDENTITY PRIMARY KEY,
    Method          nvarchar(100) NOT NULL,                    -- Typing by hand, ACC drawing extraction, ExtractIQ
    Pages           int NOT NULL,                              -- sheets in the run
    Minutes         decimal(9,2) NOT NULL,                     -- upload to last accept
    FieldsCorrectPct decimal(5,2) NULL,                        -- 0-100; empty = not measured
    EditsPerPage    decimal(6,2) NULL,
    Note            nvarchar(400) NULL,                        -- 'placeholder' until measured
    SortOrder       int NOT NULL DEFAULT 0,
    RunAtUtc        datetime2 NOT NULL DEFAULT sysutcdatetime(),
    CreatedBy       nvarchar(10) NOT NULL DEFAULT 'JR'
);
GO

/* ---------------------------------------------------------------------
   6. Seed data
   --------------------------------------------------------------------- */
INSERT xiq.Users (Initials, FullName, IsDefault) VALUES (N'JR', N'Jaison Pallivilayil Raju', 1);

INSERT xiq.Settings ([Key], Value, Note) VALUES
 (N'Upload.MaxFiles',       N'500',  NULL),
 (N'Upload.Parallel',       N'3',    NULL),
 (N'Match.AnchorRadiusMm',  N'30',   N'search radius for each anchor'),
 (N'Match.AgreeMm',         N'3',    N'anchors must agree on the shift within this'),
 (N'Match.AutoScore',       N'0.80', NULL),
 (N'Review.AutoConfidence', N'0.90', N'Auto when every required field reaches this and there are no flags'),
 (N'RevTable.MaxRows',      N'15',   NULL),
 (N'RevTable.RevLabels',    N'REV|REV.|REVISION|REV NO|ISSUE', NULL),
 (N'RevTable.DescLabels',   N'DESCRIPTION|AMENDMENT|AMENDMENTS|DETAILS|REMARKS|PURPOSE', NULL),
 (N'RevTable.DateLabels',   N'DATE', NULL),
 (N'RevTable.ByLabels',     N'BY|DRN|DRAWN|CHK|CHKD|APP|APPD|INITIALS|SIGN', NULL),
 (N'Scale.Standard',        N'1|2|5|10|20|25|50|75|100|125|150|200|250|300|400|500|750|1000|1250|1500|2000|2500|5000', N'accepted 1:n values'),
 (N'Check.DrawingNumberPattern', N'off', N'pattern check switched off for now'),
 (N'Check.FileName',        N'off',  N'file name check switched off for now'),
 (N'Workspace.Name',        N'ExtractIQ', NULL);

SET IDENTITY_INSERT xiq.FieldDefs ON;
INSERT xiq.FieldDefs (FieldDefId, Name, DataType, LineMode, Pattern, Synonyms, IsRequired, IsProjectNoSource, IsSystem, MaxLines, SortOrder) VALUES
 (1,  N'Drawing Number',   N'Code',  N'Join',  NULL,                                      N'Drawing Number|DWG NO|DRAWING NO|DRG NO|SHEET NO', 1, 1, 1, NULL, 1),
 (2,  N'Title',            N'Text',  N'Join',  NULL,                                      N'Title|DRAWING TITLE|SHEET TITLE', 1, 0, 0, 3, 2),
 (3,  N'Revision',         N'Code',  N'Join',  N'^[A-Z0-9]{1,3}$',                        N'Rev|REVISION|REV NO', 1, 0, 0, NULL, 3),
 (4,  N'Stage',            N'Text',  N'Join',  NULL,                                      N'STAGE|STATUS|PURPOSE OF ISSUE', 0, 0, 0, NULL, 4),
 (5,  N'Scale',            N'Text',  N'Join',  N'^(1\s*:\s*\d{1,5}|NTS|N\.T\.S\.?|AS SHOWN|AS INDICATED|As shown|As indicated)$', N'SCALE', 0, 0, 0, NULL, 5),
 (6,  N'Date',             N'Date',  N'Join',  N'^\d{1,2}[/.-]\d{1,2}[/.-]\d{2,4}$',      N'DATE|ISSUE DATE', 0, 0, 0, NULL, 6),
 (7,  N'Project',          N'Text',  N'Join',  NULL,                                      N'Project|PROJECT NAME', 0, 0, 0, NULL, 7),
 (8,  N'Drawn By',         N'Text',  N'Join',  NULL,                                      N'DRAWN|DRAWN BY', 0, 0, 0, NULL, 8),
 (9,  N'Checked By',       N'Text',  N'Join',  NULL,                                      N'CHECKED|CHECKED BY', 0, 0, 0, NULL, 9),
 (10, N'Approved By',      N'Text',  N'Join',  NULL,                                      N'APPROVED|APPROVED BY', 0, 0, 0, NULL, 10),
 (11, N'Revision History', N'Table', N'Table', NULL,                                      N'Revision History', 0, 0, 0, NULL, 11);
SET IDENTITY_INSERT xiq.FieldDefs OFF;

SET IDENTITY_INSERT xiq.Templates ON;
INSERT xiq.Templates (TemplateId, TemplateKey, Name, Version, WidthMm, HeightMm, Orientation, Corner, ToleranceMm, Keyword, Priority, IsActive)
VALUES (1, 1, N'PNCA A0 vertical strip', 3, 1197, 841, N'Landscape', 'BR', 5, NULL, 10, 1);
SET IDENTITY_INSERT xiq.Templates OFF;

INSERT xiq.TemplateBoxes (TemplateId, Kind, Name, FieldDefId, LineMode, X0, Y0, X1, Y1, SortOrder) VALUES
 (1, N'Field',  N'Project',          7,  NULL,    .918, .911,  .995, .922,  1),
 (1, N'Field',  N'Title',            2,  NULL,    .918, .941,  .995, .962,  2),
 (1, N'Field',  N'Stage',            4,  NULL,    .918, .967,  .934, .974,  3),
 (1, N'Field',  N'Drawn By',         8,  NULL,    .934, .967,  .946, .974,  4),
 (1, N'Field',  N'Checked By',       9,  NULL,    .946, .967,  .959, .974,  5),
 (1, N'Field',  N'Approved By',      10, NULL,    .959, .967,  .970, .974,  6),
 (1, N'Field',  N'Scale',            5,  NULL,    .970, .967,  .984, .974,  7),
 (1, N'Field',  N'Drawing Number',   1,  NULL,    .918, .978,  .972, .988,  8),
 (1, N'Field',  N'Revision',         3,  NULL,    .983, .978,  .997, .988,  9),
 (1, N'Field',  N'Revision History', 11, N'Table', .915, .7935, .998, .8005, 10),
 (1, N'Anchor', N'Drawing Number',   NULL, NULL,  .920, .975,  .932, .978,  1),
 (1, N'Anchor', N'Title',            NULL, NULL,  .919, .937,  .922, .939,  2),
 (1, N'Anchor', N'Project',          NULL, NULL,  .920, .907,  .925, .910,  3),
 (1, N'Anchor', N'Consultant',       NULL, NULL,  .919, .877,  .927, .880,  4),
 (1, N'Anchor', N'STAGE',            NULL, NULL,  .920, .965,  .923, .967,  5),
 (1, N'Anchor', N'SCALE',            NULL, NULL,  .972, .965,  .975, .967,  6);

INSERT xiq.TemplateVersions (TemplateId, Version, SnapshotJson)
VALUES (1, 3, N'{"note":"seeded from ExtractIQ v3 built-in template"}');

/* Drawing number formats (most specific first) */
INSERT xiq.NumberFormats (Name, Pattern, Example, Priority) VALUES
 (N'PNCA 6 parts',  N'^(?<project>\d{4,6})-(?<discipline>[A-Z]{2,3})-(?<zone>[A-Z0-9]{2,4})-(?<series>[A-Z0-9]{2,4})-(?<sheet>\d{3,4}[A-Z]?)-(?<suffix>\d{2,3}[A-Z]?)$', N'24026-AR-T01-02-120-00, 24026-LA-APT-00-100-07B, 22017-EE-APT-03AB-118A-01', 20),
 (N'PNCA 5 parts',  N'^(?<project>\d{4,6})-(?<discipline>[A-Z]{2,3})-(?<zone>[A-Z0-9]{2,4})-(?<series>[A-Z0-9]{2})-(?<sheet>\d{3,4})$',                    N'22017-AR-APT-02-100',    10),
 (N'ISO 19650 style', N'^(?<project>[A-Z0-9]{2,6})-(?<originator>[A-Z0-9]{2,6})-(?<zone>[A-Z0-9]{1,4})-(?<level>[A-Z0-9]{2,3})-(?<type>[A-Z]{2})-(?<discipline>[A-Z]{1,2})-(?<sheet>\d{4,6})$', N'PRJ-PNC-T1-L02-DR-A-0001', 5);

INSERT xiq.Disciplines (Code, Name, TitleKeywords) VALUES
 (N'AR', N'Architecture',          N'DOOR|WINDOW|STAIR|WALL TYPE|FINISHES|AREA PLAN|FURNITURE LAYOUT|TOILET'),
 (N'A',  N'Architecture',          N'DOOR|WINDOW|STAIR|WALL TYPE|FINISHES|AREA PLAN'),
 (N'ID', N'Interior Design',       N'INTERIOR|JOINERY|FF&E|FURNITURE|FINISHES'),
 (N'ST', N'Structure',             N'STRUCTURAL|SLAB|COLUMN|BEAM|FOUNDATION|PILE|REINFORCEMENT|RAFT'),
 (N'S',  N'Structure',             N'STRUCTURAL|SLAB|COLUMN|BEAM|FOUNDATION'),
 (N'ME', N'Mechanical',            N'HVAC|DUCT|CHILLED|VENTILATION|AHU|FCU'),
 (N'M',  N'Mechanical',            N'HVAC|DUCT|VENTILATION'),
 (N'EL', N'Electrical',            N'ELECTRICAL|LIGHTING|POWER|SMALL POWER|LV|CABLE|DB'),
 (N'E',  N'Electrical',            N'ELECTRICAL|LIGHTING|POWER'),
 (N'PL', N'Plumbing and Drainage', N'PLUMBING|DRAINAGE|WATER SUPPLY|SANITARY'),
 (N'FF', N'Fire Fighting',         N'FIRE FIGHTING|SPRINKLER|HOSE REEL|FIRE PUMP'),
 (N'FA', N'Fire Alarm',            N'FIRE ALARM|DETECTION'),
 (N'LS', N'Landscape',             N'LANDSCAPE|HARDSCAPE|SOFTSCAPE|PLANTING|IRRIGATION'),
 (N'CV', N'Civil and Infrastructure', N'ROAD|INFRASTRUCTURE|CIVIL|GRADING|EXTERNAL WORKS'),
 (N'FC', N'Facade',                N'FACADE|CURTAIN WALL|CLADDING|GLAZING|SLIDE DOOR|SLIDING DOOR'),
 (N'VT', N'Vertical Transport',    N'ELEVATOR|ESCALATOR|TRAVELATOR|LIFT SHAFT|LIFT PIT|LIFT MACHINE|LIFT CAR'),
 (N'GN', N'General',               N'COVER|DRAWING LIST|GENERAL NOTES|LEGEND');

INSERT xiq.SheetTypes (Code, Name, TitleKeywords, Priority) VALUES
 (N'COVER',     N'Cover sheet',             N'COVER|TITLE SHEET|DRAWING LIST|DRAWING INDEX', 50),
 (N'NOTES',     N'Notes and legend',        N'GENERAL NOTES|NOTES|LEGEND|ABBREVIATIONS|SYMBOLS', 45),
 (N'SCHEDULE',  N'Schedule',                N'SCHEDULE|MATRIX|TABLE', 40),
 (N'RCP',       N'Reflected ceiling plan',  N'REFLECTED CEILING|CEILING PLAN|RCP', 35),
 (N'DETAIL',    N'Detail',                  N'DETAIL|DETAILS|ENLARGED|TYPICAL DETAIL', 30),
 (N'SECTION',   N'Section',                 N'SECTION|SECTIONS', 25),
 (N'ELEVATION', N'Elevation',               N'ELEVATION|ELEVATIONS', 25),
 (N'3D',        N'3D / axonometric',        N'AXONOMETRIC|ISOMETRIC|3D VIEW|PERSPECTIVE', 20),
 (N'SITE',      N'Site plan',               N'SITE PLAN|MASTER PLAN|LOCATION PLAN|KEY PLAN', 15),
 (N'PLAN',      N'Plan',                    N'FLOOR PLAN|PLAN|LAYOUT|ROOF PLAN', 10);

INSERT xiq.RevisionPrefixes (Prefix, Meaning, StageRank) VALUES
 (N'',  N'Numbered revision (00, 01, ...)', 1),
 (N'P', N'Preliminary / for information',    1),
 (N'T', N'Tender',                           2),
 (N'C', N'Construction / contractual',       3),
 (N'A', N'As built',                         4);

INSERT xiq.Stages (Code, Name, Keywords, StageRank, IsForConstruction) VALUES
 (N'CONCEPT',   N'Concept design',       N'CONCEPT|CD', 1, 0),
 (N'SCHEMATIC', N'Schematic design',     N'SCHEMATIC|SD', 2, 0),
 (N'DD',        N'Design development',   N'DESIGN DEVELOPMENT|DD|DETAILED DESIGN', 3, 0),
 (N'AUTH',      N'Authority submission', N'AUTHORITY|SUBMISSION|PERMIT|NOC|DM|DUBAI MUNICIPALITY|MUNICIPALITY', 4, 0),
 (N'TENDER',    N'Tender',               N'TENDER|IFT|FOR TENDER', 5, 0),
 (N'IFC',       N'Issued for construction', N'IFC|FOR CONSTRUCTION|ISSUED FOR CONSTRUCTION|CONSTRUCTION', 6, 1),
 (N'ASBUILT',   N'As built',             N'AS BUILT|AS-BUILT|RECORD', 7, 1);

/* Attention model: highest open rank decides the sort and the row note */
INSERT xiq.CheckCodes (Code, Severity, AttentionRank, ShortNote, Stage) VALUES
 (N'NO_TEXT',          N'Error', 100, N'Sheet has no text',                         N'Read'),
 (N'MISSING',          N'Error',  95, N'Required value missing',                    N'Extract'),
 (N'DUPLICATE',        N'Info',   45, N'Same drawing number as another sheet with a different title (kept as it is)', N'Register'),
 (N'SAME_REV_CHANGED', N'Info',   35, N'Another copy of a revision already accepted (kept as a new version)', N'Register'),
 (N'REV_MATCH',        N'Error',  88, N'Title block revision differs from the revision table', N'Extract'),
 (N'REV_OLDER',        N'Warn',   85, N'Older than a revision already in the register', N'Register'),
 (N'TPL_NONE',         N'Warn',   80, N'Template not found',                        N'Extract'),
 (N'TPL_PARTIAL',      N'Warn',   70, N'Template partly matched',                   N'Extract'),
 (N'PATTERN',          N'Warn',   65, N'Value does not look right',                 N'Extract'),
 (N'NUM_FORMAT',       N'Warn',   60, N'Drawing number does not fit a known format', N'Intelligence'),
 (N'REV_ORDER',        N'Warn',   55, N'Revision table is out of order',            N'Extract'),
 (N'REV_DATE',         N'Warn',   55, N'Revision dates go backwards',               N'Extract'),
 (N'REV_EMPTY',        N'Warn',   55, N'Revision table not found',                  N'Extract'),
 (N'REV_LIMIT',        N'Info',   55, N'Revision table has more rows than the limit', N'Extract'),
 (N'DISC_MISMATCH',    N'Info',   50, N'Discipline code and title disagree',        N'Intelligence'),
 (N'STAGE_REV',        N'Warn',   50, N'Stage and revision code disagree',          N'Intelligence'),
 (N'SCALE_CHECK',      N'Info',   45, N'Scale is not a standard value',             N'Intelligence'),
 (N'TITLE_CHANGED',    N'Info',   45, N'Title changed since the previous revision', N'Register'),
 (N'LOW_CONF',         N'Info',   40, N'Low confidence',                            N'Extract'),
 (N'SEQ_GAP',          N'Info',   30, N'Gap in the sheet numbers of this series',   N'Register');

/* Search synonyms: starter set, editable in Settings > Search synonyms */
INSERT xiq.SearchSynonyms (Term, Alternatives, SortOrder) VALUES
 (N'FIRE PUMP ROOM',  N'FIRE PUMP|PUMP ROOM|FPR', 1),
 (N'ELECTRICAL ROOM', N'ELEC ROOM|LV ROOM',       2),
 (N'TELECOM ROOM',    N'TEL ROOM|ICT ROOM',       3),
 (N'LIFT LOBBY',      N'LIFT LOBBIES',            4);

/* Benchmark: placeholders until the measured runs replace them in Settings > Benchmark */
INSERT xiq.BenchmarkRuns (Method, Pages, Minutes, Note, SortOrder) VALUES
 (N'Typing by hand',         100, 500, N'placeholder', 1),
 (N'ACC drawing extraction', 100,  95, N'placeholder', 2),
 (N'ExtractIQ',              100,  22, N'placeholder', 3);
GO

/* ---------------------------------------------------------------------
   7. Views
   --------------------------------------------------------------------- */

/* Review list: needs attention first */
CREATE VIEW xiq.vAttentionQueue AS
SELECT p.PageId, d.FileName, p.PageNo, p.DrawingNumber, p.Revision, p.Title,
       p.Status, p.AttentionRank, p.AttentionNote, p.MinConfidence,
       t.Name AS TemplateName, p.MatchScore, p.TextQuality, b.Name AS BatchName
FROM xiq.Pages p
JOIN xiq.Documents d ON d.DocumentId = p.DocumentId
JOIN xiq.Batches   b ON b.BatchId = d.BatchId
LEFT JOIN xiq.Templates t ON t.TemplateKey = p.TemplateKey
WHERE p.Status IN (N'Auto', N'NeedsReview');
GO

/* Register: one row per drawing, latest saved revision, R1..R15 from that sheet's revision table */
CREATE VIEW xiq.vRegister AS
SELECT dw.DrawingId, dw.DrawingNumber, dw.ProjectNumber, dw.DisciplineCode, ds.Name AS Discipline,
       dw.ZoneCode, dw.SheetTypeCode, dw.LevelsJson, dw.Title, dw.LatestRevision, dw.LatestStage,
       di.IssueDate, dw.IssueCount, dw.LastIssuedUtc, di.PageId AS LatestPageId, pg.PageKey AS LatestPageKey, doc.FileName,
       doc.UploadedAtUtc, bt.BatchKey, pg.PageNo, doc.RelativePath, pg.DocumentId, tp.Name AS TemplateName,
       r.R1, r.R2, r.R3, r.R4, r.R5, r.R6, r.R7, r.R8, r.R9, r.R10, r.R11, r.R12, r.R13, r.R14, r.R15
FROM xiq.Drawings dw
LEFT JOIN xiq.Disciplines   ds  ON ds.Code = dw.DisciplineCode
LEFT JOIN xiq.DrawingIssues di  ON di.DrawingIssueId = dw.LatestIssueId
LEFT JOIN xiq.Pages         pg  ON pg.PageId = di.PageId
LEFT JOIN xiq.Documents     doc ON doc.DocumentId = pg.DocumentId
LEFT JOIN xiq.Batches       bt  ON bt.BatchId = doc.BatchId
LEFT JOIN xiq.Templates     tp  ON tp.TemplateKey = pg.TemplateKey
LEFT JOIN (
    SELECT PageId,
       MAX(CASE WHEN Seq = 1  THEN RevCode END) AS R1,  MAX(CASE WHEN Seq = 2  THEN RevCode END) AS R2,
       MAX(CASE WHEN Seq = 3  THEN RevCode END) AS R3,  MAX(CASE WHEN Seq = 4  THEN RevCode END) AS R4,
       MAX(CASE WHEN Seq = 5  THEN RevCode END) AS R5,  MAX(CASE WHEN Seq = 6  THEN RevCode END) AS R6,
       MAX(CASE WHEN Seq = 7  THEN RevCode END) AS R7,  MAX(CASE WHEN Seq = 8  THEN RevCode END) AS R8,
       MAX(CASE WHEN Seq = 9  THEN RevCode END) AS R9,  MAX(CASE WHEN Seq = 10 THEN RevCode END) AS R10,
       MAX(CASE WHEN Seq = 11 THEN RevCode END) AS R11, MAX(CASE WHEN Seq = 12 THEN RevCode END) AS R12,
       MAX(CASE WHEN Seq = 13 THEN RevCode END) AS R13, MAX(CASE WHEN Seq = 14 THEN RevCode END) AS R14,
       MAX(CASE WHEN Seq = 15 THEN RevCode END) AS R15
    FROM xiq.PageRevisions
    GROUP BY PageId
) r ON r.PageId = di.PageId;
GO

/* Revision history of every drawing as received (all issues) */
CREATE VIEW xiq.vDrawingHistory AS
SELECT dw.DrawingId, dw.DrawingNumber, di.DrawingIssueId, di.Revision, di.RevRank, di.StageCode, di.Title, di.IssueDate,
       di.IsConflict, di.ReceivedAtUtc, doc.FileName, di.PageId, pg.PageKey,
       CASE WHEN dw.LatestIssueId = di.DrawingIssueId THEN 1 ELSE 0 END AS IsLatest
FROM xiq.DrawingIssues di
JOIN xiq.Drawings  dw  ON dw.DrawingId = di.DrawingId
JOIN xiq.Pages     pg  ON pg.PageId = di.PageId
JOIN xiq.Documents doc ON doc.DocumentId = pg.DocumentId;
GO

/* Gaps in sheet numbers per project / discipline / zone / series */
CREATE VIEW xiq.vSheetGaps AS
WITH s AS (
    SELECT DISTINCT i.ProjectCode, i.DisciplineCode, i.ZoneCode, i.SeriesCode, i.SheetSeq
    FROM xiq.PageDrawingInfo i
    JOIN xiq.Pages p ON p.PageId = i.PageId
    WHERE i.SheetSeq IS NOT NULL AND p.Status = N'Verified'
), n AS (
    SELECT s.*, LEAD(s.SheetSeq) OVER (PARTITION BY ProjectCode, DisciplineCode, ZoneCode, SeriesCode ORDER BY SheetSeq) AS NextSeq
    FROM s
)
SELECT ProjectCode, DisciplineCode, ZoneCode, SeriesCode,
       SheetSeq + 1 AS MissingFrom, NextSeq - 1 AS MissingTo
FROM n
WHERE NextSeq IS NOT NULL AND NextSeq - SheetSeq > 1;
GO

/* ---------------------------------------------------------------------
   8. Local register. A page is in the register while it is verified.
      Every revision received is kept as its own issue and nothing is sent
      outside this database. When two different files carry the same
      revision, the one accepted last is the latest; the other stays in the
      history marked as an earlier copy (IsConflict = 1). Every acceptance is
      also kept for good in xiq.DrawingVersions.
   --------------------------------------------------------------------- */

/* Recalculate the register row of one drawing from its issues (display only) */
CREATE PROCEDURE xiq.usp_RefreshDrawing
    @DrawingId int
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM xiq.DrawingIssues WHERE DrawingId = @DrawingId)
    BEGIN
        DELETE xiq.Drawings WHERE DrawingId = @DrawingId;
        RETURN;
    END

    /* the same revision from several files: the one accepted last counts, the others are marked replaced */
    UPDATE di SET IsConflict = CASE WHEN EXISTS (
        SELECT 1 FROM xiq.DrawingIssues o
        WHERE o.DrawingId = di.DrawingId AND ISNULL(o.Revision, N'') = ISNULL(di.Revision, N'')
          AND (o.ReceivedAtUtc > di.ReceivedAtUtc OR (o.ReceivedAtUtc = di.ReceivedAtUtc AND o.DrawingIssueId > di.DrawingIssueId)))
        THEN 1 ELSE 0 END
    FROM xiq.DrawingIssues di
    WHERE di.DrawingId = @DrawingId;

    DECLARE @LatestId int = (SELECT TOP 1 DrawingIssueId FROM xiq.DrawingIssues
                             WHERE DrawingId = @DrawingId
                             ORDER BY ISNULL(RevRank, -1) DESC, IsConflict ASC, ReceivedAtUtc DESC, DrawingIssueId DESC);

    UPDATE dw SET
        LatestIssueId   = @LatestId,
        LatestRevision  = di.Revision,
        LatestStage     = di.StageCode,
        Title           = di.Title,
        ProjectNumber   = COALESCE(p.ProjectNumber, dw.ProjectNumber),
        DisciplineCode  = COALESCE(i.DisciplineCode, dw.DisciplineCode),
        ZoneCode        = COALESCE(i.ZoneCode, dw.ZoneCode),
        SheetTypeCode   = COALESCE(i.SheetTypeCode, dw.SheetTypeCode),
        LevelsJson      = COALESCE(i.LevelsJson, dw.LevelsJson),
        IssueCount      = (SELECT COUNT(*) FROM xiq.DrawingIssues WHERE DrawingId = @DrawingId),
        LastIssuedUtc   = (SELECT MAX(ReceivedAtUtc) FROM xiq.DrawingIssues WHERE DrawingId = @DrawingId)
    FROM xiq.Drawings dw
    JOIN xiq.DrawingIssues di ON di.DrawingIssueId = @LatestId
    JOIN xiq.Pages p ON p.PageId = di.PageId
    LEFT JOIN xiq.PageDrawingInfo i ON i.PageId = di.PageId
    WHERE dw.DrawingId = @DrawingId;
END
GO

/* Take a page out of the register (when it is reopened for edits). Its accepted version is kept, marked withdrawn. */
CREATE PROCEDURE xiq.usp_RemoveFromRegister
    @PageId int,
    @User   nvarchar(10) = N'JR'
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    UPDATE xiq.DrawingVersions SET WithdrawnAtUtc = SYSUTCDATETIME() WHERE PageId = @PageId AND WithdrawnAtUtc IS NULL;
    DECLARE @DrawingId int = (SELECT DrawingId FROM xiq.DrawingIssues WHERE PageId = @PageId);
    IF @DrawingId IS NULL RETURN;

    BEGIN TRAN;
    DELETE xiq.DrawingIssues WHERE PageId = @PageId;
    EXEC xiq.usp_RefreshDrawing @DrawingId;
    INSERT xiq.AuditLog (UserInitials, Action, Entity, EntityId) VALUES (@User, N'RemoveFromRegister', N'Page', @PageId);
    COMMIT;
END
GO

/* Add a version for an accepted page, unless its current version already holds the same content */
CREATE PROCEDURE xiq.usp_AddVersion
    @PageId     int,
    @User       nvarchar(10) = N'JR',
    @AcceptedAt datetime2 = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Dwg nvarchar(400), @Rev nvarchar(100), @Title nvarchar(max), @RevRank int, @Stage nvarchar(20), @IssueDate date;
    SELECT @Dwg = NULLIF(LTRIM(RTRIM(p.DrawingNumber)), N''), @Rev = p.Revision, @Title = p.Title, @RevRank = i.RevRank, @Stage = i.StageCode
    FROM xiq.Pages p LEFT JOIN xiq.PageDrawingInfo i ON i.PageId = p.PageId
    WHERE p.PageId = @PageId;
    IF @Dwg IS NULL RETURN;
    SELECT TOP 1 @IssueDate = DateIso FROM xiq.PageRevisions WHERE PageId = @PageId AND IsLatest = 1;

    DECLARE @F nvarchar(max) = (SELECT FieldName, Value, ValuesJson, OriginalValue, Source, Confidence, PatternOk, X0, Y0, X1, Y1, CorrectedBy
                                FROM xiq.PageFields WHERE PageId = @PageId ORDER BY FieldName FOR JSON PATH, INCLUDE_NULL_VALUES);
    DECLARE @R nvarchar(max) = (SELECT Seq, RevCode, Description, DatePrinted, DateIso, ByText, IsLatest, RevRank
                                FROM xiq.PageRevisions WHERE PageId = @PageId ORDER BY Seq FOR JSON PATH, INCLUDE_NULL_VALUES);
    DECLARE @T nvarchar(max) = (SELECT FullText FROM xiq.PageText WHERE PageId = @PageId);
    DECLARE @HF nvarchar(max) = (SELECT FieldName, Value, ValuesJson FROM xiq.PageFields WHERE PageId = @PageId ORDER BY FieldName FOR JSON PATH);
    DECLARE @HR nvarchar(max) = (SELECT Seq, RevCode, Description, DatePrinted, ByText FROM xiq.PageRevisions WHERE PageId = @PageId ORDER BY Seq FOR JSON PATH);
    DECLARE @H char(64) = CONVERT(char(64), HASHBYTES('SHA2_256', CONCAT(@Dwg, N'|', @Rev, N'|', @HF, N'|', @HR, N'|', @T)), 2);

    /* saved again while still accepted (every save of an accepted page passes here): nothing new */
    DECLARE @Cur int = (SELECT TOP 1 VersionId FROM xiq.DrawingVersions WHERE PageId = @PageId AND WithdrawnAtUtc IS NULL ORDER BY VersionId DESC);
    IF @Cur IS NOT NULL AND EXISTS (SELECT 1 FROM xiq.DrawingVersions WHERE VersionId = @Cur AND ContentHash = @H) RETURN;
    /* accepted with other content (or another number) without being reopened first: the older version is withdrawn */
    IF @Cur IS NOT NULL UPDATE xiq.DrawingVersions SET WithdrawnAtUtc = SYSUTCDATETIME() WHERE PageId = @PageId AND WithdrawnAtUtc IS NULL;

    DECLARE @Copy int = 1 + ISNULL((SELECT MAX(CopyNo) FROM xiq.DrawingVersions WITH (UPDLOCK, HOLDLOCK)
                                    WHERE DrawingNumber = @Dwg AND ISNULL(Revision, N'') = ISNULL(@Rev, N'')), 0);
    /* identical: an earlier copy of the same revision with the same content (also one withdrawn since) */
    DECLARE @Ident int = (SELECT TOP 1 VersionId FROM xiq.DrawingVersions
                          WHERE DrawingNumber = @Dwg AND ISNULL(Revision, N'') = ISNULL(@Rev, N'') AND ContentHash = @H
                          ORDER BY CASE WHEN WithdrawnAtUtc IS NULL THEN 0 ELSE 1 END, AcceptedAtUtc DESC, VersionId DESC);
    /* compared with: the newest copy of the same revision (also one withdrawn since), else the newest version of an earlier revision */
    DECLARE @Prev int = (SELECT TOP 1 VersionId FROM xiq.DrawingVersions
                         WHERE DrawingNumber = @Dwg AND ISNULL(Revision, N'') = ISNULL(@Rev, N'')
                         ORDER BY AcceptedAtUtc DESC, VersionId DESC);
    IF @Prev IS NULL SET @Prev = (SELECT TOP 1 VersionId FROM xiq.DrawingVersions
                                  WHERE DrawingNumber = @Dwg AND WithdrawnAtUtc IS NULL AND (@RevRank IS NULL OR RevRank IS NULL OR RevRank < @RevRank)
                                  ORDER BY ISNULL(RevRank, -1) DESC, AcceptedAtUtc DESC, VersionId DESC);

    INSERT xiq.DrawingVersions (DrawingNumber, Revision, RevRank, CopyNo, StageCode, Title, IssueDate,
        PageId, PageKey, PageNo, DocumentId, FileName, RelativePath, StoragePath, Sha256, BatchKey, TemplateKey, WidthMm, HeightMm,
        FieldsJson, RevisionsJson, FullText, WordsJson, ContentHash, IdenticalToId, PrevVersionId, ChangeJson, AcceptedBy, AcceptedAtUtc)
    SELECT @Dwg, @Rev, @RevRank, @Copy, @Stage, @Title, @IssueDate,
        p.PageId, p.PageKey, p.PageNo, d.DocumentId, d.FileName, d.RelativePath, d.StoragePath, d.Sha256, b.BatchKey, p.TemplateKey, p.WidthMm, p.HeightMm,
        @F, @R, @T, r.WordsJson, @H, @Ident, @Prev,
        CASE WHEN @Ident IS NOT NULL AND @Ident = @Prev THEN N'{"identical":true,"summary":"Identical"}' END,
        @User, ISNULL(@AcceptedAt, SYSUTCDATETIME())
    FROM xiq.Pages p
    JOIN xiq.Documents d ON d.DocumentId = p.DocumentId
    JOIN xiq.Batches   b ON b.BatchId = d.BatchId
    LEFT JOIN xiq.PageRaw r ON r.PageId = p.PageId
    WHERE p.PageId = @PageId;

    INSERT xiq.AuditLog (UserInitials, Action, Entity, EntityId, AfterJson)
    VALUES (@User, N'AddVersion', N'Page', @PageId, CONCAT(@Dwg, N' ', ISNULL(@Rev, N'-'), N'.', @Copy, CASE WHEN @Ident IS NOT NULL THEN N' (identical)' END));
END
GO

/* Save a verified page to the register (again, if its values changed) and keep it as a version.
   Earlier accepted copies, of this file or any other, are never removed. */
CREATE PROCEDURE xiq.usp_SaveToRegister
    @PageId int,
    @User   nvarchar(10) = N'JR'
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Dwg nvarchar(400), @Rev nvarchar(100), @Title nvarchar(max), @Proj nvarchar(50), @Status nvarchar(20),
            @RevRank int, @Stage nvarchar(20), @Disc nvarchar(10), @Zone nvarchar(20),
            @SheetType nvarchar(20), @Levels nvarchar(400), @IssueDate date, @Sha char(64);

    SELECT @Dwg = NULLIF(LTRIM(RTRIM(p.DrawingNumber)), N''), @Rev = p.Revision, @Title = p.Title, @Proj = p.ProjectNumber,
           @Status = p.Status, @RevRank = i.RevRank, @Stage = i.StageCode, @Disc = i.DisciplineCode, @Zone = i.ZoneCode,
           @SheetType = i.SheetTypeCode, @Levels = i.LevelsJson, @Sha = d.Sha256
    FROM xiq.Pages p
    JOIN xiq.Documents d ON d.DocumentId = p.DocumentId
    LEFT JOIN xiq.PageDrawingInfo i ON i.PageId = p.PageId
    WHERE p.PageId = @PageId;

    IF @Dwg IS NULL
        THROW 50001, 'Page has no drawing number, so it cannot be saved to the register.', 1;
    IF @Status <> N'Verified'
        THROW 50002, 'Only verified pages can be saved to the register.', 1;

    SELECT TOP 1 @IssueDate = DateIso FROM xiq.PageRevisions WHERE PageId = @PageId AND IsLatest = 1;

    BEGIN TRAN;

    /* the page may already be in the register under an older drawing number */
    /* saving again keeps the time it was first accepted, so the newest accepted file stays the newest */
    DECLARE @OldDrawingId int, @Received datetime2;
    SELECT @OldDrawingId = DrawingId, @Received = ReceivedAtUtc FROM xiq.DrawingIssues WHERE PageId = @PageId;
    DELETE xiq.DrawingIssues WHERE PageId = @PageId;

    DECLARE @DrawingId int = (SELECT DrawingId FROM xiq.Drawings WITH (UPDLOCK, HOLDLOCK) WHERE DrawingNumber = @Dwg);
    IF @DrawingId IS NULL
    BEGIN
        INSERT xiq.Drawings (DrawingNumber, ProjectNumber, DisciplineCode, ZoneCode, SheetTypeCode, LevelsJson, Title)
        VALUES (@Dwg, @Proj, @Disc, @Zone, @SheetType, @Levels, @Title);
        SET @DrawingId = SCOPE_IDENTITY();
    END

    /* same number and revision already accepted: kept as another copy (a new version) */
    DECLARE @Copy bit = CASE WHEN EXISTS (
        SELECT 1 FROM xiq.DrawingIssues di WHERE di.DrawingId = @DrawingId AND ISNULL(di.Revision, N'') = ISNULL(@Rev, N''))
        THEN 1 ELSE 0 END;

    INSERT xiq.DrawingIssues (DrawingId, PageId, Revision, RevRank, StageCode, Title, IssueDate, IsConflict, ReceivedAtUtc)
    VALUES (@DrawingId, @PageId, @Rev, @RevRank, @Stage, @Title, @IssueDate, 0, ISNULL(@Received, SYSUTCDATETIME()));

    EXEC xiq.usp_AddVersion @PageId = @PageId, @User = @User;

    EXEC xiq.usp_RefreshDrawing @DrawingId;
    IF @OldDrawingId IS NOT NULL AND @OldDrawingId <> @DrawingId EXEC xiq.usp_RefreshDrawing @OldDrawingId;

    IF @Received IS NULL
        INSERT xiq.AuditLog (UserInitials, Action, Entity, EntityId, AfterJson)
        VALUES (@User, N'SaveToRegister', N'Page', @PageId,
                CONCAT(N'{"drawing":"', STRING_ESCAPE(@Dwg, 'json'), N'","revision":"', STRING_ESCAPE(ISNULL(@Rev, N''), 'json'),
                       N'","anotherCopy":', CASE WHEN @Copy = 1 THEN N'true' ELSE N'false' END, N'}'));

    COMMIT;

    /* nothing is deleted any more; the empty list keeps the caller's contract (stored PDFs to delete) */
    SELECT CAST(NULL AS nvarchar(800)) AS StoragePath WHERE 1 = 0;
END
GO

/* ---------------------------------------------------------------------
   9. Optional: full-text search (only if Full-Text Search is installed)
   --------------------------------------------------------------------- */
IF FULLTEXTSERVICEPROPERTY('IsFullTextInstalled') = 1
BEGIN
    DECLARE @pk sysname = (SELECT name FROM sys.indexes WHERE object_id = OBJECT_ID(N'xiq.PageText') AND is_primary_key = 1);
    EXEC (N'CREATE FULLTEXT CATALOG xiqText AS DEFAULT;');
    DECLARE @sql nvarchar(400) = N'CREATE FULLTEXT INDEX ON xiq.PageText (FullText, NormText) KEY INDEX ' + QUOTENAME(@pk) + N' WITH CHANGE_TRACKING AUTO;';
    EXEC (@sql);
END
GO

PRINT 'ExtractIQ database ready.';
