using System.Data;
using System.Text.Json;
using Dapper;
using ExtractIQ.Web.Infrastructure;
using ExtractIQ.Web.Services;
using Microsoft.Data.SqlClient;

namespace ExtractIQ.Web.Api;

/// <summary>Pages: save from the browser, load everything back, raw data on demand.</summary>
public static class PagesApi
{
    /// <summary>Server checks and drawing info of a page, in the same shape the save call returns.</summary>
    private const string IntelColumns = @"
    CASE WHEN EXISTS (SELECT 1 FROM xiq.DrawingIssues di WHERE di.PageId = p.PageId) THEN 1 ELSE 0 END AS InReg,
    (SELECT f.Code AS code, ISNULL(cc.Severity, N'Warn') AS sev, f.FieldName AS field, f.Message AS msg,
            ISNULL(cc.AttentionRank, 50) AS rank, cc.ShortNote AS note
       FROM xiq.PageFlags f LEFT JOIN xiq.CheckCodes cc ON cc.Code = f.Code
      WHERE f.PageId = p.PageId AND f.Source = N'Server' FOR JSON PATH, INCLUDE_NULL_VALUES) AS SFlags,
    (SELECT i.NumberFormatId AS numberFormatId, nf.Name AS numberFormat, i.ProjectCode AS project, i.DisciplineCode AS discipline,
            ds.Name AS disciplineName, i.DisciplineFromTitle AS disciplineFromTitle, i.ZoneCode AS zone, i.SeriesCode AS series,
            i.SheetSeq AS sheet, i.Suffix AS suffix, i.SheetTypeCode AS sheetType, st.Name AS sheetTypeName,
            JSON_QUERY(ISNULL(i.LevelsJson, N'[]')) AS levels, JSON_QUERY(ISNULL(i.TowersJson, N'[]')) AS towers,
            i.ScaleText AS scale, i.ScaleDenominator AS scaleDen, i.IsNts AS nts, i.StageCode AS stage, sg.Name AS stageName,
            i.RevPrefix AS revPrefix, i.RevNumber AS revNumber, i.RevRank AS revRank, i.RevTableLatest AS revTableLatest
       FROM xiq.PageDrawingInfo i
       LEFT JOIN xiq.NumberFormats nf ON nf.NumberFormatId = i.NumberFormatId
       LEFT JOIN xiq.Disciplines ds ON ds.Code = i.DisciplineCode
       LEFT JOIN xiq.SheetTypes st ON st.Code = i.SheetTypeCode
       LEFT JOIN xiq.Stages sg ON sg.Code = i.StageCode
      WHERE i.PageId = p.PageId FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES) AS Intel";

    public static void MapPagesApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/pages");

        // save pages (new or changed). Each page is its own transaction, so one bad page does not stop the rest.
        api.MapPut("/", async (List<PageSave> pages, Db db, RuleCache rc, PageService ps, ILoggerFactory lf, CancellationToken ct) =>
        {
            var log = lf.CreateLogger("Pages");
            var rules = await rc.GetAsync(ct);
            await using var c = await db.OpenAsync(ct);
            var results = new List<PageResult>();
            foreach (var p in pages)
            {
                if (p.Id <= 0 || p.DocumentId <= 0)
                {
                    results.Add(new PageResult(p.Id, [], null, false, "Page id and document id are required."));
                    continue;
                }
                try
                {
                    results.Add(await Db.RetryDeadlockAsync(() => ps.SaveAsync(c, p, rules, ct), ct));
                }
                catch (Exception ex) when (ex is SqlException or InvalidOperationException or JsonException)
                {
                    log.LogError(ex, "Saving page {Id} failed", p.Id);
                    results.Add(new PageResult(p.Id, [], null, false, ex.Message));
                }
            }
            return Results.Ok(results);
        });

