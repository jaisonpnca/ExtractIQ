/* Run once in SSMS on the existing ExtractIQ database (do NOT re-run ExtractIQ_Database.sql: that deletes the database).
   Safe to run again. Run the 14 Dec patches first.

   Accepted versions (15 Dec 2026):
   1. Every acceptance of a sheet is kept for good as its own version in xiq.DrawingVersions: a frozen copy of its fields
      (with the values as read), revision table, page text and word positions, and its file. Reopening the page, editing it,
      clearing the workspace or uploading the file again never changes or deletes it. Pages that were never accepted stay
      temporary, as before.
   2. Versions are numbered per drawing number and revision: revision 2 accepted three times is 2.1, 2.2, 2.3. The same file
      accepted again is a new version too, marked identical to the earlier one when nothing in it changed.
   3. Reopening an accepted page marks its version withdrawn (kept); accepting it again makes a new version.
   4. Accepting a new copy of the same file no longer removes the earlier accepted copy from the register.
   5. Same drawing number with a different title, and another copy of a revision already accepted, are Info notes: they
      no longer stop a page from being auto-accepted. Nothing is merged. */
USE ExtractIQ;
GO
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'xiq.DrawingVersions') IS NULL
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
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_DrawingVersions_Number' AND object_id = OBJECT_ID(N'xiq.DrawingVersions'))
    CREATE INDEX IX_DrawingVersions_Number ON xiq.DrawingVersions(DrawingNumber, RevRank, CopyNo);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_DrawingVersions_Page' AND object_id = OBJECT_ID(N'xiq.DrawingVersions'))
    CREATE INDEX IX_DrawingVersions_Page ON xiq.DrawingVersions(PageId) WHERE WithdrawnAtUtc IS NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_DrawingVersions_Storage' AND object_id = OBJECT_ID(N'xiq.DrawingVersions'))
    CREATE INDEX IX_DrawingVersions_Storage ON xiq.DrawingVersions(Sha256) INCLUDE (StoragePath);
GO

UPDATE xiq.CheckCodes SET Severity = N'Info', AttentionRank = 45, ShortNote = N'Same drawing number as another sheet with a different title (kept as it is)'
WHERE Code = N'DUPLICATE';
UPDATE xiq.CheckCodes SET Severity = N'Info', AttentionRank = 35, ShortNote = N'Another copy of a revision already accepted (kept as a new version)'
WHERE Code = N'SAME_REV_CHANGED';
GO

/* Add a version for an accepted page, unless its current version already holds the same content */
CREATE OR ALTER PROCEDURE xiq.usp_AddVersion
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

/* Take a page out of the register (when it is reopened for edits). Its accepted version is kept, marked withdrawn. */
CREATE OR ALTER PROCEDURE xiq.usp_RemoveFromRegister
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

/* Save a verified page to the register (again, if its values changed) and keep it as a version.
   Earlier accepted copies, of this file or any other, are never removed. */
CREATE OR ALTER PROCEDURE xiq.usp_SaveToRegister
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

/* Versions for what is already in the register, oldest first (only once) */
IF NOT EXISTS (SELECT 1 FROM xiq.DrawingVersions)
BEGIN
    DECLARE @P int, @At datetime2;
    DECLARE cur CURSOR LOCAL FAST_FORWARD FOR
        SELECT di.PageId, di.ReceivedAtUtc FROM xiq.DrawingIssues di ORDER BY di.ReceivedAtUtc, di.DrawingIssueId;
    OPEN cur;
    FETCH NEXT FROM cur INTO @P, @At;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        EXEC xiq.usp_AddVersion @PageId = @P, @AcceptedAt = @At;
        FETCH NEXT FROM cur INTO @P, @At;
    END
    CLOSE cur; DEALLOCATE cur;
END
GO

SELECT COUNT(*) AS Versions, SUM(CASE WHEN IdenticalToId IS NOT NULL THEN 1 ELSE 0 END) AS Identical FROM xiq.DrawingVersions;
GO
