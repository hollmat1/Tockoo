-- DAGs that start after other DAGs. The pending run is the newest one that met the condition and has not started anything yet.
CREATE TABLE Tockoo_DagLinks(
  DagId nvarchar(100) NOT NULL, UpstreamDagId nvarchar(100) NOT NULL, Condition nvarchar(20) NOT NULL,
  PendingRunId nvarchar(64) NULL, PendingUtc datetime2(3) NULL,
  CONSTRAINT PK_Tockoo_DagLinks PRIMARY KEY(DagId, UpstreamDagId));
CREATE INDEX IX_Tockoo_DagLinks_Upstream ON Tockoo_DagLinks(UpstreamDagId);

-- Which runs a run was started after. Also makes sure that one run never starts the same DAG twice.
CREATE TABLE Tockoo_RunUpstreams(
  RunId nvarchar(64) NOT NULL CONSTRAINT FK_Tockoo_RunUpstreams_Run REFERENCES Tockoo_DagRuns(RunId) ON DELETE CASCADE,
  UpstreamRunId nvarchar(64) NOT NULL, DagId nvarchar(100) NOT NULL,
  CONSTRAINT PK_Tockoo_RunUpstreams PRIMARY KEY(RunId, UpstreamRunId));
CREATE UNIQUE INDEX UX_Tockoo_RunUpstreams_Once ON Tockoo_RunUpstreams(UpstreamRunId, DagId);
