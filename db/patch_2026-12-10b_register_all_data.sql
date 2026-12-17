/* Run once in SSMS on the existing ExtractIQ database (do NOT re-run ExtractIQ_Database.sql: that deletes the database).
   1. Pages.WorkspaceClearedUtc: lets "Clear workspace" hide pages that are in the register instead of deleting them.
   2. xiq.vRegister: adds the batch, the upload time, the sheet (page) number and the path of the PDF.
   This script includes the change of patch_2026-12-10_register_recent.sql, so that one does not need to be run as well. */
USE ExtractIQ;
GO
IF COL_LENGTH('xiq.Pages', 'WorkspaceClearedUtc') IS NULL
    ALTER TABLE xiq.Pages ADD WorkspaceClearedUtc datetime2 NULL;
GO
ALTER VIEW xiq.vRegister AS
SELECT dw.DrawingId, dw.DrawingNumber, dw.ProjectNumber, dw.DisciplineCode, ds.Name AS Discipline,
       dw.ZoneCode, dw.SheetTypeCode, dw.LevelsJson, dw.Title, dw.LatestRevision, dw.LatestStage,
       di.IssueDate, dw.IssueCount, dw.LastIssuedUtc, di.PageId AS LatestPageId, pg.PageKey AS LatestPageKey, doc.FileName,
       doc.UploadedAtUtc, bt.BatchKey, pg.PageNo, doc.RelativePath,
       r.R1, r.R2, r.R3, r.R4, r.R5, r.R6, r.R7, r.R8, r.R9, r.R10, r.R11, r.R12, r.R13, r.R14, r.R15
FROM xiq.Drawings dw
LEFT JOIN xiq.Disciplines   ds  ON ds.Code = dw.DisciplineCode
LEFT JOIN xiq.DrawingIssues di  ON di.DrawingIssueId = dw.LatestIssueId
LEFT JOIN xiq.Pages         pg  ON pg.PageId = di.PageId
LEFT JOIN xiq.Documents     doc ON doc.DocumentId = pg.DocumentId
LEFT JOIN xiq.Batches       bt  ON bt.BatchId = doc.BatchId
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
