/* Run once in SSMS on the existing ExtractIQ database (do NOT re-run ExtractIQ_Database.sql: that deletes the database).
   Safe to run again. Run patch_2026-12-15_accepted_versions.sql first.

   Extraction rules (15 Dec 2026), found on workspace B-0217:
   1. Scale: "As indicated" (and "AS INDICATED", "As shown") is a valid scale. Only an existing pattern that allows
      AS SHOWN but not AS INDICATED is changed; a pattern edited in Settings to something else is left alone.
   2. PNCA 6 parts drawing number: the last part may end in a letter (24026-LA-APT-00-100-07B). Only the seeded pattern
      is changed.
   Then press Settings > Drawing rules > Check again (or rescan) so pages already read are checked with the new rules. */
USE ExtractIQ;
GO
SET NOCOUNT ON;

UPDATE xiq.FieldDefs
SET Pattern = REPLACE(Pattern, N'AS SHOWN', N'AS SHOWN|AS INDICATED|As shown|As indicated')
WHERE Name = N'Scale' AND Pattern LIKE N'%AS SHOWN%' AND Pattern NOT LIKE N'%INDICATED%';

UPDATE xiq.NumberFormats
SET Pattern = REPLACE(Pattern, N'(?<suffix>\d{2})$', N'(?<suffix>\d{2}[A-Z]?)$'),
    Example = N'24026-AR-T01-02-120-00, 24026-LA-APT-00-100-07B'
WHERE Name = N'PNCA 6 parts' AND Pattern LIKE N'%(?<suffix>\d{2})$';

SELECT Name, Pattern FROM xiq.FieldDefs WHERE Name = N'Scale';
SELECT Name, Pattern, Example FROM xiq.NumberFormats WHERE Name = N'PNCA 6 parts';
GO
