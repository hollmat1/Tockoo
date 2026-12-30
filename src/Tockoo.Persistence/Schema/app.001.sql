-- All text columns are Unicode because parameters are. A varchar key compared with an nvarchar parameter cannot use its index,
-- and the resulting scans lock rows of other runs and deadlock.
CREATE TABLE DagRevisionPins(
  DagId nvarchar(100) NOT NULL, Revision nvarchar(100) NOT NULL, ContentHash nchar(64) NOT NULL,
  CONSTRAINT PK_DagRevisionPins PRIMARY KEY(DagId, Revision));

CREATE TABLE DagRuns(
  RunId nvarchar(64) NOT NULL CONSTRAINT PK_DagRuns PRIMARY KEY,
  DagId nvarchar(100) NOT NULL, Revision nvarchar(100) NOT NULL, ContentHash nchar(64) NOT NULL,
  SnapshotJson nvarchar(max) NOT NULL,
  DtfxInstanceId nvarchar(100) NOT NULL, Generation int NOT NULL, AppliedSequence bigint NOT NULL,
  Status nvarchar(30) NOT NULL, CancelRequested bit NOT NULL CONSTRAINT DF_DagRuns_Cancel DEFAULT 0,
  CreatedUtc datetime2(3) NOT NULL, StartedUtc datetime2(3) NULL, EndedUtc datetime2(3) NULL,
  CreatedBy nvarchar(200) NOT NULL, TraceParent nvarchar(60) NULL);
CREATE INDEX IX_DagRuns_Created ON DagRuns(CreatedUtc DESC, RunId DESC) INCLUDE(DagId, Status);
CREATE INDEX IX_DagRuns_Dag ON DagRuns(DagId, CreatedUtc DESC);
CREATE INDEX IX_DagRuns_Status ON DagRuns(Status, EndedUtc);

CREATE TABLE JobRuns(
  RunId nvarchar(64) NOT NULL CONSTRAINT FK_JobRuns_Run REFERENCES DagRuns(RunId) ON DELETE CASCADE,
  JobId nvarchar(100) NOT NULL, AssignedNode nvarchar(100) NOT NULL,
  Status nvarchar(20) NOT NULL, StartedUtc datetime2(3) NULL, EndedUtc datetime2(3) NULL,
  LatestAttempt int NOT NULL, AutoAttemptsUsed int NOT NULL, OutcomeUnknown bit NOT NULL, LastExitCode int NULL,
  CONSTRAINT PK_JobRuns PRIMARY KEY(RunId, JobId));

CREATE TABLE JobAttempts(
  RunId nvarchar(64) NOT NULL, JobId nvarchar(100) NOT NULL, Attempt int NOT NULL,
  CorrelationId nvarchar(64) NOT NULL, TraceId nvarchar(32) NULL, SpanId nvarchar(16) NULL,
  ActualNode nvarchar(200) NULL, Status nvarchar(20) NOT NULL, ExitCode int NULL,
  QueuedUtc datetime2(3) NOT NULL, StartedUtc datetime2(3) NULL, EndedUtc datetime2(3) NULL,
  ErrorSummary nvarchar(2000) NULL, LogsTruncated bit NOT NULL CONSTRAINT DF_JobAttempts_Trunc DEFAULT 0,
  CONSTRAINT PK_JobAttempts PRIMARY KEY(RunId, JobId, Attempt),
  CONSTRAINT FK_JobAttempts_Job FOREIGN KEY(RunId, JobId) REFERENCES JobRuns(RunId, JobId) ON DELETE CASCADE);
CREATE UNIQUE INDEX IX_JobAttempts_Correlation ON JobAttempts(CorrelationId);

