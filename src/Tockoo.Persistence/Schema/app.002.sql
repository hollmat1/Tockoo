-- Cron schedules. Cron is NULL when the DAG no longer has a schedule; the row stays so that a pause is not forgotten.
CREATE TABLE Tockoo_Schedules(
  DagId nvarchar(100) NOT NULL CONSTRAINT PK_Tockoo_Schedules PRIMARY KEY,
  Cron nvarchar(100) NULL, TimeZone nvarchar(100) NULL,
  Paused bit NOT NULL CONSTRAINT DF_Tockoo_Schedules_Paused DEFAULT 0,
  NextUtc datetime2(3) NULL, LastDueUtc datetime2(3) NULL, LastRunId nvarchar(64) NULL, LastResult nvarchar(1000) NULL);

ALTER TABLE Tockoo_DagRuns ADD ScheduledForUtc datetime2(3) NULL;
