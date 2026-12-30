-- All text columns are Unicode because parameters are. A varchar key compared with an nvarchar parameter cannot use its index,
-- and the resulting scans lock rows of other runs and deadlock.
CREATE TABLE Tockoo_DagRevisionPins(
  DagId nvarchar(100) NOT NULL, Revision nvarchar(100) NOT NULL, ContentHash nchar(64) NOT NULL,
  CONSTRAINT PK_Tockoo_DagRevisionPins PRIMARY KEY(DagId, Revision));

CREATE TABLE Tockoo_DagRuns(
  RunId nvarchar(64) NOT NULL CONSTRAINT PK_Tockoo_DagRuns PRIMARY KEY,
  DagId nvarchar(100) NOT NULL, Revision nvarchar(100) NOT NULL, ContentHash nchar(64) NOT NULL,
  SnapshotJson nvarchar(max) NOT NULL,
  DtfxInstanceId nvarchar(100) NOT NULL, Generation int NOT NULL, AppliedSequence bigint NOT NULL,
  Status nvarchar(30) NOT NULL, CancelRequested bit NOT NULL CONSTRAINT DF_Tockoo_DagRuns_Cancel DEFAULT 0,
  CreatedUtc datetime2(3) NOT NULL, StartedUtc datetime2(3) NULL, EndedUtc datetime2(3) NULL,
  CreatedBy nvarchar(200) NOT NULL, TraceParent nvarchar(60) NULL);
CREATE INDEX IX_Tockoo_DagRuns_Created ON Tockoo_DagRuns(CreatedUtc DESC, RunId DESC) INCLUDE(DagId, Status);
CREATE INDEX IX_Tockoo_DagRuns_Dag ON Tockoo_DagRuns(DagId, CreatedUtc DESC);
CREATE INDEX IX_Tockoo_DagRuns_Status ON Tockoo_DagRuns(Status, EndedUtc);

CREATE TABLE Tockoo_JobRuns(
  RunId nvarchar(64) NOT NULL CONSTRAINT FK_Tockoo_JobRuns_Run REFERENCES Tockoo_DagRuns(RunId) ON DELETE CASCADE,
  JobId nvarchar(100) NOT NULL, AssignedNode nvarchar(100) NOT NULL,
  Status nvarchar(20) NOT NULL, StartedUtc datetime2(3) NULL, EndedUtc datetime2(3) NULL,
  LatestAttempt int NOT NULL, AutoAttemptsUsed int NOT NULL, OutcomeUnknown bit NOT NULL, LastExitCode int NULL,
  CONSTRAINT PK_Tockoo_JobRuns PRIMARY KEY(RunId, JobId));

CREATE TABLE Tockoo_JobAttempts(
  RunId nvarchar(64) NOT NULL, JobId nvarchar(100) NOT NULL, Attempt int NOT NULL,
  CorrelationId nvarchar(64) NOT NULL, TraceId nvarchar(32) NULL, SpanId nvarchar(16) NULL,
  ActualNode nvarchar(200) NULL, Status nvarchar(20) NOT NULL, ExitCode int NULL,
  QueuedUtc datetime2(3) NOT NULL, StartedUtc datetime2(3) NULL, EndedUtc datetime2(3) NULL,
  ErrorSummary nvarchar(2000) NULL, LogsTruncated bit NOT NULL CONSTRAINT DF_Tockoo_JobAttempts_Trunc DEFAULT 0,
  CONSTRAINT PK_Tockoo_JobAttempts PRIMARY KEY(RunId, JobId, Attempt),
  CONSTRAINT FK_Tockoo_JobAttempts_Job FOREIGN KEY(RunId, JobId) REFERENCES Tockoo_JobRuns(RunId, JobId) ON DELETE CASCADE);
CREATE UNIQUE INDEX IX_Tockoo_JobAttempts_Correlation ON Tockoo_JobAttempts(CorrelationId);

CREATE TABLE Tockoo_JobLogChunks(
  RunId nvarchar(64) NOT NULL, JobId nvarchar(100) NOT NULL, Attempt int NOT NULL,
  Stream nvarchar(6) NOT NULL, Sequence int NOT NULL, Content nvarchar(max) NOT NULL, TimestampUtc datetime2(3) NOT NULL,
  CONSTRAINT PK_Tockoo_JobLogChunks PRIMARY KEY(RunId, JobId, Attempt, Stream, Sequence),
  CONSTRAINT FK_Tockoo_JobLogChunks_Attempt FOREIGN KEY(RunId, JobId, Attempt) REFERENCES Tockoo_JobAttempts(RunId, JobId, Attempt) ON DELETE CASCADE);

