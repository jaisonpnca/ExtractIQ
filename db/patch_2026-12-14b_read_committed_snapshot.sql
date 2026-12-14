/* Run once in SSMS on the existing ExtractIQ database (do NOT re-run ExtractIQ_Database.sql: that deletes the database).
   Safe to run again.

   Turns on READ_COMMITTED_SNAPSHOT. Readers then see the last committed rows instead of waiting for writers.
   Without it, loading the app (GET /api/pages) while uploads replace earlier copies or pages are being saved can be
   blocked or chosen as a deadlock victim, and the page list arrives cut off ("Loading from the local server failed").

   Stop the ExtractIQ app first: the change needs the database to itself for a moment
   (WITH ROLLBACK IMMEDIATE ends any other open connection to it). */
USE master;
GO
IF EXISTS (SELECT 1 FROM sys.databases WHERE name = N'ExtractIQ' AND is_read_committed_snapshot_on = 0)
    ALTER DATABASE ExtractIQ SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;
GO
SELECT name, is_read_committed_snapshot_on FROM sys.databases WHERE name = N'ExtractIQ';
GO
