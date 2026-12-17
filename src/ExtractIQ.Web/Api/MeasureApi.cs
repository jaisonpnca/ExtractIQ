using System.Data;
using System.Globalization;
using System.Text.Json;
using Dapper;
using ExtractIQ.Web.Infrastructure;
using Microsoft.Data.SqlClient;

namespace ExtractIQ.Web.Api;

/// <summary>What is needed to measure the app: correct values (ground truth), search synonyms and benchmark runs.
/// Each list is replaced as a whole when it is saved. All three are sent to the browser with /api/config.</summary>
public static class MeasureApi
{
    // numbers arrive as JsonElement so that text where a number belongs gets a clear message instead of a binding error
    public sealed record TruthRow(string? File, JsonElement? Page, string? Field, string? Value);
    public sealed record SynonymRow(string? Term, List<string>? Alts);
    public sealed record BenchRow(string? Method, JsonElement? Pages, JsonElement? Minutes, JsonElement? Acc, JsonElement? Edits, string? Note);

    /// <summary>A number sent as a number or as text. Empty is null; ok is false when there is something that is not a number.</summary>
    private static (bool ok, decimal? v) Dec(JsonElement? e)
    {
        if (e is not { } x || x.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return (true, null);
        if (x.ValueKind == JsonValueKind.Number) return x.TryGetDecimal(out var d) ? (true, d) : (false, null);
        if (x.ValueKind == JsonValueKind.String)
        {
            var s = (x.GetString() ?? "").Trim().TrimEnd('%').Trim();
            if (s.Length == 0) return (true, null);
            return decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (true, d) : (false, null);
        }
        return (false, null);
    }

    /// <summary>The three lists, in the shape the browser uses. Called by /api/config.</summary>
    public static async Task<object> LoadAsync(SqlConnection c)
    {
        var truth = (await c.QueryAsync<(string FileName, int PageNo, string FieldName, string? Value)>(
                "SELECT FileName, PageNo, FieldName, Value FROM xiq.CorrectValues ORDER BY FileName, PageNo, FieldName;"))
            .Select(x => new { file = x.FileName, page = x.PageNo, field = x.FieldName, value = x.Value ?? "" })
            .ToList();
        var synonyms = (await c.QueryAsync<(string Term, string Alternatives)>(
                "SELECT Term, Alternatives FROM xiq.SearchSynonyms ORDER BY SortOrder, SearchSynonymId;"))
            .Select(x => new { term = x.Term, alts = Split(x.Alternatives) })
            .ToList();
        var bench = (await c.QueryAsync<(string Method, int Pages, decimal Minutes, decimal? FieldsCorrectPct, decimal? EditsPerPage, string? Note)>(
                "SELECT Method, Pages, Minutes, FieldsCorrectPct, EditsPerPage, Note FROM xiq.BenchmarkRuns ORDER BY SortOrder, BenchmarkRunId;"))
            .Select(x => new { method = x.Method, pages = x.Pages, minutes = x.Minutes, acc = x.FieldsCorrectPct, edits = x.EditsPerPage, note = x.Note ?? "" })
            .ToList();
        return new { truth, synonyms, bench };
    }

    private static List<string> Split(string? s) =>
        (s ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    public static void MapMeasureApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        // correct values: the whole set from one CSV (uploading again replaces it)
        api.MapPut("/truth", async (List<TruthRow> rows, Db db, CancellationToken ct) =>
        {
            var t = new DataTable();
            t.Columns.Add("FileName", typeof(string));
            t.Columns.Add("PageNo", typeof(int));
            t.Columns.Add("FieldName", typeof(string));
            t.Columns.Add("Value", typeof(string));
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                var file = (r.File ?? "").Trim();
                var field = (r.Field ?? "").Trim();
                var (pageOk, page) = Dec(r.Page);
                if (file.Length == 0 && field.Length == 0 && string.IsNullOrWhiteSpace(r.Value)) continue;   // empty line
                if (file.Length == 0) return Results.BadRequest(new { error = $"Row {i + 1}: File is required." });
                if (file.Length > 260) return Results.BadRequest(new { error = $"Row {i + 1}: File is longer than 260 characters." });
                if (!pageOk || page is null or < 1 or > int.MaxValue || page % 1 != 0) return Results.BadRequest(new { error = $"Row {i + 1}: Page must be a whole number from 1." });
                if (field.Length == 0) return Results.BadRequest(new { error = $"Row {i + 1}: Field is required." });
                if (field.Length > 100) return Results.BadRequest(new { error = $"Row {i + 1}: Field is longer than 100 characters." });
                var pageNo = (int)page.Value;
                if (!keys.Add($"{file}\u0001{pageNo}\u0001{field}"))
                    return Results.BadRequest(new { error = $"Row {i + 1}: {file} page {pageNo} has a second value for {field}." });
                t.Rows.Add(file, pageNo, field, r.Value ?? "");
            }

            await using var c = await db.OpenAsync(ct);
            await using var tx = c.BeginTransaction();
            await c.ExecuteAsync("DELETE xiq.CorrectValues;", transaction: tx);
            using (var bulk = new SqlBulkCopy(c, SqlBulkCopyOptions.Default, tx) { DestinationTableName = "xiq.CorrectValues", BatchSize = 5000 })
            {
                foreach (DataColumn col in t.Columns) bulk.ColumnMappings.Add(col.ColumnName, col.ColumnName);
                await bulk.WriteToServerAsync(t, ct);
            }
            await c.ExecuteAsync("INSERT xiq.AuditLog (Action, Entity, EntityId, AfterJson) VALUES (N'SaveCorrectValues', N'xiq.CorrectValues', 0, @N);",
                new { N = t.Rows.Count.ToString() }, tx);
            await tx.CommitAsync(ct);
            return Results.Ok(new { saved = t.Rows.Count });
        });

        api.MapDelete("/truth", async (Db db, CancellationToken ct) =>
        {
            await using var c = await db.OpenAsync(ct);
            await using var tx = c.BeginTransaction();
            var n = await c.ExecuteAsync("DELETE xiq.CorrectValues;", transaction: tx);
            await c.ExecuteAsync("INSERT xiq.AuditLog (Action, Entity, EntityId, AfterJson) VALUES (N'ClearCorrectValues', N'xiq.CorrectValues', 0, @N);",
                new { N = n.ToString() }, tx);
            await tx.CommitAsync(ct);
            return Results.Ok(new { removed = n });
        });

        // search synonyms: the whole list, in order
        api.MapPut("/synonyms", async (List<SynonymRow> rows, Db db, CancellationToken ct) =>
        {
            var clean = new List<(string Term, string Alts)>();
            var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rows.Count; i++)
            {
                var term = (rows[i].Term ?? "").Trim().ToUpperInvariant();
                var alts = (rows[i].Alts ?? []).Select(a => (a ?? "").Trim().ToUpperInvariant())
                    .Where(a => a.Length > 0 && a != term).Distinct().ToList();
                if (term.Length == 0 && alts.Count == 0) continue;   // empty row
                if (term.Length == 0) return Results.BadRequest(new { error = $"Row {i + 1}: the term is empty." });
                if (term.Length > 200) return Results.BadRequest(new { error = $"Row {i + 1}: the term is longer than 200 characters." });
                if (alts.Count == 0) return Results.BadRequest(new { error = $"Row {i + 1}: {term} has nothing it also matches." });
                if (alts.Any(a => a.Contains('|'))) return Results.BadRequest(new { error = $"Row {i + 1}: | can't be used in a synonym." });
                var joined = string.Join("|", alts);
                if (joined.Length > 800) return Results.BadRequest(new { error = $"Row {i + 1}: the synonyms of {term} are longer than 800 characters." });
                if (!terms.Add(term)) return Results.BadRequest(new { error = $"Row {i + 1}: {term} is listed twice." });
                clean.Add((term, joined));
            }

            await using var c = await db.OpenAsync(ct);
            await using var tx = c.BeginTransaction();
            await c.ExecuteAsync("DELETE xiq.SearchSynonyms;", transaction: tx);
            for (var i = 0; i < clean.Count; i++)
                await c.ExecuteAsync("INSERT xiq.SearchSynonyms (Term, Alternatives, SortOrder) VALUES (@Term, @Alts, @S);",
                    new { clean[i].Term, clean[i].Alts, S = i + 1 }, tx);
            await c.ExecuteAsync("INSERT xiq.AuditLog (Action, Entity, EntityId, AfterJson) VALUES (N'SaveSynonyms', N'xiq.SearchSynonyms', 0, @N);",
                new { N = clean.Count.ToString() }, tx);
            await tx.CommitAsync(ct);
            return Results.Ok(new { saved = clean.Count });
        });

