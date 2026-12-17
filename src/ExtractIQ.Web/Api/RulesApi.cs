using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using ExtractIQ.Web.Infrastructure;
using ExtractIQ.Web.Services;
using Microsoft.Data.SqlClient;

namespace ExtractIQ.Web.Api;

/// <summary>Drawing intelligence rules, editable in Settings > Drawing rules.</summary>
public static class RulesApi
{
    private enum K { Text, Int, Bool }

    private sealed record Col(string Name, K Kind, int Max = 0, bool Required = false, object? Default = null);

    private sealed record Table(string Sql, string Order, string? Key, Col[] Cols);

    private static readonly Dictionary<string, Table> Tables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["numberformats"] = new("xiq.NumberFormats", "Priority DESC, NumberFormatId", null,
        [
            new("Name", K.Text, 100, true), new("Pattern", K.Text, 600, true), new("Example", K.Text, 100),
            new("Priority", K.Int, Default: 10), new("IsActive", K.Bool, Default: true)
        ]),
        ["disciplines"] = new("xiq.Disciplines", "Code", "Code",
        [
            new("Code", K.Text, 10, true), new("Name", K.Text, 100, true), new("TitleKeywords", K.Text, 800)
        ]),
        ["sheettypes"] = new("xiq.SheetTypes", "Priority DESC, Code", "Code",
        [
            new("Code", K.Text, 20, true), new("Name", K.Text, 100, true), new("TitleKeywords", K.Text, 800, true),
            new("Priority", K.Int, Default: 10)
        ]),
        ["stages"] = new("xiq.Stages", "StageRank, Code", "Code",
        [
            new("Code", K.Text, 20, true), new("Name", K.Text, 100, true), new("Keywords", K.Text, 400, true),
            new("StageRank", K.Int, Default: 1), new("IsForConstruction", K.Bool, Default: false)
        ]),
        ["revisionprefixes"] = new("xiq.RevisionPrefixes", "StageRank, Prefix", "Prefix",
        [
            new("Prefix", K.Text, 5, Default: ""), new("Meaning", K.Text, 100, true), new("StageRank", K.Int, Default: 1)
        ]),
        ["checkcodes"] = new("xiq.CheckCodes", "AttentionRank DESC, Code", "Code",
        [
            new("Code", K.Text, 30, true), new("Severity", K.Text, 10, true), new("AttentionRank", K.Int, Default: 50),
            new("ShortNote", K.Text, 200, true), new("Stage", K.Text, 20, Default: "Intelligence"), new("IsActive", K.Bool, Default: true)
        ])
    };

    private static object? Convert(JsonElement el, Col col)
    {
        switch (col.Kind)
        {
            case K.Int:
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n)) return n;
                if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out var n2)) return n2;
                return col.Default;
            case K.Bool:
                if (el.ValueKind == JsonValueKind.True) return true;
                if (el.ValueKind == JsonValueKind.False) return false;
                if (el.ValueKind == JsonValueKind.Number) return el.GetDouble() != 0;
                if (el.ValueKind == JsonValueKind.String) return el.GetString() is "1" or "true" or "True";
                return col.Default;
            default:
                string? s = el.ValueKind switch
                {
                    JsonValueKind.String => el.GetString()?.Trim(),
                    JsonValueKind.Number => el.GetRawText(),
                    _ => null
                };
                if (string.IsNullOrEmpty(s)) s = col.Default as string;
                if (s is not null && col.Name is "Code" or "Prefix") s = s.ToUpperInvariant();
                return s;
        }
    }

    public static void MapRulesApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/rules");

        api.MapGet("/", async (Db db) =>
        {
            await using var c = await db.OpenAsync();
            var outp = new Dictionary<string, object>();
            foreach (var (name, t) in Tables)
                outp[name] = RegisterApi.Dicts(await c.QueryAsync($"SELECT * FROM {t.Sql} ORDER BY {t.Order};"));
            outp["scales"] = await c.ExecuteScalarAsync<string?>("SELECT Value FROM xiq.Settings WHERE [Key] = N'Scale.Standard'") ?? "";
            return Results.Ok(outp);
        });

        // replace all rows of one rule table
        api.MapPut("/{table}", async (string table, List<Dictionary<string, JsonElement>> rows, Db db, RuleCache rc, CancellationToken ct) =>
        {
            if (!Tables.TryGetValue(table, out var t)) return Results.NotFound(new { error = $"Unknown rule table {table}." });

            var clean = new List<DynamicParameters>();
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rows.Count; i++)
            {
                var values = new Dictionary<string, object?>();
                foreach (var col in t.Cols)
                {
                    rows[i].TryGetValue(col.Name, out var el);
                    values[col.Name] = Convert(el, col);
                }
                // a row with no text at all is ignored
                if (t.Cols.Where(x => x.Kind == K.Text).All(x => string.IsNullOrEmpty(values[x.Name] as string) || Equals(values[x.Name], x.Default)))
                    continue;
                foreach (var col in t.Cols.Where(x => x.Kind == K.Text))
                {
                    var sv = values[col.Name] as string;
                    if (col.Required && string.IsNullOrWhiteSpace(sv))
                        return Results.BadRequest(new { error = $"Row {i + 1}: {col.Name} is required." });
                    if (sv is not null && sv.Length > col.Max)
                        return Results.BadRequest(new { error = $"Row {i + 1}: {col.Name} is longer than {col.Max} characters." });
                }
                if (t.Key is not null)
                {
                    var k = values[t.Key] as string ?? "";
                    if (!keys.Add(k)) return Results.BadRequest(new { error = $"Row {i + 1}: {t.Key} \"{k}\" is used twice." });
                }
                if (table.Equals("numberformats", StringComparison.OrdinalIgnoreCase))
                {
                    try { _ = new Regex((string)values["Pattern"]!); }
                    catch (ArgumentException ex) { return Results.BadRequest(new { error = $"Row {i + 1}: the pattern is not a valid regular expression. {ex.Message}" }); }
                }
                if (table.Equals("checkcodes", StringComparison.OrdinalIgnoreCase) && values["Severity"] is not ("Error" or "Warn" or "Info"))
                    return Results.BadRequest(new { error = $"Row {i + 1}: Severity must be Error, Warn or Info." });

                var dp = new DynamicParameters();
                foreach (var (k2, v2) in values) dp.Add(k2, v2);
                clean.Add(dp);
            }

            await using var c = await db.OpenAsync(ct);
            await using var tx = c.BeginTransaction();
            await c.ExecuteAsync($"DELETE {t.Sql};", transaction: tx);
            var cols = string.Join(", ", t.Cols.Select(x => x.Name));
            var vals = string.Join(", ", t.Cols.Select(x => "@" + x.Name));
            foreach (var dp in clean)
                await c.ExecuteAsync($"INSERT {t.Sql} ({cols}) VALUES ({vals});", dp, tx);
            await c.ExecuteAsync("INSERT xiq.AuditLog (Action, Entity, EntityId, AfterJson) VALUES (N'SaveRules', @T, 0, @N);",
                new { T = t.Sql, N = clean.Count.ToString() }, tx);
            await tx.CommitAsync(ct);
            rc.Invalidate();
            return Results.Ok(new { saved = clean.Count });
        });

        api.MapPut("/scales", async (Dictionary<string, string?> body, Db db, RuleCache rc) =>
        {
            body.TryGetValue("value", out var v);
            var list = string.Join("|", (v ?? "").Split(new[] { '|', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => int.TryParse(x.Replace("1:", ""), out var n) ? n : -1).Where(n => n > 0).Distinct().OrderBy(n => n));
            await using var c = await db.OpenAsync();
            await c.ExecuteAsync(@"
IF EXISTS (SELECT 1 FROM xiq.Settings WHERE [Key] = N'Scale.Standard') UPDATE xiq.Settings SET Value = @V WHERE [Key] = N'Scale.Standard';
ELSE INSERT xiq.Settings ([Key], Value) VALUES (N'Scale.Standard', @V);", new { V = list });
            rc.Invalidate();
            return Results.Ok(new { value = list });
        });

        // run drawing intelligence and the register checks again on every page
        api.MapPost("/rerun", async (Db db, RuleCache rc, PageService ps, StorageService st, ILogger<StorageService> log, CancellationToken ct) =>
        {
            rc.Invalidate();
            var rules = await rc.GetAsync(ct);
            await using var c = await db.OpenAsync(ct);
            var pages = (await c.QueryAsync<(int PageId, string Status, string? StateJson)>(@"
SELECT p.PageId, p.Status, r.StateJson FROM xiq.Pages p LEFT JOIN xiq.PageRaw r ON r.PageId = p.PageId ORDER BY p.PageId;")).ToList();
            var done = 0;
            foreach (var p in pages)
            {
                if (string.IsNullOrEmpty(p.StateJson) || System.Text.Json.Nodes.JsonNode.Parse(p.StateJson) is not System.Text.Json.Nodes.JsonObject state) continue;
                var facts = PageService.Facts(state);
                await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
                await ps.ApplyIntelAsync(c, tx, p.PageId, facts, rules);
                var gone = new List<string>();
                await PageService.SyncRegisterAsync(c, tx, p.PageId, p.Status, facts, gone);
                await tx.CommitAsync(ct);
                if (gone.Count > 0) WorkspaceApi.DeleteFiles(st, gone, log);
                done++;
            }
            return Results.Ok(new { pages = done });
        });
    }
}
