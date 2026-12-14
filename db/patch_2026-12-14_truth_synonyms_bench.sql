/* Run once in SSMS on the existing ExtractIQ database (do NOT re-run ExtractIQ_Database.sql: that deletes the database).
   Safe to run again: each table is only created, and only seeded, when it is missing.
   1. xiq.CorrectValues: correct values (ground truth) uploaded as a CSV in Settings > Correct values, to measure accuracy.
      Kept by file name and page number, so they still apply after a file is uploaded again.
   2. xiq.SearchSynonyms: search terms and what else they match, edited in Settings > Search synonyms.
   3. xiq.BenchmarkRuns: the measured runs shown in the Overview benchmark (manual, ACC, ExtractIQ). */
USE ExtractIQ;
GO

IF OBJECT_ID(N'xiq.CorrectValues', N'U') IS NULL
BEGIN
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
END
GO

IF OBJECT_ID(N'xiq.SearchSynonyms', N'U') IS NULL
BEGIN
    CREATE TABLE xiq.SearchSynonyms (
        SearchSynonymId int IDENTITY PRIMARY KEY,
        Term            nvarchar(200) NOT NULL,                    -- upper case, e.g. FIRE PUMP ROOM
        Alternatives    nvarchar(800) NOT NULL,                    -- separated by |, e.g. FIRE PUMP|PUMP ROOM|FPR
        SortOrder       int NOT NULL DEFAULT 0,
        CreatedBy       nvarchar(10) NOT NULL DEFAULT 'JR',
        UpdatedAtUtc    datetime2 NOT NULL DEFAULT sysutcdatetime(),
        CONSTRAINT UX_SearchSynonyms_Term UNIQUE (Term)
    );
    INSERT xiq.SearchSynonyms (Term, Alternatives, SortOrder) VALUES
        (N'FIRE PUMP ROOM',  N'FIRE PUMP|PUMP ROOM|FPR', 1),
        (N'ELECTRICAL ROOM', N'ELEC ROOM|LV ROOM',       2),
        (N'TELECOM ROOM',    N'TEL ROOM|ICT ROOM',       3),
        (N'LIFT LOBBY',      N'LIFT LOBBIES',            4);
END
GO

IF OBJECT_ID(N'xiq.BenchmarkRuns', N'U') IS NULL
BEGIN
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
    INSERT xiq.BenchmarkRuns (Method, Pages, Minutes, Note, SortOrder) VALUES
        (N'Typing by hand',         100, 500, N'placeholder', 1),
        (N'ACC drawing extraction', 100,  95, N'placeholder', 2),
        (N'ExtractIQ',              100,  22, N'placeholder', 3);
END
GO

PRINT 'Patch 2026-12-14 (correct values, search synonyms, benchmark runs) applied.';