        // benchmark runs: the whole list, in order
        api.MapPut("/benchmarks", async (List<BenchRow> rows, Db db, CancellationToken ct) =>
        {
            var clean = new List<object>();
            for (var i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                var method = (r.Method ?? "").Trim();
                var note = string.IsNullOrWhiteSpace(r.Note) ? null : r.Note.Trim();
                var (pOk, pages) = Dec(r.Pages);
                var (mOk, minutes) = Dec(r.Minutes);
                var (aOk, acc) = Dec(r.Acc);
                var (eOk, edits) = Dec(r.Edits);
                if (method.Length == 0 && pOk && mOk && pages is null && minutes is null) continue;   // empty row
                if (method.Length == 0) return Results.BadRequest(new { error = $"Row {i + 1}: the method is empty." });
                if (method.Length > 100) return Results.BadRequest(new { error = $"Row {i + 1}: the method is longer than 100 characters." });
                if (!pOk || pages is null or < 1 or > int.MaxValue || pages % 1 != 0) return Results.BadRequest(new { error = $"Row {i + 1}: Pages must be a whole number from 1." });
                if (!mOk || minutes is null or < 0 or > 9_999_999) return Results.BadRequest(new { error = $"Row {i + 1}: Minutes must be a number of 0 or more." });
                if (!aOk || acc is < 0 or > 100) return Results.BadRequest(new { error = $"Row {i + 1}: Fields correct must be a percentage from 0 to 100." });
                if (!eOk || edits is < 0 or > 9999) return Results.BadRequest(new { error = $"Row {i + 1}: Edits per page must be a number of 0 or more." });
                if (note is { Length: > 400 }) return Results.BadRequest(new { error = $"Row {i + 1}: the note is longer than 400 characters." });
                clean.Add(new { Method = method, Pages = (int)pages.Value, Minutes = Math.Round(minutes.Value, 2), Acc = acc is null ? (decimal?)null : Math.Round(acc.Value, 2), Edits = edits is null ? (decimal?)null : Math.Round(edits.Value, 2), Note = note, S = i + 1 });
            }

            await using var c = await db.OpenAsync(ct);
            await using var tx = c.BeginTransaction();
            await c.ExecuteAsync("DELETE xiq.BenchmarkRuns;", transaction: tx);
            foreach (var row in clean)
                await c.ExecuteAsync(@"INSERT xiq.BenchmarkRuns (Method, Pages, Minutes, FieldsCorrectPct, EditsPerPage, Note, SortOrder)
VALUES (@Method, @Pages, @Minutes, @Acc, @Edits, @Note, @S);", row, tx);
            await c.ExecuteAsync("INSERT xiq.AuditLog (Action, Entity, EntityId, AfterJson) VALUES (N'SaveBenchmarks', N'xiq.BenchmarkRuns', 0, @N);",
                new { N = clean.Count.ToString() }, tx);
            await tx.CommitAsync(ct);
            return Results.Ok(new { saved = clean.Count });
        });
    }
}
