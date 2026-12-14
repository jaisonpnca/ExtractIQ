using System.Globalization;
using System.Text.RegularExpressions;

namespace ExtractIQ.Web.Services;

/// <summary>Values of one page that drawing intelligence looks at.</summary>
public sealed class PageFacts
{
    public string? DrawingNumber { get; init; }
    public string? Title { get; init; }
    public string? Revision { get; init; }
    public string? Stage { get; init; }
    public string? Scale { get; init; }
    public string? RevTableLatest { get; init; }
}

public sealed record ServerFlag(string Code, string? Field, string Message);

/// <summary>What drawing intelligence worked out. Property names are the ones the browser reads.</summary>
public sealed class IntelResult
{
    public int? NumberFormatId { get; set; }
    public string? NumberFormat { get; set; }
    public string? Project { get; set; }
    public string? Discipline { get; set; }
    public string? DisciplineName { get; set; }
    public string? DisciplineFromTitle { get; set; }
    public string? Zone { get; set; }
    public string? Series { get; set; }
    public int? Sheet { get; set; }
    public string? Suffix { get; set; }
    public string? SheetType { get; set; }
    public string? SheetTypeName { get; set; }
    public List<string> Levels { get; set; } = [];
    public List<string> Towers { get; set; } = [];
    public string? Scale { get; set; }
    public int? ScaleDen { get; set; }
    public bool Nts { get; set; }
    public string? Stage { get; set; }
    public string? StageName { get; set; }
    public string? RevPrefix { get; set; }
    public int? RevNumber { get; set; }
    public int? RevRank { get; set; }
    public string? RevTableLatest { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public List<ServerFlag> Flags { get; } = [];
}

public sealed class IntelService
{
    private static readonly RegexOptions O = RegexOptions.CultureInvariant;

    private static readonly Regex LevelRx = new(
        @"\b(?:LEVELS?|LVL)\s*[-.:]?\s*((?:B\d{1,2}|P\d{1,2}|M\d?(?![A-Z0-9])|G(?![A-Z0-9])|\d{1,3})(?:\s*(?:-|TO|&|,|AND)\s*(?:B\d{1,2}|P\d{1,2}|M\d?(?![A-Z0-9])|G(?![A-Z0-9])|\d{1,3}))*)", O);
    private static readonly Regex LevelSplitRx = new(@"\s*(?:,|&|\bAND\b)\s*", O);
    private static readonly Regex RangeSplitRx = new(@"\s*(?:-|\bTO\b)\s*", O);
    private static readonly Regex LShortRx = new(@"\bL-?(\d{1,3})\b", O);
    private static readonly Regex GroundRx = new(@"\bGROUND\s+FLOOR\b", O);
    private static readonly Regex BasementRx = new(@"\bBASEMENT\s*-?\s*(\d{1,2})\b", O);
    private static readonly Regex RoofRx = new(@"\bROOF\b", O);
    private static readonly Regex MezzRx = new(@"\bMEZZANINE\b", O);
    private static readonly Regex PodiumRx = new(@"\bPODIUM\s*-?\s*(\d{1,2})\b", O);
    private static readonly Regex TowerRx = new(@"\bTOWER\s*-?\s*0?(\d{1,2})\b", O);
    private static readonly Regex TShortRx = new(@"\bT\s?0?(\d{1,2})\b", O);
    private static readonly Regex ZoneTowerRx = new(@"^T0?(\d{1,2})$", O);
    private static readonly Regex RevCodeRx = new(@"^([A-Z]{0,2})[-.]?(\d{1,3})$", O);
    private static readonly Regex RevLetterRx = new(@"^[A-Z]$", O);
    private static readonly Regex ScaleRx = new(@"1\s*:\s*(\d{1,5})", O);
    private static readonly Regex NtsRx = new(@"\b(NTS|N\.T\.S\.?|NOT\s+TO\s+SCALE)\b", O);
    private static readonly Regex AsShownRx = new(@"\bAS\s+SHOWN\b|\bAS\s+INDICATED\b", O);
    private static readonly Regex SpaceRx = new(@"\s+", O);

