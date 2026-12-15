using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using ExtractIQ.Web.Infrastructure;
using ExtractIQ.Web.Services;

namespace ExtractIQ.Web.Api;

/// <summary>
/// Accepted versions of a drawing and the comparison of any two of them. Every acceptance is a version (Revision.Copy, e.g. 2.3),
/// kept for good. Compare returns the exact differences; with download=1 the same JSON comes as a file, ready to give to an AI later.
/// </summary>
public static class VersionsApi
{
    public static void MapVersionsApi(this WebApplication app)
    {
        // every accepted version of the drawing on this register row, newest revision first
        app.MapGet("/api/register/{drawingId:int}/versions", async (int drawingId, Db db) =>
        {
            await using var c = await db.OpenAsync();
            var dwg = await c.ExecuteScalarAsync<string?>("SELECT DrawingNumber FROM xiq.Drawings WHERE DrawingId = @Id;", new { Id = drawingId });
            if (dwg is null) return Results.NotFound(new { error = "This drawing is no longer in the register." });
            return Results.Ok(await ListAsync(c, dwg));
        });

        // the same by drawing number (also drawings with withdrawn versions only)
        app.MapGet("/api/versions", async (string number, Db db) =>
        {
            await using var c = await db.OpenAsync();
            return Results.Ok(await ListAsync(c, number.Trim()));
        });

        app.MapGet("/api/versions/compare", async (int a, int b, int? download, Db db) =>
        {
            await using var c = await db.OpenAsync();
            var va = await VersionService.LoadAsync(c, null, a, true);
            var vb = await VersionService.LoadAsync(c, null, b, true);
            if (va is null || vb is null) return Results.NotFound(new { error = "Version not found." });
            // older first, so "added" means added in the later version
            if (vb.RevRank < va.RevRank || (vb.RevRank == va.RevRank && vb.AcceptedAtUtc < va.AcceptedAtUtc)) (va, vb) = (vb, va);
            var d = VersionService.Compare(va, vb);
            if (download != 1) return Results.Text(d.ToJsonString(), "application/json");
            d["about"] = "ExtractIQ comparison of two accepted versions of one drawing. a is the earlier version, b the later one. "
                       + "fields: values that differ. revisions: revision table rows added, removed or changed. "
                       + "text: pieces of text on the sheet added in b or removed from a, with zone (Title block / Drawing) and position in mm from the top left.";
            var name = $"compare_{StorageService.SafeName(vb.DrawingNumber)}_{StorageService.SafeName(va.Label)}_vs_{StorageService.SafeName(vb.Label)}.json";
            return Results.File(Encoding.UTF8.GetBytes(d.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })), "application/json", name);
        });

        app.MapGet("/api/versions/{id:int}/pdf", async (int id, Db db, StorageService st) =>
        {
            await using var c = await db.OpenAsync();
            var path = await c.ExecuteScalarAsync<string?>("SELECT StoragePath FROM xiq.DrawingVersions WHERE VersionId = @Id;", new { Id = id });
            if (string.IsNullOrEmpty(path)) return Results.NotFound(new { error = "No PDF was stored for this version (Storage:SavePdfs was off)." });
            var full = st.FullPath(path);
            if (!File.Exists(full)) return Results.NotFound(new { error = "The stored PDF is missing from the storage folder.", path = full });
            return Results.File(full, "application/pdf", enableRangeProcessing: true);
        });
    }

    static async Task<List<Dictionary<string, object?>>> ListAsync(Microsoft.Data.SqlClient.SqlConnection c, string dwg)
    {
        await VersionService.FillChangesAsync(c, null, drawingNumber: dwg);   // versions without a stored change (from the patch, or a failed try)
        var rows = RegisterApi.Dicts(await c.QueryAsync(@"
SELECT v.VersionId, v.DrawingNumber, v.Revision, v.RevRank, v.CopyNo, v.Title, v.StageCode, v.IssueDate, v.FileName, v.BatchKey,
       v.AcceptedAtUtc, v.AcceptedBy, v.WithdrawnAtUtc, v.PageKey, v.PageId, v.ChangeJson,
       CAST(CASE WHEN ISNULL(v.StoragePath, N'') <> N'' THEN 1 ELSE 0 END AS bit) AS HasPdf,
       CONCAT(ISNULL(NULLIF(i.Revision, N''), N'–'), N'.', i.CopyNo) AS IdenticalTo,
       CONCAT(ISNULL(NULLIF(pv.Revision, N''), N'–'), N'.', pv.CopyNo) AS ComparedWith,
       v.PrevVersionId,
       CAST(CASE WHEN v.WithdrawnAtUtc IS NULL AND NOT EXISTS (
           SELECT 1 FROM xiq.DrawingVersions o WHERE o.DrawingNumber = v.DrawingNumber AND ISNULL(o.Revision, N'') = ISNULL(v.Revision, N'')
             AND o.WithdrawnAtUtc IS NULL AND (o.AcceptedAtUtc > v.AcceptedAtUtc OR (o.AcceptedAtUtc = v.AcceptedAtUtc AND o.VersionId > v.VersionId)))
         THEN 1 ELSE 0 END AS bit) AS IsCurrent
FROM xiq.DrawingVersions v
LEFT JOIN xiq.DrawingVersions i  ON i.VersionId = v.IdenticalToId
LEFT JOIN xiq.DrawingVersions pv ON pv.VersionId = v.PrevVersionId
WHERE v.DrawingNumber = @Dwg
ORDER BY ISNULL(v.RevRank, -1) DESC, v.Revision DESC, v.CopyNo DESC;", new { Dwg = dwg }));
        foreach (var r in rows)
        {
            r["Label"] = $"{(string.IsNullOrWhiteSpace(r["Revision"] as string) ? "–" : r["Revision"])}.{r["CopyNo"]}";
            if (r["IdenticalTo"] is string s && s.EndsWith('.')) r["IdenticalTo"] = null;
            if (r["PrevVersionId"] is null) r["ComparedWith"] = null;
            // the stored change: its one-line summary for the list (the full change comes from compare)
            string? summary = null;
            if (r["ChangeJson"] is string j) { try { summary = (string?)JsonNode.Parse(j)?["summary"]; } catch (System.Text.Json.JsonException) { } }
            r["Summary"] = summary;
            r.Remove("ChangeJson");
        }
        return rows;
    }
}