CREATE TABLE Tockoo_DispatchCommands(
  CommandId uniqueidentifier NOT NULL CONSTRAINT PK_Tockoo_DispatchCommands PRIMARY KEY NONCLUSTERED,
  RunId nvarchar(64) NOT NULL, JobId nvarchar(100) NOT NULL, Attempt int NOT NULL,
  TargetNode nvarchar(100) NOT NULL, Status nvarchar(20) NOT NULL,
  OutcomeUnknown bit NOT NULL CONSTRAINT DF_Tockoo_Dispatch_Unknown DEFAULT 0,
  CancelRequested bit NOT NULL CONSTRAINT DF_Tockoo_Dispatch_Cancel DEFAULT 0,
  LeaseOwner nvarchar(64) NULL, LeaseUntilUtc datetime2(3) NULL,
  PayloadJson nvarchar(max) NOT NULL, PayloadHash nchar(64) NOT NULL, TraceParent nvarchar(60) NULL,
  CreatedUtc datetime2(3) NOT NULL,
  CONSTRAINT UQ_Tockoo_Dispatch_Attempt UNIQUE CLUSTERED(RunId, JobId, Attempt),
  CONSTRAINT FK_Tockoo_Dispatch_Attempt FOREIGN KEY(RunId, JobId, Attempt) REFERENCES Tockoo_JobAttempts(RunId, JobId, Attempt) ON DELETE CASCADE);
CREATE INDEX IX_Tockoo_Dispatch_Active ON Tockoo_DispatchCommands(TargetNode, Status, CreatedUtc) INCLUDE(LeaseOwner, LeaseUntilUtc)
  WHERE Status IN ('Queued', 'Claimed', 'Running');

CREATE TABLE Tockoo_RunEvents(
  EventId bigint IDENTITY NOT NULL CONSTRAINT PK_Tockoo_RunEvents PRIMARY KEY,
  RunId nvarchar(64) NOT NULL CONSTRAINT FK_Tockoo_RunEvents_Run REFERENCES Tockoo_DagRuns(RunId) ON DELETE CASCADE,
  Kind nvarchar(20) NOT NULL, PayloadJson nvarchar(max) NOT NULL,
  CreatedUtc datetime2(3) NOT NULL, DeliveredUtc datetime2(3) NULL);
CREATE INDEX IX_Tockoo_RunEvents_Pending ON Tockoo_RunEvents(EventId) INCLUDE(RunId, Kind) WHERE DeliveredUtc IS NULL;
CREATE INDEX IX_Tockoo_RunEvents_Run ON Tockoo_RunEvents(RunId, EventId) INCLUDE(Kind);

CREATE TABLE Tockoo_NodeHeartbeats(
  NodeId nvarchar(100) NOT NULL CONSTRAINT PK_Tockoo_NodeHeartbeats PRIMARY KEY,
  InstanceId nvarchar(64) NOT NULL, HostName nvarchar(200) NOT NULL, LastSeenUtc datetime2(3) NOT NULL,
  Version nvarchar(100) NOT NULL, CapabilitiesJson nvarchar(max) NOT NULL, MaxConcurrent int NOT NULL, Status nvarchar(20) NOT NULL);

CREATE TABLE Tockoo_AuditEvents(
  Id bigint IDENTITY NOT NULL CONSTRAINT PK_Tockoo_AuditEvents PRIMARY KEY,
  Actor nvarchar(200) NOT NULL, Action nvarchar(50) NOT NULL, Target nvarchar(400) NOT NULL,
  TimestampUtc datetime2(3) NOT NULL, Metadata nvarchar(max) NULL);

CREATE TABLE Tockoo_IdempotencyRecords(
  OperationId nchar(64) NOT NULL CONSTRAINT PK_Tockoo_Idempotency PRIMARY KEY,
  RequestHash nchar(64) NOT NULL, ResultJson nvarchar(max) NOT NULL, CreatedUtc datetime2(3) NOT NULL);
