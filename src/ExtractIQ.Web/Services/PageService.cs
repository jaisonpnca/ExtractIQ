using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using ExtractIQ.Web.Infrastructure;
using Microsoft.Data.SqlClient;

namespace ExtractIQ.Web.Services;

/// <summary>One page as the browser sends it.</summary>
public sealed class PageSave
{
    public int Id { get; set; }
    public int DocumentId { get; set; }
    /// <summary>The page as the app holds it, without words and raw data.</summary>
    public JsonObject State { get; set; } = new();
    /// <summary>Sent the first time only (words with positions, raw PDF items, document info).</summary>
    public JsonElement? Words { get; set; }
    public JsonElement? Raw { get; set; }
    public JsonElement? CellLines { get; set; }
    public JsonElement? DocMeta { get; set; }
    public string? FullText { get; set; }
    public string? NormText { get; set; }
    public int AttRank { get; set; }
    public string? AttNote { get; set; }
}

public sealed record FlagOut(string Code, string Sev, string? Field, string Msg, int Rank, string? Note);
public sealed record PageResult(int Id, List<FlagOut> Sflags, IntelResult? Intel, bool InRegister, string? Error);

public sealed class PageService
{
    private readonly IntelService _intel;
    private readonly StorageService _st;
    private readonly ILogger<PageService> _log;

    public PageService(IntelService intel, StorageService st, ILogger<PageService> log) { _intel = intel; _st = st; _log = log; }

    private static string? Field(JsonObject state, string name) =>
        J.Clean(J.Str(state["fields"]?[name]?["v"]));

    private static string? RevTableLatest(JsonObject state) => J.Clean(J.Str(state["revs"]?["latest"]?["rev"]));

    public static PageFacts Facts(JsonObject s) => new()
    {
        DrawingNumber = Field(s, "Drawing Number"),
        Title = Field(s, "Title"),
        Revision = Field(s, "Revision"),
        Stage = Field(s, "Stage"),
        Scale = Field(s, "Scale"),
        RevTableLatest = RevTableLatest(s)
    };