        // every page with its words, streamed so large workspaces do not sit in memory.
        // ?register=true returns instead every page that is in the register (including pages hidden by Clear workspace), for the full-data export.
        // ?register=true: every page in the register; ?key=n: one page (the register's drawing popup); ?keys=1,2,3: those pages.
        // &words=false leaves out the words (with wordCount instead): the full-data export lists the register first and then
        // loads the words a few pages at a time, so hundreds of sheets never travel or sit in memory at once.
        api.MapGet("/", async (HttpContext http, Db db, bool? register, int? key, string? keys, bool? words, CancellationToken ct) =>
        {
            await using var c = await db.OpenAsync(ct);
            await using var cmd = new SqlCommand($@"
SELECT p.PageKey, p.DocumentId, d.FileName, r.StateJson,
    {(words == false ? "CAST(NULL AS nvarchar(max))" : "CAST(DECOMPRESS(r.WordsJson) AS nvarchar(max))")} AS Words,
    CAST(DECOMPRESS(r.VectorLinesJson) AS nvarchar(max)) AS Lines,
    d.MetaJson,
    {IntelColumns},
    p.WordCount
FROM xiq.Pages p
JOIN xiq.Documents d ON d.DocumentId = p.DocumentId
LEFT JOIN xiq.PageRaw r ON r.PageId = p.PageId
WHERE {(key is not null ? "p.PageKey = @Key" : keys is not null ? "p.PageKey IN (SELECT TRY_CAST(value AS int) FROM STRING_SPLIT(@Keys, ','))" : register == true ? "EXISTS (SELECT 1 FROM xiq.DrawingIssues di WHERE di.PageId = p.PageId)" : "p.WorkspaceClearedUtc IS NULL")}
ORDER BY p.PageId;", c) { CommandTimeout = 600 };
            if (key is not null) cmd.Parameters.AddWithValue("@Key", key.Value);
            if (key is null && keys is not null) cmd.Parameters.AddWithValue("@Keys", keys);

            http.Response.ContentType = "application/json; charset=utf-8";
            await using var w = new Utf8JsonWriter(http.Response.Body);
            await using var rd = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
            w.WriteStartArray();
            var n = 0;
            while (await rd.ReadAsync(ct))
            {
                w.WriteStartObject();
                w.WriteNumber("id", rd.GetInt32(0));
                w.WriteNumber("documentId", rd.GetInt32(1));
                w.WriteString("file", rd.GetString(2));
                WriteJson(w, "state", rd.IsDBNull(3) ? null : rd.GetString(3));
                WriteJson(w, "words", rd.IsDBNull(4) ? null : rd.GetString(4));
                WriteJson(w, "cellLines", rd.IsDBNull(5) ? null : rd.GetString(5));
                WriteJson(w, "docMeta", rd.IsDBNull(6) ? null : rd.GetString(6));
                w.WriteBoolean("inRegister", rd.GetInt32(7) == 1);
                WriteJson(w, "sflags", rd.IsDBNull(8) ? "[]" : rd.GetString(8));
                WriteJson(w, "intel", rd.IsDBNull(9) ? null : rd.GetString(9));
                if (words == false) w.WriteNumber("wordCount", rd.IsDBNull(10) ? 0 : rd.GetInt32(10));
                w.WriteEndObject();
                if (++n % 20 == 0) await w.FlushAsync(ct);
            }
            w.WriteEndArray();
            await w.FlushAsync(ct);
        });

        // server checks and drawing info of every page (after the rules change)
        api.MapGet("/intel", async (HttpContext http, Db db, CancellationToken ct) =>
        {
            await using var c = await db.OpenAsync(ct);
            await using var cmd = new SqlCommand($"SELECT p.PageKey, {IntelColumns} FROM xiq.Pages p WHERE p.WorkspaceClearedUtc IS NULL ORDER BY p.PageId;", c) { CommandTimeout = 600 };
            http.Response.ContentType = "application/json; charset=utf-8";
            await using var w = new Utf8JsonWriter(http.Response.Body);
            await using var rd = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
            w.WriteStartArray();
            while (await rd.ReadAsync(ct))
            {
                w.WriteStartObject();
                w.WriteNumber("id", rd.GetInt32(0));
                w.WriteBoolean("inRegister", rd.GetInt32(1) == 1);
                WriteJson(w, "sflags", rd.IsDBNull(2) ? "[]" : rd.GetString(2));
                WriteJson(w, "intel", rd.IsDBNull(3) ? null : rd.GetString(3));
                w.WriteEndObject();
            }
            w.WriteEndArray();
            await w.FlushAsync(ct);
        });

        // raw PDF items of one page (text items, fonts, annotations), loaded only when needed
        api.MapGet("/{key:int}/raw", async (int key, Db db) =>
        {
            await using var c = await db.OpenAsync();
            var json = await c.ExecuteScalarAsync<string?>(@"
SELECT CAST(DECOMPRESS(r.RawJson) AS nvarchar(max)) FROM xiq.Pages p JOIN xiq.PageRaw r ON r.PageId = p.PageId WHERE p.PageKey = @Key;",
                new { Key = key });
            return Results.Content(json ?? "null", "application/json; charset=utf-8");
        });
    }

    private static void WriteJson(Utf8JsonWriter w, string name, string? json)
    {
        w.WritePropertyName(name);
        if (string.IsNullOrEmpty(json)) w.WriteNullValue();
        else w.WriteRawValue(json, skipInputValidation: true);
    }
}
