-- One run per scheduled time, whatever happens above the database. Separate from 002 because a batch cannot index a column it adds.
CREATE UNIQUE INDEX UX_Tockoo_DagRuns_Scheduled ON Tockoo_DagRuns(DagId, ScheduledForUtc) WHERE ScheduledForUtc IS NOT NULL;
