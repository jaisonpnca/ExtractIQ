/* ExtractIQ patch, 14 Dec 2026: two indexes on xiq.Documents.
   - IX_Documents_Sha_Replaced: usp_SaveToRegister looks up the replaced copies of a file by Sha256 on every accept;
     the only Sha index (UX_Documents_Sha) covers current copies only, so that lookup scanned the table.
   - IX_Documents_Batch: batch lists, Clear workspace and vRegister join on BatchId.
   Safe to run more than once. Run after patch_2026-12-14c. */
USE ExtractIQ;
GO
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Documents_Sha_Replaced' AND object_id = OBJECT_ID(N'xiq.Documents'))
    CREATE INDEX IX_Documents_Sha_Replaced ON xiq.Documents(Sha256) WHERE ReplacedUtc IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Documents_Batch' AND object_id = OBJECT_ID(N'xiq.Documents'))
    CREATE INDEX IX_Documents_Batch ON xiq.Documents(BatchId);
GO
PRINT 'patch_2026-12-14d_document_indexes applied';
