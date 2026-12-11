using Dapper;
using ExtractIQ.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace ExtractIQ.Web.Api;

/// <summary>
/// PDF files: upload and download. The same file sent twice in one drop is skipped; sent again in a later batch it replaces the earlier copy (SHA-256).
/// The PDF itself is stored only when Storage:SavePdfs is true; otherwise the file name and path are kept.
/// </summary>
public static class DocumentsApi
{
    public static void MapDocumentsApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/documents");

        api.MapPost("/", async ([FromForm] IFormFile file, [FromForm] string batchKey, [FromForm] string? path, [FromForm] long? lastModified,
            Db db, StorageService st, ILogger<StorageService> log, CancellationToken ct) =>
        {
            if (file is null || file.Length == 0) return Results.BadRequest(new { error = "No file was sent." });
            var batch = J.Cut(string.IsNullOrWhiteSpace(batchKey) ? "B-unknown" : batchKey.Trim(), 40)!;

            string? tmp = null; string sha; long size;
            if (st.SavePdfs) (tmp, sha, size) = await st.SaveTempAsync(file, ct);
            else (sha, size) = await st.HashAsync(file, ct);
            try
            {
                await using var c = await db.OpenAsync(ct);
                var existing = await c.QueryFirstOrDefaultAsync<DocRow>(
                    "SELECT d.DocumentId, d.StoragePath, d.FileName, b.BatchKey FROM xiq.Documents d JOIN xiq.Batches b ON b.BatchId = d.BatchId WHERE d.Sha256 = @Sha;", new { Sha = sha });

                int? replacedId = null; string? replacedBatch = null, replacedFile = null;
                if (existing is not null)
                {
                    // the same file twice in one drop: keep the first
                    if (string.Equals(existing.BatchKey, batch, StringComparison.OrdinalIgnoreCase))
                    {
                        if (tmp is not null) StorageService.Discard(tmp);
                        return Results.Ok(new { documentId = existing.DocumentId, sha256 = sha, duplicate = true, existingFile = existing.FileName });
                    }

                    // uploaded again in a later batch: the new upload replaces the stored copy, its pages and its register entries
                    WorkspaceApi.Removed removed;
                    await using (var tx = (SqlTransaction)await c.BeginTransactionAsync(ct))
                    {
                        removed = await WorkspaceApi.RemoveAsync(c, tx, null, existing.DocumentId, deleteBatches: false);
                        await tx.CommitAsync(ct);
                    }
                    WorkspaceApi.DeleteFiles(st, removed.StoragePaths, log);
                    replacedId = existing.DocumentId; replacedBatch = existing.BatchKey; replacedFile = existing.FileName;
                }

                var rel = tmp is not null ? st.Keep(tmp, batch, sha) : "";   // empty = the PDF is not stored
                DateTime? lm = lastModified is > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(lastModified.Value).UtcDateTime : null;
                var id = await c.ExecuteScalarAsync<int>(@"
SET XACT_ABORT ON;
BEGIN TRAN;
-- uploads run in parallel: lock the key so two files of one batch cannot both try to create the batch
IF NOT EXISTS (SELECT 1 FROM xiq.Batches WITH (UPDLOCK, HOLDLOCK) WHERE BatchKey = @Batch)
    INSERT xiq.Batches (BatchKey, Name, Status) VALUES (@Batch, @Batch, N'Reading');
INSERT xiq.Documents (BatchId, FileName, RelativePath, StoragePath, Sha256, FileSizeBytes, LastModifiedUtc, PageCount)
VALUES ((SELECT BatchId FROM xiq.Batches WHERE BatchKey = @Batch), @FileName, @Path, @Storage, @Sha, @Size, @Lm, 0);
DECLARE @Id int = SCOPE_IDENTITY();
INSERT xiq.AuditLog (Action, Entity, EntityId, AfterJson) VALUES (N'Upload', N'Document', @Id, @FileName);
COMMIT;
SELECT @Id;", new
                {
                    Batch = batch,
                    FileName = J.Cut(file.FileName, 400),
                    Path = J.Cut(path, 800),
                    Storage = rel,
                    Sha = sha,
                    Size = size,
                    Lm = lm
                });
                return Results.Ok(new { documentId = id, sha256 = sha, duplicate = false, replaced = replacedId is not null, replacedDocumentId = replacedId, replacedBatch, replacedFile });
            }
            catch
            {
                if (tmp is not null) StorageService.Discard(tmp);
                throw;
            }
        }).DisableAntiforgery();

        api.MapGet("/{id:int}/pdf", async (int id, Db db, StorageService st) =>
        {
            await using var c = await db.OpenAsync();
            var r = await c.QueryFirstOrDefaultAsync<DocRow>(
                "SELECT DocumentId, StoragePath, FileName FROM xiq.Documents WHERE DocumentId = @Id;", new { Id = id });
            if (r is null) return Results.NotFound();
            if (string.IsNullOrEmpty(r.StoragePath)) return Results.NotFound(new { error = "PDFs are not stored (Storage:SavePdfs is off). The register keeps the path of the original file." });
            var full = st.FullPath(r.StoragePath);
            if (!File.Exists(full)) return Results.NotFound(new { error = "The stored PDF is missing from the storage folder.", path = full });
            return Results.File(full, "application/pdf", enableRangeProcessing: true);
        });
    }

    private sealed class DocRow
    {
        public int DocumentId { get; set; }
        public string StoragePath { get; set; } = "";
        public string FileName { get; set; } = "";
        public string BatchKey { get; set; } = "";
    }
}
