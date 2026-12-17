/* ExtractIQ patch, 17 Dec 2026: comments and markups read from a sheet.
   - xiq.PageComments: one row per PDF annotation or markup burned into the page (note, cloud, box, arrow…), with its text,
     colour, position and the sheet text it surrounds. Filled when a page is saved; the app works without this patch
     (markups are then kept with the page only, and the register shows no Markups column).
   Safe to run more than once. Run after patch_2026-12-15c. */
USE ExtractIQ;
GO
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
IF OBJECT_ID(N'xiq.PageComments') IS NULL
BEGIN
    /* Comments and markups put on a sheet after it was issued: PDF annotations, and markups burned into the page (notes, clouds, boxes, arrows).
       Read in the browser; positions are fractions of the page (0-1, top-left origin). */
    CREATE TABLE xiq.PageComments (
        PageCommentId   int IDENTITY PRIMARY KEY,
        PageId          int NOT NULL REFERENCES xiq.Pages(PageId) ON DELETE CASCADE,
        Seq             int NOT NULL,                              -- number on the sheet, top to bottom
        Kind            nvarchar(30) NOT NULL,                     -- Note, Comment, Rectangle, Cloud, Ellipse, Arrow, Line, Freehand, Highlight…
        Source          nvarchar(12) NOT NULL,                     -- Drawn (burned into the page) / Annotation (PDF comment)
        CommentText     nvarchar(max) NULL,
        AboutText       nvarchar(max) NULL,                        -- sheet text the markup surrounds
        NearSeq         int NULL,                                  -- a note next to another markup
        Author          nvarchar(200) NULL,                        -- PDF comments only
        CommentDate     nvarchar(40) NULL,                         -- PDF comments only (ISO)
        Colour          nvarchar(9) NULL,                          -- #rrggbb
        LineWidthMm     float NULL,
        X0 float NULL, Y0 float NULL, X1 float NULL, Y1 float NULL,
        CONSTRAINT UX_PageComments UNIQUE (PageId, Seq)
    );
END
GO
/* pages saved before this patch: take the markups already kept with the page */
INSERT xiq.PageComments (PageId, Seq, Kind, Source, CommentText, AboutText, NearSeq, Author, CommentDate, Colour, LineWidthMm, X0, Y0, X1, Y1)
SELECT r.PageId, CAST(m.[key] AS int) + 1, LEFT(ISNULL(JSON_VALUE(m.value, '$.kind'), N'Markup'), 30), LEFT(ISNULL(JSON_VALUE(m.value, '$.src'), N'Drawn'), 12),
       NULLIF(JSON_VALUE(m.value, '$.text'), N''), NULLIF(JSON_VALUE(m.value, '$.about'), N''), TRY_CAST(JSON_VALUE(m.value, '$.near') AS int),
       NULLIF(LEFT(JSON_VALUE(m.value, '$.author'), 200), N''), NULLIF(LEFT(JSON_VALUE(m.value, '$.date'), 40), N''), LEFT(JSON_VALUE(m.value, '$.color'), 9),
       TRY_CAST(JSON_VALUE(m.value, '$.lw') AS float), TRY_CAST(JSON_VALUE(m.value, '$.box[0]') AS float), TRY_CAST(JSON_VALUE(m.value, '$.box[1]') AS float),
       TRY_CAST(JSON_VALUE(m.value, '$.box[2]') AS float), TRY_CAST(JSON_VALUE(m.value, '$.box[3]') AS float)
FROM xiq.PageRaw r
CROSS APPLY OPENJSON(r.StateJson, '$.markups') m
WHERE ISJSON(r.StateJson) = 1 AND NOT EXISTS (SELECT 1 FROM xiq.PageComments c WHERE c.PageId = r.PageId);
GO
PRINT 'patch_2026-12-17_page_comments applied';
