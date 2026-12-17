using Dapper;
using ExtractIQ.Web.Infrastructure;

namespace ExtractIQ.Web.Api;

/// <summary>The local register: one row per drawing, every revision received kept as an issue.</summary>
public static class RegisterApi
{
    public static List<Dictionary<string, object?>> Dicts(IEnumerable<dynamic> rows) =>
        rows.Select(r => ((IDictionary<string, object>)r).ToDictionary(k => k.Key, k => (object?)k.Value)).ToList();

    public static void MapRegisterApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/register");

        api.MapGet("/", async (Db db) =>
        {
            await using var c = await db.OpenAsync();
            // Markups: comments and markups on the latest sheet (table from patch_2026-12-17; without it the column is left out)
            return Results.Ok(Dicts(await c.QueryAsync(@"
IF OBJECT_ID(N'xiq.PageComments') IS NULL
    SELECT * FROM xiq.vRegister ORDER BY DrawingNumber;
ELSE
    SELECT r.*, (SELECT COUNT(*) FROM xiq.PageComments pc WHERE pc.PageId = r.LatestPageId) AS Markups FROM xiq.vRegister r ORDER BY r.DrawingNumber;")));
        });

        // every field value read from the latest sheet of each drawing (shown as extra columns in the register)
        api.MapGet("/fields", async (Db db) =>
        {
            await using var c = await db.OpenAsync();
            return Results.Ok(Dicts(await c.QueryAsync(@"
SELECT di.PageId, f.FieldName, f.Value, f.ValuesJson
FROM xiq.Drawings dw
JOIN xiq.DrawingIssues di ON di.DrawingIssueId = dw.LatestIssueId
JOIN xiq.PageFields f ON f.PageId = di.PageId
LEFT JOIN xiq.FieldDefs fd ON fd.FieldDefId = f.FieldDefId
ORDER BY ISNULL(fd.SortOrder, 9999), f.FieldName;")));
        });

        api.MapGet("/{drawingId:int}/history", async (int drawingId, Db db) =>
        {
            await using var c = await db.OpenAsync();
            return Results.Ok(Dicts(await c.QueryAsync(
                "SELECT * FROM xiq.vDrawingHistory WHERE DrawingId = @Id ORDER BY ISNULL(RevRank, -1) DESC, ReceivedAtUtc DESC;", new { Id = drawingId })));
        });

        api.MapGet("/gaps", async (Db db) =>
        {
            await using var c = await db.OpenAsync();
            return Results.Ok(Dicts(await c.QueryAsync(
                "SELECT * FROM xiq.vSheetGaps ORDER BY ProjectCode, DisciplineCode, ZoneCode, SeriesCode, MissingFrom;")));
        });

        api.MapGet("/summary", async (Db db) =>
        {
            await using var c = await db.OpenAsync();
            var totals = await c.QueryFirstAsync(@"
SELECT (SELECT COUNT(*) FROM xiq.Drawings) AS Drawings,
       (SELECT COUNT(*) FROM xiq.DrawingIssues) AS Issues,
       (SELECT COUNT(*) FROM xiq.DrawingIssues WHERE IsConflict = 1) AS Conflicts,
       (SELECT COUNT(*) FROM xiq.vSheetGaps) AS Gaps;");
            var byDiscipline = Dicts(await c.QueryAsync(@"
SELECT ISNULL(d.DisciplineCode, N'?') AS Code, ISNULL(ds.Name, N'Unknown') AS Name, COUNT(*) AS Drawings
FROM xiq.Drawings d LEFT JOIN xiq.Disciplines ds ON ds.Code = d.DisciplineCode
GROUP BY ISNULL(d.DisciplineCode, N'?'), ISNULL(ds.Name, N'Unknown') ORDER BY COUNT(*) DESC;"));
            return Results.Ok(new { totals = ((IDictionary<string, object>)totals).ToDictionary(k => k.Key, k => (object?)k.Value), byDiscipline });
        });
    }
}
