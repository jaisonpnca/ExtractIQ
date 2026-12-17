using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using ExtractIQ.Web.Infrastructure;
using ExtractIQ.Web.Services;

namespace ExtractIQ.Web.Api;

/// <summary>Health, fields, templates, settings and batches.</summary>
public static class ConfigApi
{
    public static void MapConfigApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/health", async (Db db, StorageService st) =>
        {
            try
            {
                await using var c = await db.OpenAsync();
                var pages = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM xiq.Pages");
                return Results.Ok(new { ok = true, db = true, database = c.Database, server = c.DataSource, pages, storage = st.Root });
            }
            catch (Exception ex)
            {
                return Results.Ok(new { ok = false, db = false, error = ex.Message, storage = st.Root });
            }
        });

        api.MapGet("/config", async (Db db, CancellationToken ct) =>
        {
            await using var c = await db.OpenAsync(ct);

            var fieldDefs = (await c.QueryAsync<FieldDefRow>(
                "SELECT Name, DataType, LineMode, Pattern, Synonyms, IsRequired, IsProjectNoSource, IsSystem, MaxLines FROM xiq.FieldDefs ORDER BY SortOrder, FieldDefId"))
                .Select(f =>
                {
                    var o = new JsonObject
                    {
                        ["name"] = f.Name,
                        ["type"] = f.DataType,
                        ["mode"] = f.LineMode,
                        ["syn"] = f.Synonyms ?? f.Name,
                        ["req"] = f.IsRequired,
                        ["proj"] = f.IsProjectNoSource
                    };
                    if (!string.IsNullOrEmpty(f.Pattern)) o["pattern"] = f.Pattern;
                    if (f.MaxLines is not null) o["maxLines"] = f.MaxLines;
                    return o;
                }).ToList();

            var templates = await LoadTemplatesAsync(c);

            var settings = (await c.QueryAsync<(string Key, string? Value)>("SELECT [Key], Value FROM xiq.Settings"))
                .ToDictionary(x => x.Key, x => x.Value);
            string Set(string k, string d) => settings.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v! : d;
            var revCfg = new
            {
                max = int.TryParse(Set("RevTable.MaxRows", "15"), out var mx) ? mx : 15,
                rev = Set("RevTable.RevLabels", "REV|REV.|REVISION|REV NO|ISSUE"),
                desc = Set("RevTable.DescLabels", "DESCRIPTION|AMENDMENT|AMENDMENTS|DETAILS|REMARKS|PURPOSE"),
                date = Set("RevTable.DateLabels", "DATE"),
                by = Set("RevTable.ByLabels", "BY|DRN|DRAWN|CHK|CHKD|APP|APPD|INITIALS|SIGN")
            };

            var checks = (await c.QueryAsync<(string Code, string Severity, int AttentionRank, string ShortNote, string Stage, bool IsActive)>(
                "SELECT Code, Severity, AttentionRank, ShortNote, Stage, IsActive FROM xiq.CheckCodes"))
                .Select(x => new { code = x.Code, sev = x.Severity, rank = x.AttentionRank, note = x.ShortNote, stage = x.Stage, active = x.IsActive })
                .ToList();

            var batches = (await c.QueryAsync<(string BatchKey, string Name, int FileCount, string? Label)>(
                @"SELECT b.BatchKey, b.Name, b.FileCount, b.Label FROM xiq.Batches b
WHERE NOT EXISTS (SELECT 1 FROM xiq.Documents d JOIN xiq.Pages p ON p.DocumentId = d.DocumentId WHERE d.BatchId = b.BatchId)
   OR EXISTS     (SELECT 1 FROM xiq.Documents d JOIN xiq.Pages p ON p.DocumentId = d.DocumentId WHERE d.BatchId = b.BatchId AND p.WorkspaceClearedUtc IS NULL)
ORDER BY b.BatchId"))
                .Select(b => new { id = b.BatchKey, name = b.Name, files = b.FileCount, at = b.Label ?? "" })
                .ToList();

            var nextId = await c.ExecuteScalarAsync<int>(@"SELECT 1 + (SELECT MAX(v) FROM (VALUES
                ((SELECT ISNULL(MAX(PageKey), 0) FROM xiq.Pages)),
                ((SELECT ISNULL(MAX(TemplateKey), 0) FROM xiq.Templates))) AS t(v));");

            // batch numbers must never be reused, including those of batches that were cleared from the workspace
            var maxBatchNo = await c.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(TRY_CAST(SUBSTRING(BatchKey, 3, 10) AS int)), 0) FROM xiq.Batches WHERE BatchKey LIKE N'B-%';");

            // correct values, search synonyms, benchmark runs. A database without patch_2026-12-14 still loads, without them.
            object? measure;
            try { measure = await MeasureApi.LoadAsync(c); }
            catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 208) { measure = null; }   // 208: table not found

            return Results.Ok(new
            {
                workspace = "ExtractIQ",
                fieldDefs,
                templates,
                revCfg,
                checks,
                batches,
                settings,
                nextId,
                maxBatchNo,
                measure
            });
        });

        // fields: the full list, in order. Fields not in the list are removed (except system fields).
        api.MapPut("/fielddefs", async (List<JsonObject> defs, Db db, CancellationToken ct) =>
        {
            await using var c = await db.OpenAsync(ct);
            await using var tx = c.BeginTransaction();
            var names = new List<string>();
            var i = 0;
            foreach (var f in defs)
            {
                var name = J.Clean(J.Str(f["name"]));
                if (name is null) continue;
                names.Add(name);
                await c.ExecuteAsync(@"
IF EXISTS (SELECT 1 FROM xiq.FieldDefs WHERE Name = @Name)
    UPDATE xiq.FieldDefs SET DataType = @DataType, LineMode = @LineMode, Pattern = @Pattern, Synonyms = @Synonyms,
        IsRequired = @IsRequired, IsProjectNoSource = @IsProjectNoSource, MaxLines = @MaxLines, SortOrder = @SortOrder
    WHERE Name = @Name;
ELSE
    INSERT xiq.FieldDefs (Name, DataType, LineMode, Pattern, Synonyms, IsRequired, IsProjectNoSource, IsSystem, MaxLines, SortOrder)
    VALUES (@Name, @DataType, @LineMode, @Pattern, @Synonyms, @IsRequired, @IsProjectNoSource, 0, @MaxLines, @SortOrder);",
                    new
                    {
                        Name = J.Cut(name, 100),
                        DataType = J.Cut(J.Str(f["type"]) ?? "Text", 10),
                        LineMode = J.Cut(J.Str(f["mode"]) ?? "Join", 10),
                        Pattern = J.Cut(J.Clean(J.Str(f["pattern"])), 400),
                        Synonyms = J.Cut(J.Str(f["syn"]), 800),
                        IsRequired = J.Bool(f["req"]) ?? false,
                        IsProjectNoSource = J.Bool(f["proj"]) ?? false,
                        MaxLines = J.Int(f["maxLines"]),
                        SortOrder = ++i
                    }, tx);
            }
            var keep = names.Count > 0 ? names : new List<string> { "\u0000" };
            await c.ExecuteAsync("UPDATE xiq.TemplateBoxes SET FieldDefId = NULL WHERE FieldDefId IN (SELECT FieldDefId FROM xiq.FieldDefs WHERE IsSystem = 0 AND Name NOT IN @Names);",
                new { Names = keep }, tx);
            await c.ExecuteAsync("DELETE xiq.FieldDefs WHERE IsSystem = 0 AND Name NOT IN @Names;", new { Names = keep }, tx);
            await c.ExecuteAsync("INSERT xiq.AuditLog (Action, Entity, EntityId, AfterJson) VALUES (N'SaveFields', N'FieldDefs', 0, @J);",
                new { J = JsonSerializer.Serialize(names) }, tx);
            await tx.CommitAsync(ct);
            return Results.Ok(new { saved = names.Count });
        });

        // one template, exactly as the app holds it
        api.MapPut("/templates/{key:int}", async (int key, JsonObject t, Db db, CancellationToken ct) =>
        {
            await using var c = await db.OpenAsync(ct);
            await using var tx = c.BeginTransaction();
            t["id"] = key;
            var ver = J.Int(t["ver"]) ?? 1;
            var wMm = J.Num(t["wMm"]) ?? 0;
            var hMm = J.Num(t["hMm"]) ?? 0;
            var json = t.ToJsonString();
            var src = t["source"];

            var templateId = await c.ExecuteScalarAsync<int>(@"
DECLARE @Id int = (SELECT TemplateId FROM xiq.Templates WITH (UPDLOCK, HOLDLOCK) WHERE TemplateKey = @Key);
IF @Id IS NULL
BEGIN
    INSERT xiq.Templates (TemplateKey, Name, Version, WidthMm, HeightMm, Orientation, Corner, ToleranceMm, Keyword, Priority, IsActive, SourcePageNo, ConfigJson)
    VALUES (@Key, @Name, @Version, @WidthMm, @HeightMm, @Orientation, @Corner, @Tol, @Keyword, @Priority, @Active, @SourcePageNo, @Json);
    SET @Id = SCOPE_IDENTITY();
END
ELSE
    UPDATE xiq.Templates SET Name = @Name, Version = @Version, WidthMm = @WidthMm, HeightMm = @HeightMm, Orientation = @Orientation,
        Corner = @Corner, ToleranceMm = @Tol, Keyword = @Keyword, Priority = @Priority, IsActive = @Active,
        SourcePageNo = @SourcePageNo, ConfigJson = @Json, UpdatedAtUtc = sysutcdatetime()
    WHERE TemplateId = @Id;
SELECT @Id;", new
            {
                Key = key,
                Name = J.Cut(J.Str(t["name"]) ?? "Template", 200),
                Version = ver,
                WidthMm = Math.Round(wMm, 1),
                HeightMm = Math.Round(hMm, 1),
                Orientation = J.Cut(J.Str(t["orient"]) ?? (wMm >= hMm ? "Landscape" : "Portrait"), 10),
                Corner = CornerOf(J.Str(t["corner"])),
                Tol = Math.Clamp(J.Num(t["tol"]) ?? 5, 0, 999),
                Keyword = J.Cut(J.Clean(J.Str(t["keyword"])), 200),
                Priority = J.Int(t["prio"]) ?? 10,
                Active = J.Bool(t["active"]) ?? true,
                SourcePageNo = J.Int(src?["pageNo"]),
                Json = json
            }, tx);

            // boxes, so the template can be read with SQL too
            await c.ExecuteAsync("DELETE xiq.TemplateBoxes WHERE TemplateId = @Id;", new { Id = templateId }, tx);
            var boxes = new List<object>();
            var order = 0;
            if (t["fields"] is JsonArray fs)
                foreach (var f in fs.OfType<JsonObject>())
                {
                    var b = J.Box(f["box"]);
                    if (b is null) continue;
                    boxes.Add(new { Id = templateId, Kind = "Field", Name = J.Cut(J.Str(f["name"]) ?? "", 100), LineMode = J.Cut(J.Str(f["mode"]), 10),
                        X0 = b[0], Y0 = b[1], X1 = b[2], Y1 = b[3], CX0 = (double?)null, CY0 = (double?)null, CX1 = (double?)null, CY1 = (double?)null, Sort = ++order });
                }
            order = 0;
            if (t["anchors"] is JsonArray an)
                foreach (var a in an.OfType<JsonObject>())
                {
                    var b = J.Box(a["b"]);
                    if (b is null) continue;
                    var cell = J.Box(a["cell"]);
                    boxes.Add(new { Id = templateId, Kind = "Anchor", Name = J.Cut(J.Str(a["t"]) ?? "", 100), LineMode = (string?)null,
                        X0 = b[0], Y0 = b[1], X1 = b[2], Y1 = b[3], CX0 = cell?[0], CY0 = cell?[1], CX1 = cell?[2], CY1 = cell?[3], Sort = ++order });
                }
            if (boxes.Count > 0)
                await c.ExecuteAsync(@"INSERT xiq.TemplateBoxes (TemplateId, Kind, Name, FieldDefId, LineMode, X0, Y0, X1, Y1, CellX0, CellY0, CellX1, CellY1, SortOrder)
VALUES (@Id, @Kind, @Name, CASE WHEN @Kind = N'Field' THEN (SELECT FieldDefId FROM xiq.FieldDefs WHERE Name = @Name) END, @LineMode,
        @X0, @Y0, @X1, @Y1, @CX0, @CY0, @CX1, @CY1, @Sort);", boxes, tx);

            // a snapshot for each version
            await c.ExecuteAsync(@"
IF EXISTS (SELECT 1 FROM xiq.TemplateVersions WHERE TemplateId = @Id AND Version = @Version)
    UPDATE xiq.TemplateVersions SET SnapshotJson = @Json, SavedAtUtc = sysutcdatetime() WHERE TemplateId = @Id AND Version = @Version;
ELSE
    INSERT xiq.TemplateVersions (TemplateId, Version, SnapshotJson) VALUES (@Id, @Version, @Json);
INSERT xiq.AuditLog (Action, Entity, EntityId, AfterJson) VALUES (N'SaveTemplate', N'Template', @Id, CONCAT(N'{""version"":', @Version, N'}'));",
                new { Id = templateId, Version = ver, Json = json }, tx);

            await tx.CommitAsync(ct);
            return Results.Ok(new { id = key, templateId, version = ver });
        });

        // delete a template with its boxes and versions (cascade). Pages keep their values; unverified pages are matched again in the app.
        api.MapDelete("/templates/{key:int}", async (int key, Db db, CancellationToken ct) =>
        {
            await using var c = await db.OpenAsync(ct);
            var r = await c.QuerySingleOrDefaultAsync<(int Id, string Name)?>(
                "SELECT TemplateId, Name FROM xiq.Templates WHERE TemplateKey = @Key;", new { Key = key });
            if (r is null) return Results.NotFound(new { error = "Template not found." });
            await c.ExecuteAsync(@"DELETE xiq.Templates WHERE TemplateId = @Id;
INSERT xiq.AuditLog (Action, Entity, EntityId, BeforeJson) VALUES (N'DeleteTemplate', N'Template', @Id, (SELECT @Name AS name FOR JSON PATH, WITHOUT_ARRAY_WRAPPER));",
                new { r.Value.Id, r.Value.Name });
            return Results.Ok(new { deleted = key });
        });

        api.MapGet("/templates/{key:int}/versions", async (int key, Db db) =>
        {
            await using var c = await db.OpenAsync();
            var rows = await c.QueryAsync<(int Version, DateTime SavedAtUtc, string SavedBy)>(@"
SELECT v.Version, v.SavedAtUtc, v.SavedBy FROM xiq.TemplateVersions v JOIN xiq.Templates t ON t.TemplateId = v.TemplateId
WHERE t.TemplateKey = @Key ORDER BY v.Version DESC;", new { Key = key });
            return Results.Ok(rows.Select(r => new { version = r.Version, savedAt = r.SavedAtUtc, savedBy = r.SavedBy }));
        });

        api.MapPut("/settings", async (Dictionary<string, string?> values, Db db, CancellationToken ct) =>
        {
            await using var c = await db.OpenAsync(ct);
            foreach (var (k, v) in values)
            {
                if (string.IsNullOrWhiteSpace(k) || k.Length > 100) continue;
                await c.ExecuteAsync(@"
IF EXISTS (SELECT 1 FROM xiq.Settings WHERE [Key] = @K) UPDATE xiq.Settings SET Value = @V WHERE [Key] = @K;
ELSE INSERT xiq.Settings ([Key], Value) VALUES (@K, @V);", new { K = k, V = v });
            }
            return Results.Ok(new { saved = values.Count });
        });

        api.MapPut("/batches/{key}", async (string key, JsonObject b, Db db, CancellationToken ct) =>
        {
            await using var c = await db.OpenAsync(ct);
            await c.ExecuteAsync(@"
IF EXISTS (SELECT 1 FROM xiq.Batches WHERE BatchKey = @Key)
    UPDATE xiq.Batches SET Name = @Name, FileCount = @Files, Label = @Label WHERE BatchKey = @Key;
ELSE
    INSERT xiq.Batches (BatchKey, Name, FileCount, Label, Status) VALUES (@Key, @Name, @Files, @Label, N'Ready');",
                new
                {
                    Key = J.Cut(key, 40),
                    Name = J.Cut(J.Str(b["name"]) ?? key, 200),
                    Files = J.Int(b["files"]) ?? 0,
                    Label = J.Cut(J.Str(b["at"]), 100)
                });
            return Results.Ok(new { id = key });
        });
    }

    private static string CornerOf(string? c)
    {
        var u = (c ?? "br").Trim().ToUpperInvariant();
        return u is "BR" or "BL" or "TR" or "TL" ? u : "BR";
    }

    private sealed class FieldDefRow
    {
        public string Name { get; set; } = "";
        public string DataType { get; set; } = "Text";
        public string LineMode { get; set; } = "Join";
        public string? Pattern { get; set; }
        public string? Synonyms { get; set; }
        public bool IsRequired { get; set; }
        public bool IsProjectNoSource { get; set; }
        public bool IsSystem { get; set; }
        public int? MaxLines { get; set; }
    }

    private sealed class TemplateRow
    {
        public int TemplateId { get; set; }
        public int TemplateKey { get; set; }
        public string Name { get; set; } = "";
        public int Version { get; set; }
        public decimal WidthMm { get; set; }
        public decimal HeightMm { get; set; }
        public string Orientation { get; set; } = "Landscape";
        public string Corner { get; set; } = "BR";
        public decimal ToleranceMm { get; set; }
        public string? Keyword { get; set; }
        public int Priority { get; set; }
        public bool IsActive { get; set; }
        public string? ConfigJson { get; set; }
    }

    private sealed class BoxRow
    {
        public int TemplateId { get; set; }
        public string Kind { get; set; } = "";
        public string Name { get; set; } = "";
        public string? LineMode { get; set; }
        public double X0 { get; set; }
        public double Y0 { get; set; }
        public double X1 { get; set; }
        public double Y1 { get; set; }
        public double? CellX0 { get; set; }
        public double? CellY0 { get; set; }
        public double? CellX1 { get; set; }
        public double? CellY1 { get; set; }
    }

    /// <summary>Templates as the app holds them. Seeded templates (no ConfigJson yet) are built from their boxes.</summary>
    private static async Task<List<JsonNode>> LoadTemplatesAsync(Microsoft.Data.SqlClient.SqlConnection c)
    {
        var rows = (await c.QueryAsync<TemplateRow>(
            "SELECT TemplateId, TemplateKey, Name, Version, WidthMm, HeightMm, Orientation, Corner, ToleranceMm, Keyword, Priority, IsActive, ConfigJson FROM xiq.Templates ORDER BY TemplateId")).ToList();
        var boxes = (await c.QueryAsync<BoxRow>(
            "SELECT TemplateId, Kind, Name, LineMode, X0, Y0, X1, Y1, CellX0, CellY0, CellX1, CellY1 FROM xiq.TemplateBoxes ORDER BY TemplateId, Kind, SortOrder")).ToList();

        var list = new List<JsonNode>();
        foreach (var t in rows)
        {
            if (!string.IsNullOrEmpty(t.ConfigJson) && JsonNode.Parse(t.ConfigJson) is JsonObject saved)
            {
                saved["id"] = t.TemplateKey;
                saved["active"] = t.IsActive;
                list.Add(saved);
                continue;
            }
            var fields = new JsonArray();
            var anchors = new JsonArray();
            foreach (var b in boxes.Where(b => b.TemplateId == t.TemplateId))
            {
                var box = new JsonArray(b.X0, b.Y0, b.X1, b.Y1);
                if (b.Kind == "Field")
                {
                    var f = new JsonObject { ["name"] = b.Name, ["box"] = box };
                    if (!string.IsNullOrEmpty(b.LineMode)) f["mode"] = b.LineMode;
                    fields.Add(f);
                }
                else
                {
                    var a = new JsonObject { ["t"] = b.Name, ["b"] = box };
                    if (b.CellX0 is not null && b.CellY0 is not null && b.CellX1 is not null && b.CellY1 is not null)
                        a["cell"] = new JsonArray(b.CellX0.Value, b.CellY0.Value, b.CellX1.Value, b.CellY1.Value);
                    anchors.Add(a);
                }
            }
            list.Add(new JsonObject
            {
                ["id"] = t.TemplateKey,
                ["name"] = t.Name,
                ["ver"] = t.Version,
                ["wMm"] = (double)t.WidthMm,
                ["hMm"] = (double)t.HeightMm,
                ["tol"] = (double)t.ToleranceMm,
                ["orient"] = t.Orientation,
                ["corner"] = t.Corner.ToLowerInvariant(),
                ["keyword"] = t.Keyword ?? "",
                ["prio"] = t.Priority,
                ["active"] = t.IsActive,
                ["anchors"] = anchors,
                ["fields"] = fields
            });
        }
        return list;
    }
}
