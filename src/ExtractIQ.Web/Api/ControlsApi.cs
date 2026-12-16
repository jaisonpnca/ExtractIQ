using Dapper;
using ExtractIQ.Web.Infrastructure;
using Microsoft.Data.SqlClient;

namespace ExtractIQ.Web.Api;

/// <summary>
/// Settings > Controls: switch for keeping a copy of each uploaded PDF, and the button that clears the register database.
/// The switch is saved in xiq.Settings (key Storage.SavePdfs) and read again when the server starts; it overrides Storage:SavePdfs in appsettings.json.
/// </summary>
public static class ControlsApi
{
    public const string SaveKey = "Storage.SavePdfs";

    public sealed record SaveRequest(bool On);
    public sealed record ClearRegisterRequest(string? Confirm);

    /// <summary>Loads the saved switch (if there is one) into the storage service. Called once at start-up.</summary>
    public static async Task LoadAsync(Db db, StorageService st)
    {
        try
        {
            await using var c = await db.OpenAsync();
            var v = await c.ExecuteScalarAsync<string?>("SELECT Value FROM xiq.Settings WHERE [Key] = @K;", new { K = SaveKey });
            if (bool.TryParse(v, out var on)) st.SavePdfs = on;
        }
        catch { /* the database is not reachable yet: appsettings.json decides */ }
    }

    public static void MapControlsApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/controls");

        api.MapGet("/", async (Db db, StorageService st, CancellationToken ct) =>
        {
            await using var c = await db.OpenAsync(ct);
            var n = await c.QueryFirstAsync<(int Drawings, int Issues, int Versions)>(
                "SELECT (SELECT COUNT(*) FROM xiq.Drawings), (SELECT COUNT(*) FROM xiq.DrawingIssues), (SELECT COUNT(*) FROM xiq.DrawingVersions);");
            return Results.Ok(new { savePdfs = st.SavePdfs, storage = st.Root, drawings = n.Drawings, issues = n.Issues, versions = n.Versions });
        });

        api.MapPut("/savepdfs", async (SaveRequest req, Db db, StorageService st, CancellationToken ct) =>
        {
            await using var c = await db.OpenAsync(ct);
            await c.ExecuteAsync(@"
IF EXISTS (SELECT 1 FROM xiq.Settings WHERE [Key] = @K) UPDATE xiq.Settings SET Value = @V WHERE [Key] = @K;
ELSE INSERT xiq.Settings ([Key], Value) VALUES (@K, @V);
INSERT xiq.AuditLog (Action, Entity, EntityId, AfterJson) VALUES (N'SetSavePdfs', N'Settings', 0, @V);",
                new { K = SaveKey, V = req.On ? "true" : "false" });
            st.SavePdfs = req.On;
            return Results.Ok(new { savePdfs = st.SavePdfs });
        });

        // Wipes the register: drawings, issues and every accepted version. Accepted sheets in the workspace go back to "Needs review"
        // (so they can be accepted again); sheets that were only kept for the register are deleted. Templates, fields, rules and settings stay.
        api.MapPost("/clear-register", async (ClearRegisterRequest? req, Db db, StorageService st, ILogger<StorageService> log, CancellationToken ct) =>
        {
            if (!string.Equals(req?.Confirm?.Trim(), "CLEAR", StringComparison.Ordinal))
                return Results.BadRequest(new { error = "Type CLEAR to confirm." });

            (int Drawings, int Versions, int Pages, int Reset, List<string> Paths) r;
            await using (var c = await db.OpenAsync(ct))
            await using (var tx = (SqlTransaction)await c.BeginTransactionAsync(ct))
            {
                await Db.LockRemovesAsync(c, tx);   // not at the same time as a clear or a replace
                var drawings = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM xiq.Drawings;", transaction: tx);
                var versions = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM xiq.DrawingVersions;", transaction: tx);
                var paths = (await c.QueryAsync<string>("SELECT DISTINCT StoragePath FROM xiq.DrawingVersions WHERE StoragePath IS NOT NULL AND StoragePath <> N'';", transaction: tx)).ToList();

                await c.ExecuteAsync(@"
DELETE xiq.DrawingVersions;
DELETE xiq.DrawingIssues;
DELETE xiq.Drawings;", transaction: tx);

                // sheets shown in the workspace that were accepted: open again. The app keeps the page as JSON (StateJson, with its status): change that too,
                // the app then checks the page again and shows it as Auto or Needs review.
                await c.ExecuteAsync(@"
UPDATE r SET StateJson = JSON_MODIFY(r.StateJson, '$.status', N'NeedsReview')
FROM xiq.PageRaw r JOIN xiq.Pages p ON p.PageId = r.PageId
WHERE p.Status = N'Verified' AND p.WorkspaceClearedUtc IS NULL AND ISJSON(r.StateJson) = 1;", transaction: tx);
                var reset = await c.ExecuteAsync(@"
UPDATE xiq.Pages SET Status = N'NeedsReview', VerifiedBy = NULL, VerifiedAtUtc = NULL WHERE Status = N'Verified' AND WorkspaceClearedUtc IS NULL;", transaction: tx);

                // sheets hidden from the workspace only because the register held them: delete them, then the files and batches left empty
                var gone = (await c.QueryAsync<string>(@"
DECLARE @Docs TABLE (DocumentId int PRIMARY KEY);
INSERT @Docs SELECT DISTINCT DocumentId FROM xiq.Pages WHERE WorkspaceClearedUtc IS NOT NULL;
DELETE xiq.Pages WHERE WorkspaceClearedUtc IS NOT NULL;
DELETE d OUTPUT deleted.StoragePath
FROM xiq.Documents d
WHERE d.DocumentId IN (SELECT DocumentId FROM @Docs) AND NOT EXISTS (SELECT 1 FROM xiq.Pages p WHERE p.DocumentId = d.DocumentId);
DELETE b FROM xiq.Batches b WHERE NOT EXISTS (SELECT 1 FROM xiq.Documents d WHERE d.BatchId = b.BatchId);", transaction: tx)).ToList();
                var hidden = gone.Count;
                paths.AddRange(gone.Where(p => !string.IsNullOrWhiteSpace(p)));

                await c.ExecuteAsync("INSERT xiq.AuditLog (Action, Entity, EntityId, AfterJson) VALUES (N'ClearRegister', N'Register', 0, @S);",
                    new { S = $"{drawings} drawings, {versions} versions removed; {reset} workspace sheets reopened" }, tx);
                await tx.CommitAsync(ct);

                await using var c2 = await db.OpenAsync(ct);
                await using var tx2 = (SqlTransaction)await c2.BeginTransactionAsync(ct);
                var unused = await WorkspaceApi.UnusedAsync(c2, tx2, paths);
                await tx2.CommitAsync(ct);
                r = (drawings, versions, hidden, reset, unused);
            }
            var files = WorkspaceApi.DeleteFiles(st, r.Paths, log);
            return Results.Ok(new { drawings = r.Drawings, versions = r.Versions, reopened = r.Reset, files });
        });
    }
}
