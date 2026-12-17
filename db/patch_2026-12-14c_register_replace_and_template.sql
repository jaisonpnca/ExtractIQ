/* Run once in SSMS on the existing ExtractIQ database (do NOT re-run ExtractIQ_Database.sql: that deletes the database).
   Safe to run again. Run patch_2026-12-14b_read_committed_snapshot.sql first if you have not.

   Register decisions of 14 Dec 2026:
   1. The same PDF uploaded again keeps its register entries until the new copy's sheets are accepted.
      Documents get ReplacedUtc; the one-row-per-file rule (UX_Documents_Sha) now applies to current copies only.
   2. A different file with the same drawing number and revision: the file accepted last becomes the latest,
      the earlier one stays in the history marked as replaced (DrawingIssues.IsConflict = 1).
   3. The register view shows the template the latest sheet was read with (TemplateName; empty when none). */
USE ExtractIQ;
GO
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF COL_LENGTH(N'xiq.Documents', N'ReplacedUtc') IS NULL
    ALTER TABLE xiq.Documents ADD ReplacedUtc datetime2 NULL;
GO
IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = N'UX_Documents_Sha' AND parent_object_id = OBJECT_ID(N'xiq.Documents'))
    ALTER TABLE xiq.Documents DROP CONSTRAINT UX_Documents_Sha;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_Documents_Sha' AND object_id = OBJECT_ID(N'xiq.Documents'))
    CREATE UNIQUE INDEX UX_Documents_Sha ON xiq.Documents(Sha256) WHERE ReplacedUtc IS NULL;
GO

UPDATE xiq.CheckCodes
SET ShortNote = N'Same number and revision already in the register from a different file (accepting makes this file the latest)'
WHERE Code = N'SAME_REV_CHANGED';
GO

CREATE OR ALTER PROCEDURE xiq.usp_RefreshDrawing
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

CREATE OR ALTER PROCEDURE xiq.usp_SaveToRegister
    @PageId int,
    @User   nvarchar(10) = N'JR'
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Dwg nvarchar(400), @Rev nvarchar(100), @Title nvarchar(max), @Proj nvarchar(50), @Status nvarchar(20),
            @RevRank int, @Stage nvarchar(20), @Disc nvarchar(10), @Zone nvarchar(20),
            @SheetType nvarchar(20), @Levels nvarchar(400), @IssueDate date, @Sha char(64), @DocId int, @PageNo int;

    SELECT @Dwg = NULLIF(LTRIM(RTRIM(p.DrawingNumber)), N''), @Rev = p.Revision, @Title = p.Title, @Proj = p.ProjectNumber,
           @Status = p.Status, @RevRank = i.RevRank, @Stage = i.StageCode, @Disc = i.DisciplineCode, @Zone = i.ZoneCode,
           @SheetType = i.SheetTypeCode, @Levels = i.LevelsJson, @Sha = d.Sha256, @DocId = p.DocumentId, @PageNo = p.PageNo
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

    /* same number and revision already saved from a different file */
    DECLARE @Conflict bit = CASE WHEN EXISTS (
        SELECT 1 FROM xiq.DrawingIssues di
        JOIN xiq.Pages p2     ON p2.PageId = di.PageId
        JOIN xiq.Documents d2 ON d2.DocumentId = p2.DocumentId
        WHERE di.DrawingId = @DrawingId AND ISNULL(di.Revision, N'') = ISNULL(@Rev, N'') AND d2.Sha256 <> @Sha AND di.IsConflict = 0)
        THEN 1 ELSE 0 END;

    INSERT xiq.DrawingIssues (DrawingId, PageId, Revision, RevRank, StageCode, Title, IssueDate, IsConflict, ReceivedAtUtc)
    VALUES (@DrawingId, @PageId, @Rev, @RevRank, @Stage, @Title, @IssueDate, 0, ISNULL(@Received, SYSUTCDATETIME()));

    /* the same file was uploaded again: its earlier copy kept this sheet in the register until now. Accepting the new
       copy's sheet replaces it: the earlier sheet, and the earlier document once it has no sheets left, are deleted. */
    DECLARE @Old TABLE (PageId int PRIMARY KEY, DocumentId int, DrawingId int NULL);
    INSERT @Old (PageId, DocumentId, DrawingId)
    SELECT p2.PageId, p2.DocumentId, di.DrawingId
    FROM xiq.Pages p2
    JOIN xiq.Documents d2 ON d2.DocumentId = p2.DocumentId
    LEFT JOIN xiq.DrawingIssues di ON di.PageId = p2.PageId
    WHERE d2.Sha256 = @Sha AND d2.ReplacedUtc IS NOT NULL AND d2.DocumentId <> @DocId AND p2.PageNo = @PageNo;
    DELETE di FROM xiq.DrawingIssues di JOIN @Old o ON o.PageId = di.PageId;
    DELETE p  FROM xiq.Pages p JOIN @Old o ON o.PageId = p.PageId;

    EXEC xiq.usp_RefreshDrawing @DrawingId;
    IF @OldDrawingId IS NOT NULL AND @OldDrawingId <> @DrawingId EXEC xiq.usp_RefreshDrawing @OldDrawingId;
    DECLARE @Rd int = (SELECT MIN(DrawingId) FROM @Old WHERE DrawingId <> @DrawingId AND DrawingId <> ISNULL(@OldDrawingId, -1));
    WHILE @Rd IS NOT NULL
    BEGIN
        EXEC xiq.usp_RefreshDrawing @Rd;
        SET @Rd = (SELECT MIN(DrawingId) FROM @Old WHERE DrawingId > @Rd AND DrawingId <> @DrawingId AND DrawingId <> ISNULL(@OldDrawingId, -1));
    END

    DECLARE @Gone TABLE (StoragePath nvarchar(800));
    DELETE d OUTPUT deleted.StoragePath INTO @Gone
    FROM xiq.Documents d
    WHERE d.DocumentId IN (SELECT DocumentId FROM @Old) AND NOT EXISTS (SELECT 1 FROM xiq.Pages p WHERE p.DocumentId = d.DocumentId);

    INSERT xiq.AuditLog (UserInitials, Action, Entity, EntityId, AfterJson)
    VALUES (@User, N'SaveToRegister', N'Page', @PageId,
            CONCAT(N'{"drawing":"', STRING_ESCAPE(@Dwg, 'json'), N'","revision":"', STRING_ESCAPE(ISNULL(@Rev, N''), 'json'),
                   N'","replacesFile":', CASE WHEN @Conflict = 1 THEN N'true' ELSE N'false' END, N'}'));

    COMMIT;

    /* stored PDFs of replaced copies that were deleted: the app removes the files after its commit */
    SELECT StoragePath FROM @Gone WHERE StoragePath <> N'';
END
GO

CREATE OR ALTER VIEW xiq.vRegister AS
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

/* apply the new latest-revision rule to the drawings already in the register */
DECLARE @Id int = (SELECT MIN(DrawingId) FROM xiq.Drawings);
WHILE @Id IS NOT NULL
BEGIN
    EXEC xiq.usp_RefreshDrawing @Id;
    SET @Id = (SELECT MIN(DrawingId) FROM xiq.Drawings WHERE DrawingId > @Id);
END
GO

PRINT 'Register patch of 14 Dec 2026 applied.';
GO
