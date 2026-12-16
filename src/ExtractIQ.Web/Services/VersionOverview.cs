using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static ExtractIQ.Web.Services.VersionService;
using Version = ExtractIQ.Web.Services.VersionService.Version;

namespace ExtractIQ.Web.Services;

/// <summary>
/// The high-level reading of a comparison, for a person who does not read drawings every day: what changed, by kind
/// (room names, areas, levels, dimensions, notes), where on the sheet, and a few plain sentences. Worked out from the same
/// pieces of text as the exact list, but by place: a piece is the same when the same text sits at (nearly) the same spot.
/// No AI. Positions are mm from the top left of each version's own sheet.
/// </summary>
public static class VersionOverview
{
    sealed class Item
    {
        public string Type = "";   // added | removed | changed | moved
        public string Kind = "";
        public Piece? A, B;
    }

    static readonly Regex Ws = new(@"\s+", RegexOptions.Compiled);
    static string Key(string s) => Ws.Replace(s, " ").Trim().ToUpperInvariant();
    static string[] Toks(string s) => Key(s).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /* kinds of text on a drawing, in the order they are shown. A starter list, fixed here for now. */
    static readonly (string Key, string Name, string Hint)[] Kinds =
    [
        ("rooms",  "Room names and labels", "Names written on the drawing: rooms, equipment, labels"),
        ("areas",  "Areas",                 "Floor areas, such as 1069 m²"),
        ("levels", "Levels",                "Floor and slab heights, such as FFL -9.365"),
        ("dims",   "Dimensions",            "Sizes and distances in millimetres"),
        ("notes",  "Notes",                 "Sentences and numbered notes"),
        ("marks",  "Tags and marks",        "Short numbers and symbols: grid lines, tags, references"),
        ("title",  "Title block text",      "Other text in the title block (the box with the drawing number)")
    ];
    static readonly Regex RxArea = new(@"\d\s*M ?[2²](\s|$)|\bSQ\.? ?(M|FT)\b|\bSQM\b|\bSQFT\b", RegexOptions.Compiled);
    static readonly Regex RxLevel = new(@"\b(FFL|SSL|SFL|FCL|TOC|TOS|TOW|TOP)\b|[+-] ?\d+\.\d{2,3}\b", RegexOptions.Compiled);
    static readonly Regex RxDim = new(@"^[ØR]? ?\d{3,6}([.,]\d+)?( ?MM)?$|^\d+([.,]\d+)? ?MM$", RegexOptions.Compiled);
    static readonly Regex RxNoteNo = new(@"^\d{1,2}[.)] ?[A-Z]", RegexOptions.Compiled);
    static readonly Regex RxPlot = new(@"^(FOLD ?)+[\d ]*$|^\d{1,2}:\d{2}(:\d{2})?( ?[AP]M)?$|^[AP]M$", RegexOptions.Compiled);
    static readonly Regex RxWord = new(@"[A-Z]{2,}", RegexOptions.Compiled);

    static string KindOf(Piece p)
    {
        if (p.Zone == "Title block") return "title";
        var t = Key(p.Text);
        if (RxPlot.IsMatch(t)) return "marks";   // fold marks and plot stamps of the printout
        if (RxArea.IsMatch(t)) return "areas";
        if (RxLevel.IsMatch(t)) return "levels";
        if (RxDim.IsMatch(t)) return "dims";
        if (t.Split(' ').Length >= 6 || RxNoteNo.IsMatch(t)) return "notes";
        if (RxWord.IsMatch(t)) return "rooms";
        return "marks";
    }

    static readonly string[] Order = ["changed", "removed", "added", "moved"];
    static double Sq(double v) => v * v;
    /// <summary>Distance in mm between a piece of the earlier sheet (shifted by the offset between the sheets) and one of the later sheet:
    /// the nearer of corner to corner and middle to middle, so centred and left-aligned text both work.</summary>
    static double Dist(Piece a, Piece b, double dx, double dy)
    {
        var d1 = Math.Sqrt(Sq(a.X + dx - b.X) + Sq(a.Y + dy - b.Y));
        var d2 = Math.Sqrt(Sq((a.X + a.X1) / 2 + dx - (b.X + b.X1) / 2) + Sq((a.Y + a.Y1) / 2 + dy - (b.Y + b.Y1) / 2));
        return Math.Min(d1, d2);
    }
    /// <summary>Gap between the boxes of two pieces (0 when they touch or overlap).</summary>
    static double Gap(Piece a, Piece b, double dx, double dy)
    {
        var gx = Math.Max(0, Math.Max(b.X - (a.X1 + dx), a.X + dx - b.X1));
        var gy = Math.Max(0, Math.Max(b.Y - (a.Y1 + dy), a.Y + dy - b.Y1));
        return Math.Sqrt(gx * gx + gy * gy);
    }

