using System.Text.RegularExpressions;
using Dapper;
using ExtractIQ.Web.Infrastructure;

namespace ExtractIQ.Web.Services;

public sealed record NumberFormatRule(int Id, string Name, Regex Rx, int Priority);
public sealed record KeywordRule(string Code, string Name, Regex[] Keys, int Priority);
public sealed record StageRule(string Code, string Name, Regex[] Keys, int StageRank, bool ForConstruction);
public sealed record CheckRule(string Code, string Severity, int Rank, string Note, string Stage, bool Active);

/// <summary>The drawing intelligence rules, read from the database once and kept until they are edited.</summary>
public sealed class RuleSet
{
    public List<NumberFormatRule> NumberFormats { get; init; } = [];
    public List<KeywordRule> Disciplines { get; init; } = [];
    public List<KeywordRule> SheetTypes { get; init; } = [];
    public List<StageRule> Stages { get; init; } = [];
    public Dictionary<string, (string Meaning, int StageRank)> RevPrefixes { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, CheckRule> Checks { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<int> StandardScales { get; init; } = [];

    public string? DisciplineName(string? code) =>
        code is null ? null : Disciplines.FirstOrDefault(d => d.Code.Equals(code, StringComparison.OrdinalIgnoreCase))?.Name;
}

public sealed class RuleCache
{
    private readonly Db _db;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private RuleSet? _current;

    public RuleCache(Db db) => _db = db;

    public void Invalidate() => _current = null;

    public async Task<RuleSet> GetAsync(CancellationToken ct = default)
    {
        var cur = _current;
        if (cur is not null) return cur;
        await _lock.WaitAsync(ct);
        try
        {
            if (_current is not null) return _current;
            _current = await LoadAsync(ct);
            return _current;
        }
        finally { _lock.Release(); }
    }

    /// <summary>Whole words only: "PLAN" matches "FLOOR PLAN" but not "PLANT".</summary>
    public static Regex KeywordRx(string keyword)
    {
        var k = Regex.Escape(keyword.Trim().ToUpperInvariant()).Replace("\\ ", "\\s+");
        return new Regex($"(?<![A-Z0-9]){k}(?![A-Z0-9])", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }

    private static Regex[] Keys(string? list) =>
        (list ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .OrderByDescending(k => k.Length)
            .Select(KeywordRx)
            .ToArray();

    private async Task<RuleSet> LoadAsync(CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);

        var nf = new List<NumberFormatRule>();
        foreach (var r in await c.QueryAsync<(int Id, string Name, string Pattern, int Priority)>(
                     "SELECT NumberFormatId, Name, Pattern, Priority FROM xiq.NumberFormats WHERE IsActive = 1 ORDER BY Priority DESC, NumberFormatId"))
        {
            try
            {
                nf.Add(new NumberFormatRule(r.Id, r.Name, new Regex(r.Pattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)), r.Priority));
            }
            catch (ArgumentException) { /* an invalid pattern is skipped; the rules screen reports it when saving */ }
        }

        var disc = (await c.QueryAsync<(string Code, string Name, string? Kw)>(
                "SELECT Code, Name, TitleKeywords FROM xiq.Disciplines"))
            .Select(r => new KeywordRule(r.Code, r.Name, Keys(r.Kw), 0)).ToList();

        var types = (await c.QueryAsync<(string Code, string Name, string Kw, int Priority)>(
                "SELECT Code, Name, TitleKeywords, Priority FROM xiq.SheetTypes ORDER BY Priority DESC"))
            .Select(r => new KeywordRule(r.Code, r.Name, Keys(r.Kw), r.Priority)).ToList();

        var stages = (await c.QueryAsync<(string Code, string Name, string Kw, int Rank, bool Ifc)>(
                "SELECT Code, Name, Keywords, StageRank, IsForConstruction FROM xiq.Stages ORDER BY StageRank DESC"))
            .Select(r => new StageRule(r.Code, r.Name, Keys(r.Kw), r.Rank, r.Ifc)).ToList();

        var prefixes = new Dictionary<string, (string, int)>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in await c.QueryAsync<(string Prefix, string Meaning, int Rank)>(
                     "SELECT Prefix, Meaning, StageRank FROM xiq.RevisionPrefixes"))
            prefixes[r.Prefix.Trim()] = (r.Meaning, r.Rank);

        var checks = new Dictionary<string, CheckRule>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in await c.QueryAsync<(string Code, string Severity, int Rank, string Note, string Stage, bool Active)>(
                     "SELECT Code, Severity, AttentionRank, ShortNote, Stage, IsActive FROM xiq.CheckCodes"))
            checks[r.Code] = new CheckRule(r.Code, r.Severity, r.Rank, r.Note, r.Stage, r.Active);

        var scaleText = await c.ExecuteScalarAsync<string?>("SELECT Value FROM xiq.Settings WHERE [Key] = N'Scale.Standard'");
        var scales = new HashSet<int>();
        foreach (var s in (scaleText ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (int.TryParse(s, out var n)) scales.Add(n);

        return new RuleSet
        {
            NumberFormats = nf,
            Disciplines = disc,
            SheetTypes = types,
            Stages = stages,
            RevPrefixes = prefixes,
            Checks = checks,
            StandardScales = scales
        };
    }
}
