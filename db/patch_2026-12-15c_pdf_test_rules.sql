/* Run once in SSMS on the existing ExtractIQ database (do NOT re-run ExtractIQ_Database.sql: that deletes the database).
   Safe to run again. Run patch_2026-12-15b_extraction_rules.sql first.

   Drawing rules (15 Dec 2026), found by reading 2,766 test PDFs (22017, 22036 and 24026 sets):
   1. PNCA 6 parts drawing number: the series may have 2 to 4 characters (02D, 03AB, 11BC), the sheet number may end in a
      letter (107A, 118A) and the last part may have 3 digits (22017-MEP-APT-03-110-200). Only the seeded pattern parts
      are changed; a pattern rewritten in Settings is left alone.
   2. Stage: DM (Dubai Municipality) is a stage word. It counts as an authority submission, and the Stage pattern (when
      one is set in Settings) accepts DM, MUNICIPALITY and FINAL.
   3. Vertical Transport: "LIFT" alone made "PASSENGER LIFT ... SECTIONS" (architecture) and "LIFT & SLIDE DOOR" (facade)
      read as vertical transport. The title words are now specific to lift equipment. Only the seeded list is changed.
      Facade also counts SLIDE DOOR and SLIDING DOOR, so a facade lift & slide door sheet is not read as architecture.
   Then press Settings > Drawing rules > Check again (or rescan) so pages already read are checked with the new rules. */
USE ExtractIQ;
GO
SET NOCOUNT ON;

/* 1. drawing number */
UPDATE xiq.NumberFormats
SET Pattern = REPLACE(Pattern, N'(?<series>[A-Z0-9]{2})-', N'(?<series>[A-Z0-9]{2,4})-')
WHERE Name = N'PNCA 6 parts' AND Pattern LIKE N'%(?<series>![A-Z0-9]{2})-%' ESCAPE N'!';

UPDATE xiq.NumberFormats
SET Pattern = REPLACE(Pattern, N'(?<sheet>\d{3,4})-', N'(?<sheet>\d{3,4}[A-Z]?)-')
WHERE Name = N'PNCA 6 parts' AND Pattern LIKE N'%(?<sheet>\d{3,4})-%';

UPDATE xiq.NumberFormats
SET Pattern = REPLACE(Pattern, N'(?<suffix>\d{2}[A-Z]?)$', N'(?<suffix>\d{2,3}[A-Z]?)$'),
    Example = N'24026-AR-T01-02-120-00, 24026-LA-APT-00-100-07B, 22017-EE-APT-03AB-118A-01'
WHERE Name = N'PNCA 6 parts' AND Pattern LIKE N'%(?<suffix>\d{2}![A-Z]?)$' ESCAPE N'!';

/* 2. stage */
UPDATE xiq.Stages
SET Keywords = Keywords + N'|DM|DUBAI MUNICIPALITY|MUNICIPALITY'
WHERE Code = N'AUTH' AND Keywords NOT LIKE N'%|DM|%' AND Keywords NOT LIKE N'%|DM';

UPDATE xiq.FieldDefs
SET Pattern = REPLACE(Pattern, N'(?:(?:IFC|', N'(?:(?:IFC|DM|MUNICIPALITY|FINAL|')
WHERE Name = N'Stage' AND Pattern LIKE N'^(?:(?:IFC|%' AND Pattern NOT LIKE N'%|DM|%';

/* 3. vertical transport */
UPDATE xiq.Disciplines
SET TitleKeywords = N'ELEVATOR|ESCALATOR|TRAVELATOR|LIFT SHAFT|LIFT PIT|LIFT MACHINE|LIFT CAR'
WHERE Code = N'VT' AND TitleKeywords = N'LIFT|ELEVATOR|ESCALATOR';

UPDATE xiq.Disciplines
SET TitleKeywords = TitleKeywords + N'|SLIDE DOOR|SLIDING DOOR'
WHERE Code = N'FC' AND TitleKeywords NOT LIKE N'%SLIDE DOOR%';

SELECT Name, Pattern, Example FROM xiq.NumberFormats WHERE Name = N'PNCA 6 parts';
SELECT Code, Keywords FROM xiq.Stages WHERE Code = N'AUTH';
SELECT Name, Pattern FROM xiq.FieldDefs WHERE Name = N'Stage';
SELECT Code, TitleKeywords FROM xiq.Disciplines WHERE Code IN (N'VT', N'FC');
GO
