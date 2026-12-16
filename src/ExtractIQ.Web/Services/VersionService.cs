using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace ExtractIQ.Web.Services;

/// <summary>
/// Accepted versions (xiq.DrawingVersions) and the exact differences between two of them: fields, revision table rows and
/// the text on the sheet (added and removed, with where it sits). Worked out here, without AI: the result is also the package
/// an AI can be given later to explain the change (short snippets only, never the PDF).
/// </summary>
public static class VersionService
{
    public sealed class Version
    {
        public int VersionId { get; set; }
        public string DrawingNumber { get; set; } = "";
        public string? Revision { get; set; }
        public int? RevRank { get; set; }
        public int CopyNo { get; set; }
        public string? Title { get; set; }
        public string? StageCode { get; set; }
        public DateTime? IssueDate { get; set; }
        public string? FileName { get; set; }
        public string? BatchKey { get; set; }
        public DateTime AcceptedAtUtc { get; set; }
        public DateTime? WithdrawnAtUtc { get; set; }
        public decimal? WidthMm { get; set; }
        public decimal? HeightMm { get; set; }
        public string? FieldsJson { get; set; }
        public string? RevisionsJson { get; set; }
        public string ContentHash { get; set; } = "";
        public string? Words { get; set; }
        public int? PageNo { get; set; }
        public bool HasPdf { get; set; }
        public string Label => $"{(string.IsNullOrWhiteSpace(Revision) ? "–" : Revision)}.{CopyNo}";
    }

    const string Cols = @"VersionId, DrawingNumber, Revision, RevRank, CopyNo, Title, StageCode, IssueDate, FileName, BatchKey, AcceptedAtUtc,
        WithdrawnAtUtc, WidthMm, HeightMm, FieldsJson, RevisionsJson, ContentHash, PageNo,
        CAST(CASE WHEN StoragePath IS NOT NULL AND StoragePath <> N'' THEN 1 ELSE 0 END AS bit) AS HasPdf";

    public static async Task<Version?> LoadAsync(SqlConnection c, SqlTransaction? tx, int id, bool words) =>
        await c.QueryFirstOrDefaultAsync<Version>(
            $"SELECT {Cols}{(words ? ", CAST(DECOMPRESS(WordsJson) AS nvarchar(max)) AS Words" : "")} FROM xiq.DrawingVersions WHERE VersionId = @Id;",
            new { Id = id }, tx);

    /* ---------- text on the sheet as short pieces with their place ---------- */
    public sealed record Piece(string Text, string Zone, double X, double Y, double X1 = 0, double Y1 = 0);

    /// <summary>Letter-spaced text ("T e l", "w w w . p n c a . c o m") read as words: three or more single characters in a row are one word.</summary>
    static string Unspace(IEnumerable<string> words)
    {
        var res = new List<string>(); var run = new List<string>();
        void Flush() { if (run.Count >= 3) res.Add(string.Concat(run)); else res.AddRange(run); run.Clear(); }
        foreach (var w in words) { if (w.Length == 1) run.Add(w); else { Flush(); res.Add(w); } }
        Flush();
        return string.Join(" ", res).Trim();
    }

    static readonly Regex Ws = new(@"\s+", RegexOptions.Compiled);
    static string Key(string s) => Ws.Replace(s, " ").Trim().ToUpperInvariant();

