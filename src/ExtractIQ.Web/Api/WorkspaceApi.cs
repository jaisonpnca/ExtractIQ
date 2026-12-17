using Dapper;
using ExtractIQ.Web.Infrastructure;
using Microsoft.Data.SqlClient;

namespace ExtractIQ.Web.Api;

/// <summary>
/// Workspace clear and re-upload.
/// Clear workspace: pages that are NOT in the register are deleted. Pages that are in the register (verified and saved) stay in the
/// database with all their data and are only hidden from the workspace (Pages.WorkspaceClearedUtc), so the register is never touched.
/// Re-upload: a PDF uploaded again in a later batch replaces the earlier copy (<see cref="ReplaceAsync"/>). Its accepted sheets stay.
/// Accepted sheets are also kept for good as versions (xiq.DrawingVersions): a stored PDF that a version uses is never deleted.
/// Templates, drawing rules, fields and settings are always kept. There is deliberately no clear button in the Register screen.
/// </summary>
public static class WorkspaceApi
{
    /// <summary>Batch = the BatchKey to clear (for example "B-0195"); null or empty clears every batch.</summary>
    public sealed record ClearRequest(string? Batch);

    /// <summary>PageKeys = the pages of one file to take out of the workspace.</summary>
    public sealed record RemoveRequest(List<int>? PageKeys);

    public sealed record Removed(int Pages, int Drawings, List<string> StoragePaths);

    /// <summary>Removed = pages deleted; Kept = pages in the register, hidden from the workspace.</summary>
    public sealed record Cleared(int Removed, int Kept, List<string> StoragePaths);

    public static void MapWorkspaceApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/workspace");

        api.MapPost("/clear", async (ClearRequest? req, Db db, StorageService st, ILogger<StorageService> log, CancellationToken ct) =>
        {
            var batch = string.IsNullOrWhiteSpace(req?.Batch) ? null : req!.Batch!.Trim();

            Cleared cleared;
            await using (var c = await db.OpenAsync(ct))
            await using (var tx = (SqlTransaction)await c.BeginTransactionAsync(ct))
            {
                cleared = await ClearWorkspaceAsync(c, tx, batch);
                await tx.CommitAsync(ct);
            }

            var files = DeleteFiles(st, cleared.StoragePaths, log);
            return Results.Ok(new { scope = batch ?? "all", removed = cleared.Removed, kept = cleared.Kept, files });
        });