    public static string Norm(string? s) => SpaceRx.Replace((s ?? "").ToUpperInvariant(), " ").Trim();

    /// <summary>Revision order: P03 → stage of P (1) × 1000 + 3. C01 comes after P09. Letters A..Z count 1..26.</summary>
    public static (string? Prefix, int? Number, int? Rank) RevRank(string? rev, RuleSet rules)
    {
        var r = Norm(rev);
        if (r.Length == 0) return (null, null, null);
        var m = RevCodeRx.Match(r);
        if (m.Success)
        {
            var pre = m.Groups[1].Value;
            var n = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            var stage = rules.RevPrefixes.TryGetValue(pre, out var p) ? p.StageRank : 1;
            return (pre, n, stage * 1000 + n);
        }
        if (RevLetterRx.IsMatch(r))
        {
            var n = r[0] - 'A' + 1;
            return ("", n, 1000 + n);
        }
        return (null, null, null);
    }

    public static List<string> Levels(string? title)
    {
        var t = " " + Norm(title) + " ";
        var outp = new List<string>();
        void Add(string x) { if (!outp.Contains(x)) outp.Add(x); }
        static string Pad(string x) => int.TryParse(x, out var n) ? n.ToString("00", CultureInfo.InvariantCulture) : x;

        foreach (Match m in LevelRx.Matches(t))
        {
            foreach (var part in LevelSplitRx.Split(m.Groups[1].Value))
            {
                var r = RangeSplitRx.Split(part.Trim());
                if (r.Length == 2 && int.TryParse(r[0], out var a) && int.TryParse(r[1], out var b) && b >= a && b - a <= 200)
                {
                    for (var i = a; i <= b; i++) Add(i.ToString("00", CultureInfo.InvariantCulture));
                }
                else
                {
                    foreach (var x in r)
                    {
                        var y = x.Trim();
                        if (y.Length > 0) Add(Pad(y));
                    }
                }
            }
        }
        foreach (Match m in LShortRx.Matches(t)) Add(Pad(m.Groups[1].Value));
        if (GroundRx.IsMatch(t)) Add("G");
        foreach (Match m in BasementRx.Matches(t)) Add("B" + int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        if (RoofRx.IsMatch(t)) Add("RF");
        if (MezzRx.IsMatch(t)) Add("M");
        foreach (Match m in PodiumRx.Matches(t)) Add("P" + int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        return outp;
    }

    public static List<string> Towers(string? title, string? zone)
    {
        var t = Norm(title);
        var outp = new List<string>();
        void Add(string n) { var x = "T" + int.Parse(n, CultureInfo.InvariantCulture).ToString("00", CultureInfo.InvariantCulture); if (!outp.Contains(x)) outp.Add(x); }
        foreach (Match m in TowerRx.Matches(t)) Add(m.Groups[1].Value);
        foreach (Match m in TShortRx.Matches(t)) Add(m.Groups[1].Value);
        var z = ZoneTowerRx.Match(Norm(zone));
        if (z.Success) Add(z.Groups[1].Value);
        return outp;
    }

    public IntelResult Analyze(PageFacts f, RuleSet rules)
    {
        var res = new IntelResult();
        var dn = Norm(f.DrawingNumber);
        var title = Norm(f.Title);

        // 1. drawing number parts
        if (dn.Length > 0)
        {
            foreach (var nf in rules.NumberFormats)
            {
                Match m;
                try { m = nf.Rx.Match(dn); }
                catch (RegexMatchTimeoutException) { continue; }   // a pattern from Settings that runs away is skipped, not waited for
                if (!m.Success) continue;
                string? G(string name) => m.Groups[name] is { Success: true } g && g.Value.Length > 0 ? g.Value : null;
                res.NumberFormatId = nf.Id;
                res.NumberFormat = nf.Name;
                res.Project = G("project");
                res.Discipline = G("discipline");
                res.Zone = G("zone");
                res.Series = G("series") ?? G("level");
                res.Sheet = int.TryParse(G("sheet"), out var sh) ? sh : null;
                res.Suffix = G("suffix");
                break;
            }
            if (res.NumberFormatId is null)
                res.Flags.Add(new ServerFlag("NUM_FORMAT", "Drawing Number", $"{f.DrawingNumber} does not fit any drawing number format in Settings > Drawing rules."));
        }

        // 2. discipline from the number, checked against the title
        res.DisciplineName = rules.DisciplineName(res.Discipline);
        if (title.Length > 0)
        {
            var fromTitle = rules.Disciplines.Where(d => d.Keys.Any(k => k.IsMatch(title))).ToList();
            if (fromTitle.Count > 0)
            {
                res.DisciplineFromTitle = fromTitle[0].Code;
                if (res.DisciplineName is not null && !fromTitle.Any(d => d.Name.Equals(res.DisciplineName, StringComparison.OrdinalIgnoreCase)))
                    res.Flags.Add(new ServerFlag("DISC_MISMATCH", "Title",
                        $"The number says {res.DisciplineName} ({res.Discipline}) but the title reads like {string.Join(" or ", fromTitle.Select(d => d.Name).Distinct())}."));
            }
        }

        // 3. sheet type from the title
        if (title.Length > 0)
        {
            var st = rules.SheetTypes.FirstOrDefault(s => s.Keys.Any(k => k.IsMatch(title)));
            if (st is not null) { res.SheetType = st.Code; res.SheetTypeName = st.Name; }
        }

        // 4. levels and towers
        res.Levels = Levels(f.Title);
        res.Towers = Towers(f.Title, res.Zone);

        // 5. scale
        var sc = Norm(f.Scale);
        if (sc.Length > 0)
        {
            res.Scale = f.Scale?.Trim();
            var m = ScaleRx.Match(sc);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var den))
            {
                res.ScaleDen = den;
                if (rules.StandardScales.Count > 0 && !rules.StandardScales.Contains(den))
                    res.Flags.Add(new ServerFlag("SCALE_CHECK", "Scale", $"Scale 1:{den} is not one of the standard scales."));
            }
            else if (NtsRx.IsMatch(sc)) res.Nts = true;
            else if (!AsShownRx.IsMatch(sc))
                res.Flags.Add(new ServerFlag("SCALE_CHECK", "Scale", $"Scale \"{f.Scale}\" could not be read as 1:n, NTS or AS SHOWN."));
        }

        // 6. revision order and stage
        var (pre, num, rank) = RevRank(f.Revision, rules);
        res.RevPrefix = pre;
        res.RevNumber = num;
        res.RevRank = rank;
        res.RevTableLatest = string.IsNullOrWhiteSpace(f.RevTableLatest) ? null : f.RevTableLatest.Trim();

        var stageText = Norm(f.Stage);
        if (stageText.Length > 0)
        {
            var sg = rules.Stages.FirstOrDefault(s => s.Keys.Any(k => k.IsMatch(stageText)));
            if (sg is not null)
            {
                res.Stage = sg.Code;
                res.StageName = sg.Name;
                if (!string.IsNullOrEmpty(pre) && rules.RevPrefixes.TryGetValue(pre, out var p))
                {
                    if (sg.ForConstruction && p.StageRank < 3)
                        res.Flags.Add(new ServerFlag("STAGE_REV", "Stage", $"Stage is {sg.Name} but revision {f.Revision} is a {p.Meaning.ToLowerInvariant()} code."));
                    else if (!sg.ForConstruction && p.StageRank >= 3)
                        res.Flags.Add(new ServerFlag("STAGE_REV", "Stage", $"Revision {f.Revision} is a {p.Meaning.ToLowerInvariant()} code but the stage is {sg.Name}."));
                }
            }
        }
        return res;
    }
}