    /// <summary>Words grouped into pieces of text: the words of one line that sit close together. Positions in mm from the top left.</summary>
    public static List<Piece> Pieces(Version v)
    {
        var res = new List<Piece>();
        if (string.IsNullOrEmpty(v.Words)) return res;
        double W = (double)(v.WidthMm ?? 1000), H = (double)(v.HeightMm ?? 1000);
        var tb = TitleBlock(v);
        var ws = new List<(string t, double x0, double y0, double x1, double y1, bool rot)>();
        try
        {
            if (JsonNode.Parse(v.Words) is not JsonArray arr) return res;
            foreach (var n in arr)
            {
                if (n is not JsonObject o) continue;
                var t = (string?)o["t"]; if (string.IsNullOrWhiteSpace(t)) continue;
                double g(string k) => o[k] is JsonValue jv && jv.TryGetValue<double>(out var d) ? d : 0;
                var a = Math.Abs(g("a"));
                ws.Add((t, g("x0") * W, g("y0") * H, g("x1") * W, g("y1") * H, a > 45 && a < 135));
            }
        }
        catch (JsonException) { return res; }

        string Zone(double x, double y) => tb is null ? "Sheet" : x >= tb[0] && x <= tb[2] && y >= tb[1] && y <= tb[3] ? "Title block" : "Drawing";
        void Add(List<(string t, double x0, double y0, double x1, double y1, bool rot)> g)
        {
            var text = Unspace(g.Select(w => w.t.Trim()).Where(t => t.Length > 0)); if (text.Length == 0) return;
            double x = g.Min(w => w.x0), y = g.Min(w => w.y0), x1 = g.Max(w => w.x1), y1 = g.Max(w => w.y1), cx = (x + x1) / 2, cy = (y + y1) / 2;
            res.Add(new Piece(text, Zone(cx, cy), Math.Round(x, 1), Math.Round(y, 1), Math.Round(x1, 1), Math.Round(y1, 1)));
        }

        // turned text: one piece per word
        foreach (var w in ws.Where(w => w.rot)) Add([w]);
        // level text: lines by height, then pieces split at wide gaps
        var flat = ws.Where(w => !w.rot).OrderBy(w => (w.y0 + w.y1) / 2).ThenBy(w => w.x0).ToList();
        var rows = new List<List<(string t, double x0, double y0, double x1, double y1, bool rot)>>();
        foreach (var w in flat)
        {
            double cy = (w.y0 + w.y1) / 2, h = Math.Max(0.5, w.y1 - w.y0);
            var row = rows.LastOrDefault(r => Math.Abs((r[0].y0 + r[0].y1) / 2 - cy) < h * 0.5);
            if (row is null) rows.Add([w]); else row.Add(w);
        }
        foreach (var row in rows)
        {
            var seg = new List<(string t, double x0, double y0, double x1, double y1, bool rot)>();
            foreach (var w in row.OrderBy(w => w.x0))
            {
                var h = Math.Max(0.5, w.y1 - w.y0);
                if (seg.Count > 0 && w.x0 - seg[^1].x1 > Math.Max(2.5, 1.5 * h)) { Add(seg); seg = []; }
                seg.Add(w);
            }
            if (seg.Count > 0) Add(seg);
        }
        return res;
    }

    /// <summary>The area of the title block in mm: around the boxes the fields were read from (null when no boxes).</summary>
    static double[]? TitleBlock(Version v)
    {
        double W = (double)(v.WidthMm ?? 1000), H = (double)(v.HeightMm ?? 1000);
        double x0 = 2, y0 = 2, x1 = -1, y1 = -1;
        foreach (var f in Arr(v.FieldsJson))
        {
            double? n(string k) => f[k] is JsonValue jv && jv.TryGetValue<double>(out var d) ? d : null;
            if (n("X0") is not double a || n("Y0") is not double b || n("X1") is not double c2 || n("Y1") is not double d2) continue;
            x0 = Math.Min(x0, a); y0 = Math.Min(y0, b); x1 = Math.Max(x1, c2); y1 = Math.Max(y1, d2);
        }
        if (x1 < 0) return null;
        const double pad = 0.02;
        return [Math.Max(0, x0 - pad) * W, Math.Max(0, y0 - pad) * H, Math.Min(1, x1 + pad) * W, Math.Min(1, y1 + pad) * H];
    }

