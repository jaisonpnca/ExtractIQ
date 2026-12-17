using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using ExtractIQ.Web.Infrastructure;
using ExtractIQ.Web.Services;

namespace ExtractIQ.Web.Api;

/// <summary>
/// Accepted versions of a drawing and the comparison of any two of them. Every acceptance is a version (Revision.Copy, e.g. 2.3),
/// kept for good. Compare returns the exact differences; with download=1 the same JSON comes as a file, ready to give to an AI later.
/// </summary>
public static class VersionsApi
{
    public static void MapVersionsApi(this WebApplication app)
    {
        // every accepted version of the drawing on this register row, newest revision first
        app.MapGet("/api/register/{drawingId:int}/versions", async (int drawingId, Db db) =>
        {
            await using var c = await db.OpenAsync();
            var dwg = await c.ExecuteScalarAsync<string?>("SELECT DrawingNumber FROM xiq.Drawings WHERE DrawingId = @Id;", new { Id = drawingId });
            if (dwg is null) return Results.NotFound(new { error = "This drawing is no longer in the register." });
            return Results.Ok(await ListAsync(c, dwg));
        });

        // the same by drawing number (also drawings with withdrawn versions only)
        app.MapGet("/api/versions", async (string number, Db db) =>
        {
            await using var c = await db.OpenAsync();
            return Results.Ok(await ListAsync(c, number.Trim()));
        });

        app.MapGet("/api/versions/compare", async (int a, int b, int? download, Db db) =>
        {
            await using var c = await db.OpenAsync();
            var va = await VersionService.LoadAsync(c, null, a, true);
            var vb = await VersionService.LoadAsync(c, null, b, true);
            if (va is null || vb is null) return Results.NotFound(new { error = "Version not found." });
            // older first, so "added" means added in the later version
            if (vb.RevRank < va.RevRank || (vb.RevRank == va.RevRank && vb.AcceptedAtUtc < va.AcceptedAtUtc)) (va, vb) = (vb, va);
            if (download is not (1 or 2)) return Results.Text(VersionService.Compare(va, vb).ToJsonString(), "application/json");
            // download=1, the file for AI: every difference (no cap on the lists) and the key facts of the two sheets. Small enough to upload or paste into a chat.
            // download=2, all data: the same plus everything kept about each sheet (full text, words with positions, PDF text items, drawn lines). Several MB.
            var full = download == 2;
            var d = VersionService.Compare(va, vb, int.MaxValue);
            d["about"] = "ExtractIQ comparison of two accepted versions of one drawing. a is the earlier version, b the later one. "
                       + "fields: values that differ. revisions: revision table rows added, removed or changed. "
                       + "text: pieces of text on the sheet added in b or removed from a, with zone (Title block / Drawing) and position in mm from the top left. "
                       + "overview: the same changes in plain sentences, grouped by kind, with the places on the sheet (boxes as fractions of the sheet). "
                       + (full ? "" : "sheets.a and sheets.b: the file, sheet size, extraction, drawing info, checks, field values and revision rows of each sheet (the full text and word positions are in the All data file only). ")
                       + "sheets.a and sheets.b (all data file): all data kept about each sheet. Coordinates: origin at the top left of the sheet as displayed, x to the right, y down. "
                       + "words: t text, x0 y0 x1 y1 as fractions of the sheet width and height, a angle in degrees, h height, ii index of the PDF text item. "
                       + "text_pieces: the words of one line that sit close together, box in mm. "
                       + "pdf.items: the text items as the PDF holds them, each [index, text, x0, y0, x1, y1 (points), font size, angle, font index, direction, end of line, PDF transform, PDF width, PDF height]; "
                       + "pdf.fonts, pdf.annots, pdf.page: fonts, annotations and page box. "
                       + "vector_lines: straight drawn lines, h = [x from, x to, y], v = [y from, y to, x] as fractions; only horizontal and vertical lines, "
                       + "and only when the cell lines of the sheet were read (null otherwise). "
                       + "fields, revisions, full_text and words are frozen with the version; document, sheet, extraction, drawing_info, checks, pdf and vector_lines are read from the page as it is now (page_found false when the page is gone).";
            d["sheets"] = new JsonObject { ["a"] = await SheetAsync(c, va, full), ["b"] = await SheetAsync(c, vb, full) };
            var name = $"compare_{StorageService.SafeName(vb.DrawingNumber)}_{StorageService.SafeName(va.Label)}_vs_{StorageService.SafeName(vb.Label)}{(full ? "_all_data" : "")}.json";
            return Results.File(Encoding.UTF8.GetBytes(d.ToJsonString()), "application/json", name);
        });

        app.MapGet("/api/versions/{id:int}/pdf", async (int id, Db db, StorageService st) =>
        {
            await using var c = await db.OpenAsync();
            var path = await c.ExecuteScalarAsync<string?>("SELECT StoragePath FROM xiq.DrawingVersions WHERE VersionId = @Id;", new { Id = id });
            if (string.IsNullOrEmpty(path)) return Results.NotFound(new { error = "No PDF was stored for this version (Storage:SavePdfs was off)." });
            var full = st.FullPath(path);
            if (!File.Exists(full)) return Results.NotFound(new { error = "The stored PDF is missing from the storage folder.", path = full });
            return Results.File(full, "application/pdf", enableRangeProcessing: true);
        });
    }