        // one file out of the workspace: the same rules as a clear, for the given pages only
        api.MapPost("/remove", async (RemoveRequest? req, Db db, StorageService st, ILogger<StorageService> log, CancellationToken ct) =>
        {
            var keys = (req?.PageKeys ?? []).Distinct().ToList();
            if (keys.Count == 0) return Results.BadRequest(new { error = "No pages were given." });

            Cleared cleared;
            await using (var c = await db.OpenAsync(ct))
            await using (var tx = (SqlTransaction)await c.BeginTransactionAsync(ct))
            {
                cleared = await RemovePagesAsync(c, tx, keys);
                await tx.CommitAsync(ct);
            }

            var files = DeleteFiles(st, cleared.StoragePaths, log);
            return Results.Ok(new { removed = cleared.Removed, kept = cleared.Kept, files });
        });
    }

    /// <summary>
    /// Takes the given pages out of the workspace. Pages in the register are hidden, not deleted; the others are deleted, and a
    /// document left without pages goes with them. The batch stays. Run inside the caller's transaction.
    /// </summary>
    public static async Task<Cleared> RemovePagesAsync(SqlConnection c, SqlTransaction tx, IReadOnlyCollection<int> pageKeys)
    {
        await Db.LockRemovesAsync(c, tx);   // not at the same time as a replace or a clear
        using var m = await c.QueryMultipleAsync(@"
DECLARE @P TABLE (PageId int PRIMARY KEY, DocumentId int NOT NULL, InRegister bit NOT NULL);
INSERT @P
SELECT p.PageId, p.DocumentId, CASE WHEN EXISTS (SELECT 1 FROM xiq.DrawingIssues di WHERE di.PageId = p.PageId) THEN 1 ELSE 0 END
FROM xiq.Pages p
WHERE p.WorkspaceClearedUtc IS NULL AND p.PageKey IN (SELECT TRY_CAST(value AS int) FROM STRING_SPLIT(@Keys, ','));

UPDATE p SET WorkspaceClearedUtc = SYSUTCDATETIME() FROM xiq.Pages p JOIN @P x ON x.PageId = p.PageId WHERE x.InRegister = 1;
DELETE p FROM xiq.Pages p JOIN @P x ON x.PageId = p.PageId WHERE x.InRegister = 0;

DECLARE @Gone TABLE (StoragePath nvarchar(800) NULL);
DELETE d OUTPUT deleted.StoragePath INTO @Gone
FROM xiq.Documents d
WHERE d.DocumentId IN (SELECT DocumentId FROM @P) AND NOT EXISTS (SELECT 1 FROM xiq.Pages p WHERE p.DocumentId = d.DocumentId);

DECLARE @Removed int = (SELECT COUNT(*) FROM @P WHERE InRegister = 0), @Kept int = (SELECT COUNT(*) FROM @P WHERE InRegister = 1);
INSERT xiq.AuditLog (Action, Entity, EntityId, AfterJson)
VALUES (N'RemoveFromWorkspace', N'Document', ISNULL((SELECT TOP 1 DocumentId FROM @P), 0), CONCAT(@Removed, N' removed, ', @Kept, N' kept in the register'));

SELECT @Removed AS Removed, @Kept AS Kept;
SELECT StoragePath FROM @Gone WHERE StoragePath IS NOT NULL;", new { Keys = string.Join(',', pageKeys) }, tx);
        var n = await m.ReadFirstAsync<(int Removed, int Kept)>();
        var paths = (await m.ReadAsync<string>()).ToList();
        return new Cleared(n.Removed, n.Kept, await UnusedAsync(c, tx, paths));
    }

    /// <summary>
    /// Clears the workspace (a batch, or every batch). Pages in the register are hidden, not deleted; all other pages,
    /// the documents left without pages and the batches left without documents are deleted. Run inside the caller's transaction.
    /// </summary>
    public static async Task<Cleared> ClearWorkspaceAsync(SqlConnection c, SqlTransaction tx, string? batch)
    {
        await Db.LockRemovesAsync(c, tx);   // not at the same time as a replace
        var args = new { Batch = batch };

        // pages shown in the workspace within the scope. (No temp table: Dapper runs each call through sp_executesql, which drops it after every call.)
        const string inScope = @"
FROM xiq.Pages p
JOIN xiq.Documents d ON d.DocumentId = p.DocumentId
JOIN xiq.Batches   b ON b.BatchId = d.BatchId
WHERE p.WorkspaceClearedUtc IS NULL AND (@Batch IS NULL OR b.BatchKey = @Batch)";
        const string inRegister = "EXISTS (SELECT 1 FROM xiq.DrawingIssues di WHERE di.PageId = p.PageId)";

        var kept = await c.ExecuteScalarAsync<int>($"SELECT COUNT(*) {inScope} AND {inRegister};", args, tx);
        var removed = await c.ExecuteScalarAsync<int>($"SELECT COUNT(*) {inScope} AND NOT {inRegister};", args, tx);

        // in the register: keep the page and all its data, hide it from the workspace. Everything else is deleted.
        // Documents go only when this clear took their last page (or they were left without pages over an hour ago): a file
        // uploaded a moment ago whose pages the browser is still reading has no pages yet, and must not be deleted under it.
        // One batch with a table variable (not a list parameter, which is limited to 2100 values).
        var paths = (await c.QueryAsync<string>($@"
DECLARE @Docs TABLE (DocumentId int PRIMARY KEY);
INSERT @Docs SELECT DISTINCT p.DocumentId
{inScope} AND NOT {inRegister};

UPDATE p SET WorkspaceClearedUtc = SYSUTCDATETIME()
{inScope} AND {inRegister};

DELETE p
{inScope} AND NOT {inRegister};

DELETE d
OUTPUT deleted.StoragePath
FROM xiq.Documents d JOIN xiq.Batches b ON b.BatchId = d.BatchId
WHERE (@Batch IS NULL OR b.BatchKey = @Batch)
  AND NOT EXISTS (SELECT 1 FROM xiq.Pages p WHERE p.DocumentId = d.DocumentId)
  AND (d.DocumentId IN (SELECT DocumentId FROM @Docs) OR d.UploadedAtUtc < DATEADD(hour, -1, SYSUTCDATETIME()));

-- batches left without documents
DELETE b
FROM xiq.Batches b
WHERE (@Batch IS NULL OR b.BatchKey = @Batch) AND NOT EXISTS (SELECT 1 FROM xiq.Documents d WHERE d.BatchId = b.BatchId);", args, tx)).ToList();

        await c.ExecuteAsync("INSERT xiq.AuditLog (Action, Entity, EntityId, AfterJson) VALUES (N'ClearWorkspace', N'Batch', 0, @Scope);",
            new { Scope = (batch ?? "ALL") + $": {removed} removed, {kept} kept in the register" }, tx);

        return new Cleared(removed, kept, await UnusedAsync(c, tx, paths));
    }

    /// <summary>
    /// The same file was uploaded again. The earlier copy's sheets that are not in the register are deleted. Sheets in the register
    /// stay for good (hidden from the workspace) and the copy is marked replaced; accepting the new copy's sheet adds another version
    /// next to them. A copy with nothing in the register is deleted. Run inside the caller's transaction.
    /// </summary>
    public static async Task<Removed> ReplaceAsync(SqlConnection c, SqlTransaction tx, int documentId)
    {
        await Db.LockRemovesAsync(c, tx);
        var r = await c.QueryFirstAsync<(int Pages, string? Path)>(@"
DECLARE @N int;
DELETE p FROM xiq.Pages p
WHERE p.DocumentId = @Id AND NOT EXISTS (SELECT 1 FROM xiq.DrawingIssues di WHERE di.PageId = p.PageId);
SET @N = @@ROWCOUNT;

UPDATE xiq.Pages SET WorkspaceClearedUtc = ISNULL(WorkspaceClearedUtc, SYSUTCDATETIME()) WHERE DocumentId = @Id;

DECLARE @Gone TABLE (StoragePath nvarchar(800));
IF EXISTS (SELECT 1 FROM xiq.Pages WHERE DocumentId = @Id)
    UPDATE xiq.Documents SET ReplacedUtc = SYSUTCDATETIME() WHERE DocumentId = @Id;
ELSE
    DELETE xiq.Documents OUTPUT deleted.StoragePath INTO @Gone WHERE DocumentId = @Id;

INSERT xiq.AuditLog (Action, Entity, EntityId, AfterJson)
VALUES (N'ReplaceDocument', N'Document', @Id, N'replaced by a new upload of the same file; register sheets kept until the new ones are accepted');

SELECT @N AS Pages, (SELECT TOP 1 StoragePath FROM @Gone) AS Path;", new { Id = documentId }, tx);
        return new Removed(r.Pages, 0, await UnusedAsync(c, tx, string.IsNullOrEmpty(r.Path) ? [] : [r.Path]));
    }

    /// <summary>The stored PDFs of these paths that no accepted version and no other document uses any more (safe to delete).</summary>
    public static async Task<List<string>> UnusedAsync(SqlConnection c, SqlTransaction tx, IEnumerable<string> paths)
    {
        var list = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in list.Chunk(1000))
            foreach (var p in await c.QueryAsync<string>(
                "SELECT StoragePath FROM xiq.DrawingVersions WHERE StoragePath IN @P UNION SELECT StoragePath FROM xiq.Documents WHERE StoragePath IN @P;",
                new { P = part }, tx))
                used.Add(p);
        return list.Where(p => !used.Contains(p)).ToList();
    }

    /// <summary>Deletes stored PDFs (never anything outside the storage folder) and removes folders left empty.</summary>
    public static int DeleteFiles(StorageService st, IEnumerable<string> relativePaths, ILogger log)
    {
        var files = 0;
        var root = Path.GetFullPath(st.Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var folders = new HashSet<string>();
        foreach (var rel in relativePaths.Where(r => !string.IsNullOrWhiteSpace(r)))   // empty = the PDF was never stored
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