    static List<JsonObject> Arr(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonNode.Parse(json) is JsonArray a ? a.OfType<JsonObject>().ToList() : []; } catch (JsonException) { return []; }
    }

    static string FieldText(JsonObject f)
    {
        var v = (string?)f["Value"];
        if (!string.IsNullOrEmpty(v)) return v;
        var vs = (string?)f["ValuesJson"];
        if (string.IsNullOrEmpty(vs)) return "";
        try { return JsonNode.Parse(vs) is JsonArray a ? string.Join(" | ", a.Select(x => x?.ToString())) : vs; } catch (JsonException) { return vs; }
    }

    static string RevKey(string? r) => Regex.Replace(Ws.Replace(r ?? "", "").ToUpperInvariant(), @"^([A-Z]*)0*(\d+)$", "$1$2");

    /* ---------- compare ---------- */
    /// <summary>The differences from version a (older) to version b (newer). limit caps the lists of text pieces (counts are always full).</summary>
    public static JsonObject Compare(Version a, Version b, int limit = 400, bool overview = true)
    {
        var o = new JsonObject
        {
            ["drawingNumber"] = b.DrawingNumber,
            ["a"] = Meta(a),
            ["b"] = Meta(b),
            ["identical"] = a.ContentHash == b.ContentHash
        };

        // fields (the revision table is compared row by row below)
        var fa = Arr(a.FieldsJson).Where(f => (string?)f["FieldName"] != "Revision History").ToDictionary(f => (string?)f["FieldName"] ?? "", FieldText);
        var fb = Arr(b.FieldsJson).Where(f => (string?)f["FieldName"] != "Revision History").ToDictionary(f => (string?)f["FieldName"] ?? "", FieldText);
        var fields = new JsonArray();
        foreach (var k in fa.Keys.Union(fb.Keys))
        {
            fa.TryGetValue(k, out var va); fb.TryGetValue(k, out var vb);
            if (Key(va ?? "") != Key(vb ?? "")) fields.Add(new JsonObject { ["field"] = k, ["a"] = va ?? "", ["b"] = vb ?? "" });
        }
        o["fields"] = fields;

        // revision table rows, matched by revision code
        static JsonObject Row(JsonObject r) => new()
        {
            ["rev"] = (string?)r["RevCode"], ["date"] = (string?)r["DatePrinted"], ["description"] = (string?)r["Description"], ["by"] = (string?)r["ByText"]
        };
        var ra = Arr(a.RevisionsJson).GroupBy(r => RevKey((string?)r["RevCode"])).ToDictionary(g => g.Key, g => g.First());
        var rb = Arr(b.RevisionsJson).GroupBy(r => RevKey((string?)r["RevCode"])).ToDictionary(g => g.Key, g => g.First());
        var added = new JsonArray(); var removed = new JsonArray(); var changed = new JsonArray();
        foreach (var (k, r) in rb) if (!ra.ContainsKey(k)) added.Add(Row(r));
        foreach (var (k, r) in ra) if (!rb.ContainsKey(k)) removed.Add(Row(r));
        foreach (var (k, r) in rb)
            if (ra.TryGetValue(k, out var r0))
            {
                var x = Row(r0); var y = Row(r);
                if (new[] { "date", "description", "by" }.Any(f => Key((string?)x[f] ?? "") != Key((string?)y[f] ?? "")))
                    changed.Add(new JsonObject { ["rev"] = (string?)r["RevCode"], ["a"] = x, ["b"] = y });
            }
        o["revisions"] = new JsonObject { ["added"] = added, ["removed"] = removed, ["changed"] = changed };

        // text on the sheet, word by word: the same text split into pieces differently (another sheet size, another export) is no change.
        // A piece is listed when it holds a word that the other version has fewer times; words lists those words.
        var pa = Pieces(a); var pb = Pieces(b);
        static string[] Toks(string t) => Key(t).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        static Dictionary<string, int> Bag(List<Piece> ps) => ps.SelectMany(p => Toks(p.Text)).GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        var ba = Bag(pa); var bb = Bag(pb);
        static Dictionary<string, int> More(Dictionary<string, int> x, Dictionary<string, int> y) =>
            x.Select(k => (k.Key, n: k.Value - y.GetValueOrDefault(k.Key))).Where(k => k.n > 0).ToDictionary(k => k.Key, k => k.n);
        static List<(Piece p, List<string> w)> Hits(List<Piece> ps, Dictionary<string, int> extra)
        {
            var left = new Dictionary<string, int>(extra); var res = new List<(Piece, List<string>)>();
            foreach (var p in ps.OrderBy(p => p.Zone == "Title block" ? 0 : 1).ThenBy(p => p.Y).ThenBy(p => p.X))
            {
                var w = new List<string>();
                foreach (var t in Toks(p.Text)) if (left.TryGetValue(t, out var n) && n > 0) { left[t] = n - 1; w.Add(t); }
                if (w.Count > 0) res.Add((p, w));
            }
            return res;
        }
        var tAddW = Hits(pb, More(bb, ba)); var tRemW = Hits(pa, More(ba, bb));
        var tAdd = tAddW.Select(x => x.p).ToList(); var tRem = tRemW.Select(x => x.p).ToList();
        JsonArray List(List<(Piece p, List<string> w)> ps) => new(ps.Take(limit)
            .Select(x => (JsonNode)new JsonObject { ["text"] = x.p.Text, ["words"] = string.Join(" ", x.w), ["zone"] = x.p.Zone, ["xMm"] = x.p.X, ["yMm"] = x.p.Y }).ToArray());
        JsonObject Zones(List<Piece> ps) { var z = new JsonObject(); foreach (var g in ps.GroupBy(p => p.Zone)) z[g.Key] = g.Count(); return z; }
        o["text"] = new JsonObject
        {
            ["addedCount"] = tAdd.Count, ["removedCount"] = tRem.Count,
            ["addedByZone"] = Zones(tAdd), ["removedByZone"] = Zones(tRem),
            ["piecesA"] = pa.Count, ["piecesB"] = pb.Count,
            ["wordsAdded"] = tAddW.Sum(x => x.w.Count), ["wordsRemoved"] = tRemW.Sum(x => x.w.Count),
            ["added"] = List(tAddW), ["removed"] = List(tRemW)
        };

        // one line
        var parts = new List<string>();
        if ((bool)o["identical"]!) parts.Add("Identical");
        else
        {
            foreach (var f in fields.OfType<JsonObject>()) parts.Add($"{(string?)f["field"]} changed");
            if (added.Count > 0) parts.Add($"{added.Count} revision row{(added.Count == 1 ? "" : "s")} added ({string.Join(", ", added.Select(r => (string?)r!["rev"]))})");
            if (removed.Count > 0) parts.Add($"{removed.Count} revision row{(removed.Count == 1 ? "" : "s")} removed");
            if (changed.Count > 0) parts.Add($"{changed.Count} revision row{(changed.Count == 1 ? "" : "s")} changed");
            if (tAdd.Count + tRem.Count > 0) parts.Add($"text: {tAdd.Count} piece{(tAdd.Count == 1 ? "" : "s")} with added words, {tRem.Count} with removed words");
            if (parts.Count == 0) parts.Add("No change in values or text (layout or file details only)");
        }
        o["summary"] = string.Join(" · ", parts);
        if (overview) o["overview"] = VersionOverview.Build(a, b, pa, pb, o);
        return o;
    }

    static JsonObject Meta(Version v) => new()
    {
        ["versionId"] = v.VersionId, ["label"] = v.Label, ["revision"] = v.Revision, ["copy"] = v.CopyNo, ["title"] = v.Title,
        ["stage"] = v.StageCode, ["issueDate"] = v.IssueDate?.ToString("yyyy-MM-dd"), ["file"] = v.FileName, ["batch"] = v.BatchKey,
        ["acceptedUtc"] = v.AcceptedAtUtc, ["withdrawn"] = v.WithdrawnAtUtc is not null,
        ["widthMm"] = v.WidthMm, ["heightMm"] = v.HeightMm, ["pageNo"] = v.PageNo ?? 1, ["hasPdf"] = v.HasPdf
    };

    /// <summary>Works out and stores the change from the previous version for versions that do not have it yet (new ones, or ones
    /// added by the database patch). Never fails the caller: a version without a stored change is worked out again next time.</summary>
    public static async Task FillChangesAsync(SqlConnection c, SqlTransaction? tx, string? drawingNumber = null, int? pageId = null)
    {
        var todo = (await c.QueryAsync<(int Id, int? Prev)>(@"
SELECT VersionId, PrevVersionId FROM xiq.DrawingVersions
WHERE ChangeJson IS NULL AND (@Dwg IS NULL OR DrawingNumber = @Dwg) AND (@Page IS NULL OR (PageId = @Page AND WithdrawnAtUtc IS NULL));",
            new { Dwg = drawingNumber, Page = pageId }, tx)).ToList();
        foreach (var (id, prev) in todo)
        {
            string json;
            try
            {
                if (prev is null) json = """{"first":true,"summary":"First version"}""";
                else
                {
                    var a = await LoadAsync(c, tx, prev.Value, true); var b = await LoadAsync(c, tx, id, true);
                    if (a is null || b is null) continue;
                    var d = Compare(a, b, 100, overview: false);
                    d.Remove("a"); d.Remove("b");
                    d["comparedWith"] = a.Label;
                    json = d.ToJsonString();
                }
            }
            catch (Exception) { continue; }
            await c.ExecuteAsync("UPDATE xiq.DrawingVersions SET ChangeJson = @J WHERE VersionId = @Id AND ChangeJson IS NULL;", new { J = json, Id = id }, tx);
        }
    }
}