    private static DateTime? ParseDate(string? s)
    {
        s = J.Clean(s);
        if (s is null) return null;
        string[] fmts = ["d/M/yyyy", "d.M.yyyy", "d-M-yyyy", "d/M/yy", "d.M.yy", "d-M-yy", "yyyy-M-d", "d MMM yyyy", "d-MMM-yyyy", "d-MMM-yy", "d MMM yy"];
        return DateTime.TryParseExact(s, fmts, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }

    /// <summary>Saves one page and everything derived from it in one transaction.</summary>
    public async Task<PageResult> SaveAsync(SqlConnection c, PageSave p, RuleSet rules, CancellationToken ct)
    {
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        var gone = new List<string>();   // stored PDFs of replaced copies removed by this save
        try
        {
            var r = await SaveCoreAsync(c, tx, p, rules, gone);
            await tx.CommitAsync(ct);
            if (gone.Count > 0) Api.WorkspaceApi.DeleteFiles(_st, gone, _log);
            return r;
        }
        catch
        {
            // after a deadlock (1205) SQL Server has already rolled back and the transaction is finished: rolling back again would
            // throw "This SqlTransaction has completed" and hide the deadlock from Db.RetryDeadlockAsync, so the save would not be retried
            try { await tx.RollbackAsync(CancellationToken.None); } catch (InvalidOperationException) { }
            throw;
        }
    }

    private async Task<PageResult> SaveCoreAsync(SqlConnection c, SqlTransaction tx, PageSave p, RuleSet rules, List<string> gone)
    {
        var s = p.State;
        var facts = Facts(s);
        var status = J.Str(s["status"]) is { Length: > 0 } st ? st : "NeedsReview";
        var wMm = J.Num(s["wMm"]) ?? 0;
        var hMm = J.Num(s["hMm"]) ?? 0;
        int? wordCount = p.Words is { ValueKind: JsonValueKind.Array } w ? w.GetArrayLength() : null;
        int? rotation = null;
        double? wPt = null, hPt = null;
        if (p.Raw is { ValueKind: JsonValueKind.Object } raw && raw.TryGetProperty("page", out var pg))
        {
            if (pg.TryGetProperty("rotation", out var rot) && rot.TryGetInt32(out var rv)) rotation = rv;
            if (pg.TryGetProperty("width_pt", out var wp) && wp.TryGetDouble(out var wpv)) wPt = wpv;
            if (pg.TryGetProperty("height_pt", out var hp) && hp.TryGetDouble(out var hpv)) hPt = hpv;
        }

        var pageId = await c.ExecuteScalarAsync<int>(@"
DECLARE @PageId int = (SELECT PageId FROM xiq.Pages WITH (UPDLOCK, HOLDLOCK) WHERE PageKey = @Key);
IF @PageId IS NULL
BEGIN
    INSERT xiq.Pages (PageKey, DocumentId, BatchKey, PageNo, WidthMm, HeightMm, WidthPt, HeightPt, IsoSize, Orientation, Rotation,
        TextQuality, WordCount, Method, TemplateKey, MatchScore, CellsRead, DrawingNumber, Revision, Title, ProjectNumber,
        MinConfidence, Status, AttentionRank, AttentionNote, VerifiedBy, VerifiedAtUtc)
    VALUES (@Key, @DocumentId, @BatchKey, @PageNo, @WidthMm, @HeightMm, ISNULL(@WidthPt, @WidthMm * 72 / 25.4), ISNULL(@HeightPt, @HeightMm * 72 / 25.4),
        @IsoSize, @Orientation, ISNULL(@Rotation, 0), @TextQuality, ISNULL(@WordCount, 0), @Method, @TemplateKey, @MatchScore, @CellsRead,
        @DrawingNumber, @Revision, @Title, @ProjectNumber, @MinConfidence, @Status, @AttentionRank, @AttentionNote,
        CASE WHEN @Status = N'Verified' THEN N'JR' END, CASE WHEN @Status = N'Verified' THEN sysutcdatetime() END);
    SET @PageId = SCOPE_IDENTITY();
END
ELSE
    UPDATE xiq.Pages SET
        BatchKey = @BatchKey, WidthMm = @WidthMm, HeightMm = @HeightMm,
        WidthPt = ISNULL(@WidthPt, WidthPt), HeightPt = ISNULL(@HeightPt, HeightPt),
        IsoSize = @IsoSize, Orientation = @Orientation, Rotation = ISNULL(@Rotation, Rotation),
        TextQuality = @TextQuality, WordCount = ISNULL(@WordCount, WordCount), Method = @Method,
        TemplateKey = @TemplateKey, MatchScore = @MatchScore, CellsRead = @CellsRead,
        DrawingNumber = @DrawingNumber, Revision = @Revision, Title = @Title, ProjectNumber = @ProjectNumber,
        MinConfidence = @MinConfidence, Status = @Status, AttentionRank = @AttentionRank, AttentionNote = @AttentionNote,
        VerifiedBy = CASE WHEN @Status = N'Verified' THEN ISNULL(VerifiedBy, N'JR') END,
        VerifiedAtUtc = CASE WHEN @Status = N'Verified' THEN ISNULL(VerifiedAtUtc, sysutcdatetime()) END,
        ExtractedAtUtc = sysutcdatetime()
    WHERE PageId = @PageId;
SELECT @PageId;", new
        {
            Key = p.Id,
            p.DocumentId,
            BatchKey = J.Cut(J.Str(s["batch"]), 40),
            PageNo = J.Int(s["pageNo"]) ?? 1,
            WidthMm = Math.Round(wMm, 1),
            HeightMm = Math.Round(hMm, 1),
            WidthPt = wPt,
            HeightPt = hPt,
            IsoSize = J.Cut(J.Str(s["iso"]), 10),
            Orientation = J.Cut(J.Str(s["orient"]) ?? (wMm >= hMm ? "Landscape" : "Portrait"), 10),
            Rotation = rotation,
            TextQuality = J.Cut(J.Str(s["quality"]) ?? "Good", 10),
            WordCount = wordCount,
            Method = J.Cut(J.Str(s["method"]), 20),
            TemplateKey = J.Int(s["tplId"]),
            MatchScore = Math.Clamp(J.Num(s["score"]) ?? 0, 0, 9.999),
            CellsRead = (J.Num(s["cellRead"]) ?? 0) > 0,
            DrawingNumber = J.Cut(facts.DrawingNumber, 400),
            Revision = J.Cut(facts.Revision, 100),
            Title = facts.Title,
            ProjectNumber = J.Cut(J.Str(s["projNum"]), 50),
            MinConfidence = Math.Clamp(J.Num(s["minConf"]) ?? 0, 0, 1),
            Status = J.Cut(status, 20),
            AttentionRank = p.AttRank,
            AttentionNote = J.Cut(p.AttNote, 300)
        }, tx);

        // full text and raw data (first save only)
        if (p.FullText is not null || p.NormText is not null)
            await c.ExecuteAsync(@"
IF EXISTS (SELECT 1 FROM xiq.PageText WHERE PageId = @PageId)
    UPDATE xiq.PageText SET FullText = @FullText, NormText = @NormText WHERE PageId = @PageId;
ELSE
    INSERT xiq.PageText (PageId, FullText, NormText) VALUES (@PageId, @FullText, @NormText);",
                new { PageId = pageId, p.FullText, p.NormText }, tx);

        await c.ExecuteAsync(@"
IF NOT EXISTS (SELECT 1 FROM xiq.PageRaw WHERE PageId = @PageId) INSERT xiq.PageRaw (PageId) VALUES (@PageId);
UPDATE xiq.PageRaw SET
    StateJson = @State,
    WordsJson = CASE WHEN @Words IS NULL THEN WordsJson ELSE COMPRESS(@Words) END,
    RawJson = CASE WHEN @Raw IS NULL THEN RawJson ELSE COMPRESS(@Raw) END,
    VectorLinesJson = CASE WHEN @Lines IS NULL THEN VectorLinesJson ELSE COMPRESS(@Lines) END
WHERE PageId = @PageId;",
            new
            {
                PageId = pageId,
                State = s.ToJsonString(),
                Words = new DbString { Value = J.Raw(p.Words), IsAnsi = false, Length = -1 },
                Raw = new DbString { Value = J.Raw(p.Raw), IsAnsi = false, Length = -1 },
                Lines = new DbString { Value = J.Raw(p.CellLines), IsAnsi = false, Length = -1 }
            }, tx);

        if (p.DocMeta is { ValueKind: JsonValueKind.Object } dm)
        {
            string? pdfInfo = dm.TryGetProperty("pdf_info", out var pi) && pi.ValueKind == JsonValueKind.Object ? pi.GetRawText() : null;
            int? pages = dm.TryGetProperty("pages", out var pc) && pc.TryGetInt32(out var pcv) ? pcv : null;
            await c.ExecuteAsync(@"UPDATE xiq.Documents SET MetaJson = @Meta, PdfInfoJson = ISNULL(@PdfInfo, PdfInfoJson), PageCount = ISNULL(@Pages, PageCount)
WHERE DocumentId = @DocumentId;",
                new { Meta = dm.GetRawText(), PdfInfo = pdfInfo, Pages = pages, p.DocumentId }, tx);
        }

        // fields
        await c.ExecuteAsync("DELETE xiq.PageFields WHERE PageId = @PageId;", new { PageId = pageId }, tx);
        if (s["fields"] is JsonObject fields)
        {
            var rows = new List<object>();
            foreach (var (name, node) in fields)
            {
                if (node is not JsonObject f) continue;
                var v = f["v"];
                var src = J.Str(f["src"]) ?? "None";
                var box = J.Box(f["box"]);
                rows.Add(new
                {
                    PageId = pageId,
                    FieldName = J.Cut(name, 100),
                    Value = J.Str(v),
                    ValuesJson = v is JsonArray ? v.ToJsonString() : null,
                    Source = J.Cut(src, 10),
                    Confidence = Math.Clamp(J.Num(f["conf"]) ?? 0, 0, 1),
                    PatternOk = J.Bool(f["patOk"]),
                    X0 = box?[0], Y0 = box?[1], X1 = box?[2], Y1 = box?[3],
                    OriginalValue = J.Str(f["orig"]),
                    CorrectedBy = src == "Manual" ? "JR" : null
                });
            }
            if (rows.Count > 0)
                await c.ExecuteAsync(@"INSERT xiq.PageFields (PageId, FieldName, Value, ValuesJson, Source, Confidence, PatternOk, X0, Y0, X1, Y1, OriginalValue, CorrectedBy, CorrectedAtUtc)
VALUES (@PageId, @FieldName, @Value, @ValuesJson, @Source, @Confidence, @PatternOk, @X0, @Y0, @X1, @Y1, @OriginalValue, @CorrectedBy,
        CASE WHEN @CorrectedBy IS NULL THEN NULL ELSE sysutcdatetime() END);", rows, tx);
        }

        // revision table rows, oldest first (R1 = oldest)
        await c.ExecuteAsync("DELETE xiq.PageRevisions WHERE PageId = @PageId;", new { PageId = pageId }, tx);
        if (s["revs"]?["rows"] is JsonArray revRows && revRows.Count > 0)
        {
            var latestOrder = J.Int(s["revs"]?["latest"]?["order"]);
            var manual = J.Bool(s["revsManual"]) == true;
            var list = revRows.OfType<JsonObject>()
                .Select((r, i) => (Row: r, Order: J.Int(r["order"]) ?? i))
                .OrderBy(x => x.Order)
                .Select((x, i) =>
                {
                    var b = J.Box(x.Row["box"]);
                    var rev = J.Clean(J.Str(x.Row["rev"]));
                    var date = J.Clean(J.Str(x.Row["date"]));
                    return (object)new
                    {
                        PageId = pageId,
                        Seq = i + 1,
                        RevCode = J.Cut(rev, 50),
                        Description = J.Clean(J.Str(x.Row["desc"])),
                        DatePrinted = J.Cut(date, 100),
                        DateIso = ParseDate(date),
                        ByText = J.Cut(J.Clean(J.Str(x.Row["by"])), 200),
                        IsLatest = latestOrder is not null && x.Order == latestOrder,
                        RevRank = IntelService.RevRank(rev, rules).Rank,
                        X0Mm = b is null ? (double?)null : b[0] * wMm,
                        Y0Mm = b is null ? (double?)null : b[1] * hMm,
                        X1Mm = b is null ? (double?)null : b[2] * wMm,
                        Y1Mm = b is null ? (double?)null : b[3] * hMm,
                        IsManual = manual
                    };
                }).ToList();
            await c.ExecuteAsync(@"INSERT xiq.PageRevisions (PageId, Seq, RevCode, Description, DatePrinted, DateIso, ByText, IsLatest, RevRank, X0Mm, Y0Mm, X1Mm, Y1Mm, IsManual)
VALUES (@PageId, @Seq, @RevCode, @Description, @DatePrinted, @DateIso, @ByText, @IsLatest, @RevRank, @X0Mm, @Y0Mm, @X1Mm, @Y1Mm, @IsManual);", list, tx);
        }

        // comments and markups read from the sheet (the table comes with patch_2026-12-17; without it they stay in the page state only)
        if (await c.ExecuteScalarAsync<int?>("SELECT OBJECT_ID(N'xiq.PageComments');", transaction: tx) is not null)
        {
            await c.ExecuteAsync("DELETE xiq.PageComments WHERE PageId = @PageId;", new { PageId = pageId }, tx);
            if (s["markups"] is JsonArray marks && marks.Count > 0)
            {
                var list = marks.OfType<JsonObject>().Select((m, i) =>
                {
                    var b = J.Box(m["box"]);
                    return (object)new
                    {
                        PageId = pageId,
                        Seq = i + 1,
                        Kind = J.Cut(J.Clean(J.Str(m["kind"])) ?? "Markup", 30),
                        Source = J.Cut(J.Clean(J.Str(m["src"])) ?? "Drawn", 12),
                        CommentText = J.Clean(J.Str(m["text"])),
                        AboutText = J.Clean(J.Str(m["about"])),
                        NearSeq = J.Int(m["near"]),
                        Author = J.Cut(J.Clean(J.Str(m["author"])), 200),
                        CommentDate = J.Cut(J.Clean(J.Str(m["date"])), 40),
                        Colour = J.Cut(J.Clean(J.Str(m["color"])), 9),
                        LineWidthMm = J.Num(m["lw"]),
                        X0 = b?[0], Y0 = b?[1], X1 = b?[2], Y1 = b?[3]
                    };
                }).ToList();
                if (list.Count > 0)
                    await c.ExecuteAsync(@"INSERT xiq.PageComments (PageId, Seq, Kind, Source, CommentText, AboutText, NearSeq, Author, CommentDate, Colour, LineWidthMm, X0, Y0, X1, Y1)
VALUES (@PageId, @Seq, @Kind, @Source, @CommentText, @AboutText, @NearSeq, @Author, @CommentDate, @Colour, @LineWidthMm, @X0, @Y0, @X1, @Y1);", list, tx);
            }
        }

        // checks made in the browser
        await c.ExecuteAsync("DELETE xiq.PageFlags WHERE PageId = @PageId AND Source = N'App';", new { PageId = pageId }, tx);
        if (s["flags"] is JsonArray flags && flags.Count > 0)
        {
            var rows = flags.OfType<JsonObject>().Select(f => (object)new
            {
                PageId = pageId,
                Code = J.Cut(J.Str(f["code"]) ?? "CHECK", 30),
                FieldName = J.Cut(J.Str(f["field"]), 100),
                Message = J.Str(f["msg"]) ?? ""
            }).ToList();
            await c.ExecuteAsync("INSERT xiq.PageFlags (PageId, Code, FieldName, Message, Source) VALUES (@PageId, @Code, @FieldName, @Message, N'App');", rows, tx);
        }

        // drawing intelligence + register checks, then the register itself
        var (sflags, intel) = await ApplyIntelAsync(c, tx, pageId, facts, rules);
        var inReg = await SyncRegisterAsync(c, tx, pageId, status, facts, gone);
        return new PageResult(p.Id, sflags, intel, inReg, null);
    }

    /// <summary>Works out drawing info and the server checks for one page and stores them.</summary>
    public async Task<(List<FlagOut> Flags, IntelResult Intel)> ApplyIntelAsync(SqlConnection c, SqlTransaction tx, int pageId, PageFacts facts, RuleSet rules)
    {
        var intel = _intel.Analyze(facts, rules);

        // register checks: compare with what is already in the local register (other pages only)
        var dn = J.Cut(J.Clean(facts.DrawingNumber), 400);
        if (dn is not null)
        {
            var sha = await c.ExecuteScalarAsync<string?>(
                "SELECT d.Sha256 FROM xiq.Pages p JOIN xiq.Documents d ON d.DocumentId = p.DocumentId WHERE p.PageId = @PageId;",
                new { PageId = pageId }, tx);
            var issues = (await c.QueryAsync<(string? Revision, int? RevRank, string? Title, string Sha256)>(@"
SELECT di.Revision, di.RevRank, di.Title, d.Sha256
FROM xiq.DrawingIssues di
JOIN xiq.Drawings dw ON dw.DrawingId = di.DrawingId
JOIN xiq.Pages p2 ON p2.PageId = di.PageId
JOIN xiq.Documents d ON d.DocumentId = p2.DocumentId
WHERE dw.DrawingNumber = @Dwg AND di.PageId <> @PageId;", new { Dwg = dn, PageId = pageId }, tx)).ToList();

            if (issues.Count > 0)
            {
                var rev = IntelService.Norm(facts.Revision);
                // another copy of a revision already accepted (same file or another): kept as its own version, nothing is replaced
                var copies = issues.Count(i => IntelService.Norm(i.Revision) == rev);
                if (copies > 0)
                {
                    var same = issues.Any(i => IntelService.Norm(i.Revision) == rev && string.Equals(i.Sha256, sha, StringComparison.OrdinalIgnoreCase));
                    intel.Flags.Add(new ServerFlag("SAME_REV_CHANGED", "Revision",
                        $"Copy {copies + 1} of revision {facts.Revision}: {dn} revision {facts.Revision} is already accepted {(copies == 1 ? "once" : copies + " times")}{(same ? " (also from this same file)" : "")}. "
                        + "Accepting keeps this sheet as its own version; nothing is replaced."));
                }
                var maxRank = issues.Max(i => i.RevRank);
                if (intel.RevRank is not null && maxRank is not null && intel.RevRank < maxRank)
                {
                    var newer = issues.Where(i => i.RevRank == maxRank).Select(i => i.Revision).FirstOrDefault();
                    intel.Flags.Add(new ServerFlag("REV_OLDER", "Revision",
                        $"Revision {facts.Revision} is older than revision {newer} already in the register."));
                }
                var latest = issues.OrderByDescending(i => i.RevRank ?? -1).First();
                if (latest.Title is not null && IntelService.Norm(latest.Title) != IntelService.Norm(facts.Title))
                    intel.Flags.Add(new ServerFlag("TITLE_CHANGED", "Title", $"Title in the register: {latest.Title}"));
            }
        }

        await c.ExecuteAsync("DELETE xiq.PageDrawingInfo WHERE PageId = @PageId;", new { PageId = pageId }, tx);
        await c.ExecuteAsync(@"INSERT xiq.PageDrawingInfo (PageId, NumberFormatId, ProjectCode, DisciplineCode, DisciplineFromTitle, ZoneCode, SeriesCode,
    SheetSeq, Suffix, SheetTypeCode, LevelsJson, TowersJson, ScaleText, ScaleDenominator, IsNts, StageCode, RevPrefix, RevNumber, RevRank, RevTableLatest)
VALUES (@PageId, @NumberFormatId, @Project, @Discipline, @DisciplineFromTitle, @Zone, @Series, @Sheet, @Suffix, @SheetType, @Levels, @Towers,
    @Scale, @ScaleDen, @Nts, @Stage, @RevPrefix, @RevNumber, @RevRank, @RevTableLatest);",
            new
            {
                PageId = pageId,
                intel.NumberFormatId,
                Project = J.Cut(intel.Project, 20),
                Discipline = J.Cut(intel.Discipline, 10),
                DisciplineFromTitle = J.Cut(intel.DisciplineFromTitle, 10),
                Zone = J.Cut(intel.Zone, 20),
                Series = J.Cut(intel.Series, 20),
                intel.Sheet,
                Suffix = J.Cut(intel.Suffix, 10),
                intel.SheetType,
                Levels = intel.Levels.Count > 0 ? JsonSerializer.Serialize(intel.Levels) : null,
                Towers = intel.Towers.Count > 0 ? JsonSerializer.Serialize(intel.Towers) : null,
                Scale = J.Cut(intel.Scale, 40),
                intel.ScaleDen,
                intel.Nts,
                intel.Stage,
                RevPrefix = J.Cut(intel.RevPrefix, 5),
                intel.RevNumber,
                intel.RevRank,
                RevTableLatest = J.Cut(intel.RevTableLatest, 20)
            }, tx);

        await c.ExecuteAsync("DELETE xiq.PageFlags WHERE PageId = @PageId AND Source = N'Server';", new { PageId = pageId }, tx);
        var active = intel.Flags.Where(f => !rules.Checks.TryGetValue(f.Code, out var cr) || cr.Active).ToList();
        if (active.Count > 0)
            await c.ExecuteAsync("INSERT xiq.PageFlags (PageId, Code, FieldName, Message, Source) VALUES (@PageId, @Code, @Field, @Message, N'Server');",
                active.Select(f => new { PageId = pageId, f.Code, f.Field, f.Message }).ToList(), tx);

        var outFlags = active.Select(f =>
        {
            rules.Checks.TryGetValue(f.Code, out var cr);
            return new FlagOut(f.Code, cr?.Severity ?? "Warn", f.Field, f.Message, cr?.Rank ?? 50, cr?.Note);
        }).ToList();
        return (outFlags, intel);
    }

    /// <summary>
    /// A page is in the register while it is verified and has a drawing number. Every acceptance is also kept for good as a version
    /// (xiq.DrawingVersions), with its changes from the previous version worked out here. Nothing earlier is removed, so
    /// <paramref name="gone"/> stays empty (kept for callers that delete stored PDFs after their commit).
    /// </summary>
    public static async Task<bool> SyncRegisterAsync(SqlConnection c, SqlTransaction tx, int pageId, string status, PageFacts facts, List<string>? gone = null)
    {
        if (status == "Verified" && J.Clean(facts.DrawingNumber) is not null)
        {
            var paths = await c.QueryAsync<string>("EXEC xiq.usp_SaveToRegister @PageId = @PageId;", new { PageId = pageId }, tx);
            gone?.AddRange(paths);
            try { await VersionService.FillChangesAsync(c, tx, pageId: pageId); }
            catch (SqlException) { /* worked out again when the versions are listed */ }
            return true;
        }
        await c.ExecuteAsync("EXEC xiq.usp_RemoveFromRegister @PageId = @PageId;", new { PageId = pageId }, tx);
        return false;
    }
}