    /// <summary>Pairs the nearest first. ok decides whether two pieces may pair at that distance.</summary>
    static List<(Piece a, Piece b)> Pair(List<Piece> la, List<Piece> lb, double dx, double dy, Func<Piece, Piece, double, bool> ok)
    {
        var cand = new List<(double d, int i, int j)>();
        for (var i = 0; i < la.Count; i++)
            for (var j = 0; j < lb.Count; j++)
            {
                var d = Dist(la[i], lb[j], dx, dy);
                if (ok(la[i], lb[j], d)) cand.Add((d, i, j));
            }
        cand.Sort((x, y) => x.d.CompareTo(y.d));
        var ua = new bool[la.Count]; var ub = new bool[lb.Count]; var res = new List<(Piece, Piece)>();
        foreach (var (_, i, j) in cand) { if (ua[i] || ub[j]) continue; ua[i] = ub[j] = true; res.Add((la[i], lb[j])); }
        var ra = la.Where((_, i) => !ua[i]).ToList(); var rb = lb.Where((_, j) => !ub[j]).ToList();
        la.Clear(); la.AddRange(ra); lb.Clear(); lb.AddRange(rb);
        return res;
    }

    static double Median(List<double> v) { if (v.Count == 0) return 0; v.Sort(); return v[v.Count / 2]; }

