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
            string? kept = null;   // the stored copy made by this upload, removed again if the upload fails
            var reused = false;    // the same file is already stored (kept by an accepted version or another copy): shared, never removed here
            try
            {
                DateTime? lm = lastModified is > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(lastModified.Value).UtcDateTime : null;
                await using var c = await db.OpenAsync(ct);

                // look up, replace and insert in ONE transaction, locked on the file's SHA-256: uploads run in parallel, and the same
                // file can be sent twice at once (twice in one drop, or two drops overlapping). Without the lock both see "not there yet"
                // and the second insert breaks UX_Documents_Sha.
                var res = await Db.RetryDeadlockAsync(async () =>
                {
                    await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
                    await c.ExecuteAsync("EXEC sp_getapplock @Resource = @R, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 120000;",
                        new { R = "xiq.sha." + sha }, tx);
                    var existing = await c.QueryFirstOrDefaultAsync<DocRow>(
                        "SELECT d.DocumentId, d.StoragePath, d.FileName, b.BatchKey FROM xiq.Documents d JOIN xiq.Batches b ON b.BatchId = d.BatchId WHERE d.Sha256 = @Sha AND d.ReplacedUtc IS NULL;",
                        new { Sha = sha }, tx);

                    // the same file twice in one drop: keep the first
                    if (existing is not null && string.Equals(existing.BatchKey, batch, StringComparison.OrdinalIgnoreCase))
                    {
                        await tx.CommitAsync(ct);
                        return new UploadResult(existing.DocumentId, true, existing, null);
                    }

                    // uploaded again in a later batch: the new upload replaces the earlier copy. Its sheets that are not in the register go now;
                    // accepted sheets stay for good (accepting the new copy's sheet adds another version).
                    WorkspaceApi.Removed? removed = existing is null ? null : await WorkspaceApi.ReplaceAsync(c, tx, existing.DocumentId);

                    if (kept is null && tmp is not null)
                    {
                        var stored = await c.QueryFirstOrDefaultAsync<string?>(@"
SELECT TOP 1 StoragePath FROM (SELECT StoragePath FROM xiq.Documents WHERE Sha256 = @Sha
                               UNION ALL SELECT StoragePath FROM xiq.DrawingVersions WHERE Sha256 = @Sha) s
WHERE ISNULL(StoragePath, N'') <> N'';", new { Sha = sha }, tx);
                        if (stored is not null && File.Exists(st.FullPath(stored))) { kept = stored; reused = true; }   // the same bytes are stored once
                    }
                    kept ??= tmp is not null ? st.Keep(tmp, batch, sha) : "";   // empty = the PDF is not stored
                    var id = await c.ExecuteScalarAsync<int>(@"
-- lock the key so two files of one batch cannot both try to create the batch
IF NOT EXISTS (SELECT 1 FROM xiq.Batches WITH (UPDLOCK, HOLDLOCK) WHERE BatchKey = @Batch)
    INSERT xiq.Batches (BatchKey, Name, Status) VALUES (@Batch, @Batch, N'Reading');
INSERT xiq.Documents (BatchId, FileName, RelativePath, StoragePath, Sha256, FileSizeBytes, LastModifiedUtc, PageCount)
VALUES ((SELECT BatchId FROM xiq.Batches WHERE BatchKey = @Batch), @FileName, @Path, @Storage, @Sha, @Size, @Lm, 0);
DECLARE @Id int = SCOPE_IDENTITY();
INSERT xiq.AuditLog (Action, Entity, EntityId, AfterJson) VALUES (N'Upload', N'Document', @Id, @FileName);
SELECT @Id;", new
                    {
                        Batch = batch,
                        FileName = J.Cut(file.FileName, 400),
                        Path = J.Cut(path, 800),
                        Storage = kept,
                        Sha = sha,
                        Size = size,
                        Lm = lm
                    }, tx);
                    await tx.CommitAsync(ct);
                    return new UploadResult(id, false, existing, removed);
                }, ct);

                if (reused && tmp is not null) StorageService.Discard(tmp);
                if (res.Duplicate)
                {
                    if (tmp is not null) StorageService.Discard(tmp);
                    return Results.Ok(new { documentId = res.Id, sha256 = sha, duplicate = true, existingFile = res.Existing!.FileName });
                }
                // the replaced copy's file, after the commit. Never the file just kept (another batch folder, so another path).
                if (res.Removed is not null) WorkspaceApi.DeleteFiles(st, res.Removed.StoragePaths.Where(p => !string.Equals(p, kept, StringComparison.OrdinalIgnoreCase)), log);
                var ex = res.Existing;
                return Results.Ok(new { documentId = res.Id, sha256 = sha, duplicate = false, replaced = ex is not null, replacedDocumentId = ex?.DocumentId, replacedBatch = ex?.BatchKey, replacedFile = ex?.FileName });
            }
            catch
            {
                if (tmp is not null) StorageService.Discard(tmp);
                if (!reused && !string.IsNullOrEmpty(kept)) WorkspaceApi.DeleteFiles(st, [kept], log);   // the row was rolled back, so the copy has no owner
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

    private sealed record UploadResult(int Id, bool Duplicate, DocRow? Existing, WorkspaceApi.Removed? Removed);

    private sealed class DocRow
    {
        public int DocumentId { get; set; }
        public string StoragePath { get; set; } = "";
        public string FileName { get; set; } = "";
        public string BatchKey { get; set; } = "";
    }
}