CREATE TABLE JobLogChunks(
  RunId nvarchar(64) NOT NULL, JobId nvarchar(100) NOT NULL, Attempt int NOT NULL,
  Stream nvarchar(6) NOT NULL, Sequence int NOT NULL, Content nvarchar(max) NOT NULL, TimestampUtc datetime2(3) NOT NULL,
  CONSTRAINT PK_JobLogChunks PRIMARY KEY(RunId, JobId, Attempt, Stream, Sequence),
  CONSTRAINT FK_JobLogChunks_Attempt FOREIGN KEY(RunId, JobId, Attempt) REFERENCES JobAttempts(RunId, JobId, Attempt) ON DELETE CASCADE);

CREATE TABLE DispatchCommands(
  CommandId uniqueidentifier NOT NULL CONSTRAINT PK_DispatchCommands PRIMARY KEY NONCLUSTERED,
  RunId nvarchar(64) NOT NULL, JobId nvarchar(100) NOT NULL, Attempt int NOT NULL,
  TargetNode nvarchar(100) NOT NULL, Status nvarchar(20) NOT NULL,
  OutcomeUnknown bit NOT NULL CONSTRAINT DF_Dispatch_Unknown DEFAULT 0,
  CancelRequested bit NOT NULL CONSTRAINT DF_Dispatch_Cancel DEFAULT 0,
  LeaseOwner nvarchar(64) NULL, LeaseUntilUtc datetime2(3) NULL,
  PayloadJson nvarchar(max) NOT NULL, PayloadHash nchar(64) NOT NULL, TraceParent nvarchar(60) NULL,
  CreatedUtc datetime2(3) NOT NULL,
  CONSTRAINT UQ_Dispatch_Attempt UNIQUE CLUSTERED(RunId, JobId, Attempt),
  CONSTRAINT FK_Dispatch_Attempt FOREIGN KEY(RunId, JobId, Attempt) REFERENCES JobAttempts(RunId, JobId, Attempt) ON DELETE CASCADE);
CREATE INDEX IX_Dispatch_Active ON DispatchCommands(TargetNode, Status, CreatedUtc) INCLUDE(LeaseOwner, LeaseUntilUtc)
  WHERE Status IN ('Queued', 'Claimed', 'Running');

CREATE TABLE RunEvents(
  EventId bigint IDENTITY NOT NULL CONSTRAINT PK_RunEvents PRIMARY KEY,
  RunId nvarchar(64) NOT NULL CONSTRAINT FK_RunEvents_Run REFERENCES DagRuns(RunId) ON DELETE CASCADE,
  Kind nvarchar(20) NOT NULL, PayloadJson nvarchar(max) NOT NULL,
  CreatedUtc datetime2(3) NOT NULL, DeliveredUtc datetime2(3) NULL);
CREATE INDEX IX_RunEvents_Pending ON RunEvents(EventId) INCLUDE(RunId, Kind) WHERE DeliveredUtc IS NULL;
CREATE INDEX IX_RunEvents_Run ON RunEvents(RunId, EventId) INCLUDE(Kind);

CREATE TABLE NodeHeartbeats(
  NodeId nvarchar(100) NOT NULL CONSTRAINT PK_NodeHeartbeats PRIMARY KEY,
  InstanceId nvarchar(64) NOT NULL, HostName nvarchar(200) NOT NULL, LastSeenUtc datetime2(3) NOT NULL,
  Version nvarchar(100) NOT NULL, CapabilitiesJson nvarchar(max) NOT NULL, MaxConcurrent int NOT NULL, Status nvarchar(20) NOT NULL);

CREATE TABLE AuditEvents(
  Id bigint IDENTITY NOT NULL CONSTRAINT PK_AuditEvents PRIMARY KEY,
  Actor nvarchar(200) NOT NULL, Action nvarchar(50) NOT NULL, Target nvarchar(400) NOT NULL,
  TimestampUtc datetime2(3) NOT NULL, Metadata nvarchar(max) NULL);

CREATE TABLE IdempotencyRecords(
  OperationId nchar(64) NOT NULL CONSTRAINT PK_Idempotency PRIMARY KEY,
  RequestHash nchar(64) NOT NULL, ResultJson nvarchar(max) NOT NULL, CreatedUtc datetime2(3) NOT NULL);