    public static JsonObject Build(Version a, Version b, List<Piece> pa, List<Piece> pb, JsonObject cmp)
    {
        double W = (double)(b.WidthMm ?? 1000), H = (double)(b.HeightMm ?? 1000);

        // the shift between the two sheets: from text that is on each sheet exactly once
        var ka = pa.GroupBy(p => Key(p.Text)).ToDictionary(g => g.Key, g => g.ToList());
        var kb = pb.GroupBy(p => Key(p.Text)).ToDictionary(g => g.Key, g => g.ToList());
        var sx = new List<double>(); var sy = new List<double>();
        foreach (var (k, la) in ka)
            if (la.Count == 1 && la[0].Zone != "Title block" && kb.TryGetValue(k, out var lb) && lb.Count == 1) { sx.Add(lb[0].X - la[0].X); sy.Add(lb[0].Y - la[0].Y); }
        double dx = sx.Count >= 20 ? Median(sx) : 0, dy = sy.Count >= 20 ? Median(sy) : 0;

        // 1. the same text at (nearly) the same place is no change; the same text somewhere else has moved
        const double Same = 30;
        var items = new List<Item>(); var remA = new List<Piece>(); var addB = new List<Piece>();
        foreach (var k in ka.Keys.Union(kb.Keys).ToList())
        {
            var la = ka.TryGetValue(k, out var x) ? new List<Piece>(x) : []; var lb = kb.TryGetValue(k, out var y) ? new List<Piece>(y) : [];
            if (la.Count > 0 && lb.Count > 0)
            {
                Pair(la, lb, dx, dy, (_, _, d) => d <= Same);
                if (la.Count > 0 && lb.Count > 0)
                    foreach (var (p, q) in Pair(la, lb, dx, dy, (u, v, _) => KindOf(u) == KindOf(v) && KindOf(u) is "rooms" or "areas" or "levels" or "notes"))
                        items.Add(new Item { Type = "moved", Kind = KindOf(q), A = p, B = q });
            }
            remA.AddRange(la); addB.AddRange(lb);
        }

        // 2. the same words cut into pieces differently (another export) are no change: a piece whose words are all in the
        //    unmatched pieces next to it on the other sheet is left out
        static bool Covered(Piece p, IEnumerable<Piece> near)
        {
            var bag = near.SelectMany(n => Toks(n.Text)).GroupBy(t => t).ToDictionary(g => g.Key, g => g.Count());
            foreach (var t in Toks(p.Text)) { if (!bag.TryGetValue(t, out var n) || n == 0) return false; bag[t] = n - 1; }
            return true;
        }
        var covA = remA.Where(p => Covered(p, addB.Where(q => Gap(p, q, dx, dy) <= 5))).ToHashSet();
        var covB = addB.Where(q => Covered(q, remA.Where(p => Gap(p, q, dx, dy) <= 5))).ToHashSet();
        // both ways: "WATER TANK" beside a new "WATER TANK ROOM" is a real change, not another cut
        var noiseA = covA.Where(p => addB.Any(q => covB.Contains(q) && Gap(p, q, dx, dy) <= 5)).ToHashSet();
        var noiseB = covB.Where(q => remA.Any(p => covA.Contains(p) && Gap(p, q, dx, dy) <= 5)).ToHashSet();
        remA = remA.Where(p => !noiseA.Contains(p)).ToList(); addB = addB.Where(q => !noiseB.Contains(q)).ToList();

        // 3. a removed piece and an added piece of the same kind at the same place: the text there changed
        static double Jaccard(Piece p, Piece q)
        {
            var s1 = Toks(p.Text).ToHashSet(); var s2 = Toks(q.Text).ToHashSet();
            var u = s1.Union(s2).Count(); return u == 0 ? 0 : (double)s1.Intersect(s2).Count() / u;
        }
        foreach (var (p, q) in Pair(remA, addB, dx, dy, (u, v, d) =>
        {
            var k = KindOf(u); if (k != KindOf(v)) return false;
            return k switch { "notes" => d <= 6 || (d <= 40 && Jaccard(u, v) >= 0.5), "rooms" => d <= 4 || (d <= 12 && Jaccard(u, v) > 0), "areas" or "levels" => d <= 8, _ => d <= 5 };
        }))
            items.Add(new Item { Type = "changed", Kind = KindOf(q), A = p, B = q });
        items.AddRange(remA.Select(p => new Item { Type = "removed", Kind = KindOf(p), A = p }));
        items.AddRange(addB.Select(q => new Item { Type = "added", Kind = KindOf(q), B = q }));

        // groups by kind; the same change in several places is one row with every place
        static JsonArray Box(Piece p) => new(p.X, p.Y, Math.Max(p.X1, p.X + 1), Math.Max(p.Y1, p.Y + 1));
        var groups = new JsonArray();
        var rowsByKind = new Dictionary<string, List<(string type, string a, string b, int n)>>();
        foreach (var (key, name, hint) in Kinds)
        {
            var its = items.Where(i => i.Kind == key).ToList(); if (its.Count == 0) continue;
            var rows = its.GroupBy(i => (i.Type, A: i.A is null ? "" : Key(i.A.Text), B: i.B is null ? "" : Key(i.B.Text)))
                .OrderBy(g => Array.IndexOf(Order, g.Key.Type)).ThenByDescending(g => g.Count())
                .ThenBy(g => g.First().B?.Y ?? g.First().A!.Y).ToList();
            rowsByKind[key] = rows.Select(g => (g.Key.Type, g.First().A?.Text ?? "", g.First().B?.Text ?? "", g.Count())).ToList();
            var jr = new JsonArray();
            foreach (var g in rows.Take(400))
            {
                var at = new JsonArray();
                foreach (var i in g.OrderBy(i => i.B?.Y ?? i.A!.Y).ThenBy(i => i.B?.X ?? i.A!.X).Take(60))
                {
                    var o = new JsonObject();
                    if (i.A is not null) o["a"] = Box(i.A);
                    if (i.B is not null) o["b"] = Box(i.B);
                    at.Add(o);
                }
                jr.Add(new JsonObject { ["type"] = g.Key.Type, ["a"] = g.First().A?.Text, ["b"] = g.First().B?.Text, ["n"] = g.Count(), ["at"] = at });
            }
            int n(string t) => its.Count(i => i.Type == t);
            groups.Add(new JsonObject
            {
                ["key"] = key, ["name"] = name, ["hint"] = hint, ["total"] = its.Count,
                ["changed"] = n("changed"), ["added"] = n("added"), ["removed"] = n("removed"), ["moved"] = n("moved"), ["rows"] = jr
            });
        }

        // where on the sheet: changes that sit together are one area (positions of the later sheet)
        const double Cell = 60;
        (double x0, double y0, double x1, double y1) Bx(Item i) => i.B is not null ? (i.B.X, i.B.Y, i.B.X1, i.B.Y1) : (i.A!.X + dx, i.A.Y + dy, i.A.X1 + dx, i.A.Y1 + dy);
        var cells = items.GroupBy(i => { var r = Bx(i); return ((int)Math.Floor((r.x0 + r.x1) / 2 / Cell), (int)Math.Floor((r.y0 + r.y1) / 2 / Cell)); })
            .ToDictionary(g => g.Key, g => g.ToList());
        var seen = new HashSet<(int, int)>(); var areas = new List<(int n, double x0, double y0, double x1, double y1, bool title, bool marks)>();
        foreach (var start in cells.Keys)
        {
            if (!seen.Add(start)) continue;
            var todo = new Queue<(int, int)>(); todo.Enqueue(start); var mem = new List<Item>();
            while (todo.Count > 0)
            {
                var (cx, cy) = todo.Dequeue(); mem.AddRange(cells[(cx, cy)]);
                for (var ix = -1; ix <= 1; ix++) for (var iy = -1; iy <= 1; iy++) { var nb = (cx + ix, cy + iy); if (cells.ContainsKey(nb) && seen.Add(nb)) todo.Enqueue(nb); }
            }
            var bs = mem.Select(Bx).ToList();
            areas.Add((mem.Count, Math.Max(0, bs.Min(r => r.x0) - 8), Math.Max(0, bs.Min(r => r.y0) - 8), Math.Min(W, bs.Max(r => r.x1) + 8), Math.Min(H, bs.Max(r => r.y1) + 8),
                mem.Count(i => i.Kind == "title") * 2 > mem.Count, mem.Count(i => i.Kind == "marks") * 2 > mem.Count));
        }
        string Place((int n, double x0, double y0, double x1, double y1, bool title, bool marks) r)
        {
            if (r.title) return "title block";
            if ((r.x1 - r.x0) * (r.y1 - r.y0) > 0.45 * W * H) return "most of the sheet";
            double cx = (r.x0 + r.x1) / 2 / W, cy = (r.y0 + r.y1) / 2 / H;
            var v = cy < 1 / 3.0 ? "top" : cy < 2 / 3.0 ? "middle" : "bottom"; var h = cx < 1 / 3.0 ? "left" : cx < 2 / 3.0 ? "centre" : "right";
            return v == "middle" && h == "centre" ? "centre" : v == "middle" ? h + " side" : v + " " + h;
        }
        var ja = new JsonArray();
        foreach (var r in areas.OrderByDescending(r => r.n).Take(12))
            ja.Add(new JsonObject { ["name"] = Place(r), ["n"] = r.n, ["box"] = new JsonArray(Math.Round(r.x0, 1), Math.Round(r.y0, 1), Math.Round(r.x1, 1), Math.Round(r.y1, 1)) });

        // how big the change is
        var fields = cmp["fields"] as JsonArray ?? new JsonArray(); var rev = cmp["revisions"] as JsonObject ?? new JsonObject();
        var drawn = items.Count(i => i.Kind != "title"); var total = items.Count;
        var share = (double)total / Math.Max(1, Math.Max(pa.Count, pb.Count));
        var identical = cmp["identical"] is JsonValue iv && iv.TryGetValue<bool>(out var ib) && ib;
        var revRows = ((rev["added"] as JsonArray)?.Count ?? 0) + ((rev["removed"] as JsonArray)?.Count ?? 0) + ((rev["changed"] as JsonArray)?.Count ?? 0);
        var level = identical || (total == 0 && fields.Count == 0 && revRows == 0) ? "None" : drawn == 0 ? "Title block only" : share < 0.02 ? "Minor" : share < 0.10 ? "Moderate" : "Major";

        // plain sentences
        static string Q(string? s) => "“" + (s ?? "").Trim() + "”";
        static string Pl(int n, string one, string many) => n.ToString(CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many);
        var sameRev = string.Equals((a.Revision ?? "").Trim(), (b.Revision ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
        string Name(Version v) => sameRev ? "copy " + v.Label : "revision " + (string.IsNullOrWhiteSpace(v.Revision) ? "–" : v.Revision.Trim());
        var pct = share * 100 < 1 && total > 0 ? "less than 1%" : "about " + Math.Round(share * 100).ToString(CultureInfo.InvariantCulture) + "%";
        var headline = level switch
        {
            "None" => $"Nothing changed between {Name(a)} and {Name(b)}: the values and the text on the sheet are the same.",
            "Title block only" => $"From {Name(a)} to {Name(b)} only the title block changed. The drawing itself is the same.",
            "Minor" => $"A small update from {Name(a)} to {Name(b)}: {Pl(drawn, "place", "places")} on the drawing changed ({pct} of its text).",
            "Moderate" => $"A moderate update from {Name(a)} to {Name(b)}: {Pl(drawn, "place", "places")} on the drawing changed ({pct} of its text).",
            _ => $"A large update from {Name(a)} to {Name(b)}: {Pl(drawn, "place", "places")} on the drawing changed ({pct} of its text)."
        };
        var points = new JsonArray();
        foreach (var r in (rev["added"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var bits = new List<string>();
            if (!string.IsNullOrWhiteSpace((string?)r["date"])) bits.Add("dated " + (string?)r["date"]);
            if (!string.IsNullOrWhiteSpace((string?)r["description"])) bits.Add("for " + Q((string?)r["description"]));
            if (!string.IsNullOrWhiteSpace((string?)r["by"])) bits.Add("by " + (string?)r["by"]);
            points.Add($"Revision {(string?)r["rev"]} was added to the revision table{(bits.Count > 0 ? ", " + string.Join(", ", bits) : "")}.");
        }
        var rr = (rev["removed"] as JsonArray)?.Count ?? 0; var rc = (rev["changed"] as JsonArray)?.Count ?? 0;
        if (rr > 0) points.Add($"{Pl(rr, "row was", "rows were")} taken out of the revision table.");
        if (rc > 0) points.Add($"{Pl(rc, "earlier row", "earlier rows")} of the revision table {(rc == 1 ? "was" : "were")} edited.");
        foreach (var f in fields.OfType<JsonObject>())
        {
            var name = (string?)f["field"]; string va = (string?)f["a"] ?? "", vb = (string?)f["b"] ?? "";
            if (name == "Revision" && !sameRev) continue;   // already said by the headline
            points.Add(va.Length == 0 ? $"{name} is now {Q(vb)} (it was empty)." : vb.Length == 0 ? $"{name} is now empty (it was {Q(va)})." : $"{name} changed from {Q(va)} to {Q(vb)}.");
        }
        foreach (var g in groups.OfType<JsonObject>())
        {
            var key = (string)g["key"]!; if (key == "title") continue;
            int c = (int)g["changed"]!, ad = (int)g["added"]!, rm = (int)g["removed"]!, mv = (int)g["moved"]!;
            var cnt = new List<string>();
            if (c > 0) cnt.Add($"{c} changed"); if (ad > 0) cnt.Add($"{ad} added"); if (rm > 0) cnt.Add($"{rm} removed"); if (mv > 0) cnt.Add($"{mv} moved");
            var ex = rowsByKind[key].OrderByDescending(r => r.n).ThenBy(r => Array.IndexOf(Order, r.type)).Take(3).Select(r =>
            {
                var times = r.n > 1 ? $" in {r.n} places" : "";
                return r.type switch
                {
                    "changed" => $"{Q(r.a)} became {Q(r.b)}{times}",
                    "removed" => $"{Q(r.a)} was removed{times}",
                    "added" => $"{Q(r.b)} was added{times}",
                    _ => $"{Q(r.b)} moved{times}"
                };
            }).ToList();
            points.Add($"{(string?)g["name"]}: {string.Join(", ", cnt)}." + (key == "marks" ? "" : $" For example {string.Join("; ", ex)}."));
        }
        var tb = groups.OfType<JsonObject>().FirstOrDefault(g => (string?)g["key"] == "title");
        if (tb is not null && (int)tb["total"]! > fields.Count + 3 * ((rev["added"] as JsonArray)?.Count ?? 0)) points.Add($"Other text in the title block changed in {Pl((int)tb["total"]!, "place", "places")}.");
        var top = areas.Where(r => !r.title && !r.marks && r.n >= 3).OrderByDescending(r => r.n).Take(2).Select(Place).Distinct().ToList();
        if (top.Count > 0)
            points.Add(top[0] == "most of the sheet" ? "The changes are spread over most of the sheet." : $"Most of the changes are in the {string.Join(" and the ", top)} of the sheet.");

        int nt(string t) => items.Count(i => i.Type == t);
        return new JsonObject
        {
            ["level"] = level, ["share"] = Math.Round(share, 4),
            ["counts"] = new JsonObject { ["total"] = total, ["drawing"] = drawn, ["changed"] = nt("changed"), ["added"] = nt("added"), ["removed"] = nt("removed"), ["moved"] = nt("moved") },
            ["headline"] = headline, ["points"] = points, ["groups"] = groups, ["areas"] = ja,
            ["shiftMm"] = new JsonArray(Math.Round(dx, 1), Math.Round(dy, 1))
        };
    }
}