    static JsonNode? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonNode.Parse(json); } catch (System.Text.Json.JsonException) { return json; }
    }

    /// <summary>Everything kept about the sheet of one version: the frozen data of the version, and the page, file, checks, PDF text items and drawn lines it came from.</summary>
    static async Task<JsonObject> SheetAsync(Microsoft.Data.SqlClient.SqlConnection c, VersionService.Version v, bool full)
    {
        var r = await c.QueryFirstOrDefaultAsync(@"
SELECT v.PageKey, v.FileName, v.RelativePath, v.Sha256, v.BatchKey, v.TemplateKey, v.FullText, v.AcceptedBy, v.IdenticalToId, v.PrevVersionId,
       d.FileSizeBytes, d.LastModifiedUtc, d.PageCount, d.PdfInfoJson, d.MetaJson, d.UploadedAtUtc,
       p.PageId, p.WidthPt, p.HeightPt, p.IsoSize, p.Orientation, p.Rotation, p.TextQuality, p.WordCount, p.Method, p.TemplateVersion, p.MatchScore,
       p.AnchorsFound, p.AnchorsTotal, p.ShiftXMm, p.ShiftYMm, p.CellsRead, p.ProjectNumber, p.MinConfidence, p.Status,
       (SELECT TOP 1 t.Name FROM xiq.Templates t WHERE t.TemplateKey = v.TemplateKey ORDER BY t.Version DESC) AS TemplateName,
       (SELECT i.* FROM xiq.PageDrawingInfo i WHERE i.PageId = p.PageId FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER) AS InfoJson,
       (SELECT f.Code, f.FieldName, f.Message, f.Source, f.IsResolved, f.RaisedAtUtc FROM xiq.PageFlags f WHERE f.PageId = p.PageId ORDER BY f.PageFlagId FOR JSON PATH, INCLUDE_NULL_VALUES) AS FlagsJson,
       CASE WHEN @Full = 1 THEN CAST(DECOMPRESS(w.RawJson) AS nvarchar(max)) END AS RawJson,
       CASE WHEN @Full = 1 THEN CAST(DECOMPRESS(w.VectorLinesJson) AS nvarchar(max)) END AS LinesJson
FROM xiq.DrawingVersions v
LEFT JOIN xiq.Pages p     ON p.PageId = v.PageId
LEFT JOIN xiq.Documents d ON d.DocumentId = v.DocumentId
LEFT JOIN xiq.PageRaw w   ON w.PageId = p.PageId
WHERE v.VersionId = @Id;", new { Id = v.VersionId, Full = full });
        var o = new JsonObject
        {
            ["version"] = new JsonObject
            {
                ["version_id"] = v.VersionId, ["label"] = v.Label, ["drawing_number"] = v.DrawingNumber, ["revision"] = v.Revision, ["copy"] = v.CopyNo,
                ["stage"] = v.StageCode, ["title"] = v.Title, ["issue_date"] = v.IssueDate?.ToString("yyyy-MM-dd"), ["accepted_by"] = (string?)r?.AcceptedBy,
                ["accepted_utc"] = v.AcceptedAtUtc, ["withdrawn_utc"] = v.WithdrawnAtUtc, ["content_hash"] = v.ContentHash,
                ["identical_to_version_id"] = (int?)r?.IdenticalToId, ["compared_with_version_id"] = (int?)r?.PrevVersionId
            },
            ["page_found"] = r?.PageId is not null,
            ["document"] = new JsonObject
            {
                ["file"] = v.FileName, ["path"] = (string?)r?.RelativePath, ["sha256"] = (string?)r?.Sha256, ["batch"] = v.BatchKey,
                ["size_bytes"] = (long?)r?.FileSizeBytes, ["last_modified_utc"] = (DateTime?)r?.LastModifiedUtc, ["pages"] = (int?)r?.PageCount,
                ["uploaded_utc"] = (DateTime?)r?.UploadedAtUtc, ["pdf_stored"] = v.HasPdf,
                ["pdf_info"] = Parse((string?)r?.PdfInfoJson), ["meta"] = Parse((string?)r?.MetaJson)
            },
            ["sheet"] = new JsonObject
            {
                ["page"] = v.PageNo ?? 1, ["width_mm"] = v.WidthMm, ["height_mm"] = v.HeightMm, ["width_pt"] = (decimal?)r?.WidthPt, ["height_pt"] = (decimal?)r?.HeightPt,
                ["iso"] = (string?)r?.IsoSize, ["orientation"] = (string?)r?.Orientation, ["rotation"] = (int?)r?.Rotation,
                ["text_quality"] = (string?)r?.TextQuality, ["word_count"] = (int?)r?.WordCount
            },
            ["extraction"] = new JsonObject
            {
                ["method"] = (string?)r?.Method, ["template_key"] = (int?)r?.TemplateKey, ["template"] = (string?)r?.TemplateName, ["template_version"] = (int?)r?.TemplateVersion,
                ["match_score"] = (decimal?)r?.MatchScore, ["anchors_found"] = (int?)r?.AnchorsFound, ["anchors_total"] = (int?)r?.AnchorsTotal,
                ["shift_x_mm"] = (decimal?)r?.ShiftXMm, ["shift_y_mm"] = (decimal?)r?.ShiftYMm, ["cells_read"] = (bool?)r?.CellsRead,
                ["min_confidence"] = (decimal?)r?.MinConfidence, ["project_number"] = (string?)r?.ProjectNumber, ["status"] = (string?)r?.Status
            },
            ["drawing_info"] = Parse((string?)r?.InfoJson),
            ["checks"] = Parse((string?)r?.FlagsJson) ?? new JsonArray(),
            ["fields"] = Parse(v.FieldsJson) ?? new JsonArray(),
            ["revisions"] = Parse(v.RevisionsJson) ?? new JsonArray()
        };
        if (!full) return o;
        o["full_text"] = (string?)r?.FullText;
        o["words"] = Parse(v.Words) ?? new JsonArray();
        o["text_pieces"] = new JsonArray(VersionService.Pieces(v).Select(p => (JsonNode)new JsonObject
        {
            ["text"] = p.Text, ["zone"] = p.Zone, ["box_mm"] = new JsonArray(p.X, p.Y, p.X1, p.Y1)
        }).ToArray());
        o["pdf"] = Parse((string?)r?.RawJson);
        o["vector_lines"] = Parse((string?)r?.LinesJson);
        return o;
    }

    static async Task<List<Dictionary<string, object?>>> ListAsync(Microsoft.Data.SqlClient.SqlConnection c, string dwg)
    {
        await VersionService.FillChangesAsync(c, null, drawingNumber: dwg);   // versions without a stored change (from the patch, or a failed try)
        var rows = RegisterApi.Dicts(await c.QueryAsync(@"
SELECT v.VersionId, v.DrawingNumber, v.Revision, v.RevRank, v.CopyNo, v.Title, v.StageCode, v.IssueDate, v.FileName, v.BatchKey,
       v.AcceptedAtUtc, v.AcceptedBy, v.WithdrawnAtUtc, v.PageKey, v.PageId, v.ChangeJson,
       CAST(CASE WHEN ISNULL(v.StoragePath, N'') <> N'' THEN 1 ELSE 0 END AS bit) AS HasPdf,
       CONCAT(ISNULL(NULLIF(i.Revision, N''), N'–'), N'.', i.CopyNo) AS IdenticalTo,
       CONCAT(ISNULL(NULLIF(pv.Revision, N''), N'–'), N'.', pv.CopyNo) AS ComparedWith,
       v.PrevVersionId,
       CAST(CASE WHEN v.WithdrawnAtUtc IS NULL AND NOT EXISTS (
           SELECT 1 FROM xiq.DrawingVersions o WHERE o.DrawingNumber = v.DrawingNumber AND ISNULL(o.Revision, N'') = ISNULL(v.Revision, N'')
             AND o.WithdrawnAtUtc IS NULL AND (o.AcceptedAtUtc > v.AcceptedAtUtc OR (o.AcceptedAtUtc = v.AcceptedAtUtc AND o.VersionId > v.VersionId)))
         THEN 1 ELSE 0 END AS bit) AS IsCurrent
FROM xiq.DrawingVersions v
LEFT JOIN xiq.DrawingVersions i  ON i.VersionId = v.IdenticalToId
LEFT JOIN xiq.DrawingVersions pv ON pv.VersionId = v.PrevVersionId
WHERE v.DrawingNumber = @Dwg
ORDER BY ISNULL(v.RevRank, -1) DESC, v.Revision DESC, v.CopyNo DESC;", new { Dwg = dwg }));
        foreach (var r in rows)
        {
            r["Label"] = $"{(string.IsNullOrWhiteSpace(r["Revision"] as string) ? "–" : r["Revision"])}.{r["CopyNo"]}";
            if (r["IdenticalTo"] is string s && s.EndsWith('.')) r["IdenticalTo"] = null;
            if (r["PrevVersionId"] is null) r["ComparedWith"] = null;
            // the stored change: its one-line summary for the list (the full change comes from compare)
            string? summary = null;
            if (r["ChangeJson"] is string j) { try { summary = (string?)JsonNode.Parse(j)?["summary"]; } catch (System.Text.Json.JsonException) { } }
            r["Summary"] = summary;
            r.Remove("ChangeJson");
        }
        return rows;
    }
}
