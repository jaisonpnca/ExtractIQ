using Dapper;
using ExtractIQ.Web.Infrastructure;
using Microsoft.Data.SqlClient;

namespace ExtractIQ.Web.Api;

/// <summary>
/// Removes uploaded material: a whole batch, every batch, or one document.
/// Used by the workspace Clear button and by re-uploads (an uploaded PDF replaces the stored copy of the same file).
/// Pages, their register entries and the stored PDFs go; templates, drawing rules, fields and settings are kept.
/// There is deliberately no clear button in the Register screen: the register is derived from the pages.
/// </summary>
public static class WorkspaceApi
{
    /// <summary>Batch = the BatchKey to clear (for example "B-0195"); null or empty clears every batch.</summary>
    public sealed record ClearRequest(string? Batch);

    public sealed record Removed(int Pages, int Drawings, List<string> StoragePaths);

    public static void MapWorkspaceApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/workspace");

        api.MapPost("/clear", async (ClearRequest? req, Db db, StorageService st, ILogger<StorageService> log, CancellationToken ct) =>
        {
            var batch = string.IsNullOrWhiteSpace(req?.Batch) ? null : req!.Batch!.Trim();

            Removed removed;
            await using (var c = await db.OpenAsync(ct))
            await using (var tx = (SqlTransaction)await c.BeginTransactionAsync(ct))
            {
                removed = await RemoveAsync(c, tx, batch, null, deleteBatches: true);
                await tx.CommitAsync(ct);
            }

            var files = DeleteFiles(st, removed.StoragePaths, log);
            return Results.Ok(new { scope = batch ?? "all", pages = removed.Pages, drawings = removed.Drawings, files });
        });
    }

    /// <summary>
    /// Removes the documents of a batch (or of every batch), or one document, with their pages and register entries.
    /// Run inside the caller's transaction. Stored files are deleted afterwards with <see cref="DeleteFiles"/>.
    /// </summary>
    public static async Task<Removed> RemoveAsync(SqlConnection c, SqlTransaction tx, string? batch, int? documentId, bool deleteBatches)
    {
        var args = new { Batch = batch, DocId = documentId };
        const string scope = "(@DocId IS NULL OR d.DocumentId = @DocId) AND (@Batch IS NULL OR b.BatchKey = @Batch)";

        var paths = (await c.QueryAsync<string>($@"
SELECT d.StoragePath
FROM xiq.Documents d JOIN xiq.Batches b ON b.BatchId = d.BatchId
WHERE {scope};", args, tx)).ToList();

        var pageCount = await c.ExecuteScalarAsync<int>($@"
SELECT COUNT(*)
FROM xiq.Pages p
JOIN xiq.Documents d ON d.DocumentId = p.DocumentId
JOIN xiq.Batches   b ON b.BatchId = d.BatchId
WHERE {scope};", args, tx);

        // drawings that lose at least one issue
        var drawingIds = (await c.QueryAsync<int>($@"
SELECT DISTINCT di.DrawingId
FROM xiq.DrawingIssues di
JOIN xiq.Pages p ON p.PageId = di.PageId
JOIN xiq.Documents d ON d.DocumentId = p.DocumentId
JOIN xiq.Batches b ON b.BatchId = d.BatchId
WHERE {scope};", args, tx)).ToList();

        // 1. register: the issues of those pages
        await c.ExecuteAsync($@"
DELETE di
FROM xiq.DrawingIssues di
JOIN xiq.Pages p ON p.PageId = di.PageId
JOIN xiq.Documents d ON d.DocumentId = p.DocumentId
JOIN xiq.Batches b ON b.BatchId = d.BatchId
WHERE {scope};", args, tx);

        // 2. drawings left without any issue go; the others are recalculated from the issues that remain
        var removedDrawings = 0;
        foreach (var id in drawingIds)
        {
            var left = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM xiq.DrawingIssues WHERE DrawingId = @Id;", new { Id = id }, tx);
            if (left == 0)
            {
                await c.ExecuteAsync("DELETE xiq.Drawings WHERE DrawingId = @Id;", new { Id = id }, tx);
                removedDrawings++;
            }
            else
            {
                await c.ExecuteAsync("EXEC xiq.usp_RefreshDrawing @DrawingId = @Id;", new { Id = id }, tx);
            }
        }

        // 3. pages (text, raw items, fields, revisions, drawing info and flags go with them), then documents
        await c.ExecuteAsync($@"
DELETE p
FROM xiq.Pages p
JOIN xiq.Documents d ON d.DocumentId = p.DocumentId
JOIN xiq.Batches b ON b.BatchId = d.BatchId
WHERE {scope};

DELETE d
FROM xiq.Documents d
JOIN xiq.Batches b ON b.BatchId = d.BatchId
WHERE {scope};", args, tx);

        if (deleteBatches)
            await c.ExecuteAsync("DELETE xiq.Batches WHERE (@Batch IS NULL OR BatchKey = @Batch);", args, tx);

        if (documentId.HasValue)
            await c.ExecuteAsync("INSERT xiq.AuditLog (Action, Entity, EntityId, AfterJson) VALUES (N'ReplaceDocument', N'Document', @Id, N'replaced by a new upload of the same file');",
                new { Id = documentId.Value }, tx);
        else
            await c.ExecuteAsync("INSERT xiq.AuditLog (Action, Entity, EntityId, AfterJson) VALUES (N'ClearWorkspace', N'Batch', 0, @Scope);",
                new { Scope = batch ?? "ALL" }, tx);

        return new Removed(pageCount, removedDrawings, paths);
    }

    /// <summary>Deletes stored PDFs (never anything outside the storage folder) and removes folders left empty.</summary>
    public static int DeleteFiles(StorageService st, IEnumerable<string> relativePaths, ILogger log)
    {
        var files = 0;
        var root = Path.GetFullPath(st.Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var folders = new HashSet<string>();
        foreach (var rel in relativePaths)
        {
            try
            {
                var full = st.FullPath(rel);
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                if (File.Exists(full)) { File.Delete(full); files++; }
                var dir = Path.GetDirectoryName(full);
                if (dir is not null) folders.Add(dir);
            }
            catch (Exception e) { log.LogWarning(e, "Could not delete stored file {Path}", rel); }
        }
        foreach (var dir in folders)
        {
            try
            {
                if (dir.StartsWith(root, StringComparison.OrdinalIgnoreCase) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir);
            }
            catch { /* an empty folder left behind does no harm */ }
        }
        return files;
    }
}
