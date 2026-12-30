CREATE TABLE Tockoo_DagDefinitions(
  DagId nvarchar(100) NOT NULL, Revision nvarchar(100) NOT NULL, SchemaVersion int NOT NULL,
  ContentHash nchar(64) NOT NULL, Json nvarchar(max) NOT NULL, Status nvarchar(20) NOT NULL,
  CreatedUtc datetime2(3) NOT NULL, PublishedUtc datetime2(3) NULL, RowVer rowversion NOT NULL,
  CONSTRAINT PK_Tockoo_DagDefinitions PRIMARY KEY(DagId, Revision));
