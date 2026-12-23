CREATE TABLE dbo.DataDiscoveryRuns
(
    TenantId uniqueidentifier NOT NULL,
    RunId uniqueidentifier NOT NULL,
    ConnectorId varchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    SourceId varchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    SourceKind varchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
    ExecutionId uniqueidentifier NOT NULL,
    ActorId nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
    SubjectId nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
    Status varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
    Attempt int NOT NULL,
    StartedAt datetimeoffset(7) NOT NULL,
    LeaseUntil datetimeoffset(7) NULL,
    FinishedAt datetimeoffset(7) NULL,
    SeenAssets int NOT NULL,
    StaledAssets int NOT NULL,
    ReasonCode varchar(64) COLLATE Latin1_General_100_BIN2 NULL,
    CONSTRAINT PK_DataDiscoveryRuns PRIMARY KEY (TenantId, RunId),
    CONSTRAINT UQ_DataDiscoveryRuns_Source UNIQUE (TenantId, ConnectorId, SourceId, SourceKind, RunId),
    CONSTRAINT FK_DataDiscoveryRuns_Source FOREIGN KEY (TenantId, ConnectorId, SourceId, SourceKind)
        REFERENCES dbo.DataCatalogueSources (TenantId, ConnectorId, SourceId, SourceKind),
    CONSTRAINT CK_DataDiscoveryRuns_State CHECK
    (
        (Status = 'Pending' AND Attempt = 0 AND LeaseUntil IS NULL AND FinishedAt IS NULL) OR
        (Status = 'Running' AND Attempt > 0 AND LeaseUntil IS NOT NULL AND FinishedAt IS NULL) OR
        (Status IN ('Complete', 'Partial', 'Failed', 'Cancelled') AND Attempt >= 0
         AND LeaseUntil IS NULL AND FinishedAt IS NOT NULL)
    ),
    CONSTRAINT CK_DataDiscoveryRuns_Counts CHECK
    (
        SeenAssets BETWEEN 0 AND 100 AND StaledAssets BETWEEN 0 AND 1000
        AND (Status = 'Complete' OR StaledAssets = 0)
    )
);

CREATE UNIQUE INDEX UX_DataDiscoveryRuns_RunningSource
    ON dbo.DataDiscoveryRuns (TenantId, ConnectorId, SourceId, SourceKind)
    WHERE Status = 'Running';
GO

ALTER TABLE dbo.DataCatalogueSources ADD DiscoveryAuthorityId uniqueidentifier NULL;
ALTER TABLE dbo.DataCatalogueAssets ADD
    LastSeenAt datetimeoffset(7) NULL,
    LastSeenRunId uniqueidentifier NULL,
    StaleSinceRunId uniqueidentifier NULL;
GO

ALTER TABLE dbo.DataCatalogueAssets ADD
    CONSTRAINT CK_DataCatalogueAssets_LastSeen CHECK
        ((LastSeenAt IS NULL AND LastSeenRunId IS NULL) OR (LastSeenAt IS NOT NULL AND LastSeenRunId IS NOT NULL)),
    CONSTRAINT FK_DataCatalogueAssets_LastSeenRun
        FOREIGN KEY (TenantId, ConnectorId, SourceId, SourceKind, LastSeenRunId)
        REFERENCES dbo.DataDiscoveryRuns (TenantId, ConnectorId, SourceId, SourceKind, RunId),
    CONSTRAINT FK_DataCatalogueAssets_StaleRun
        FOREIGN KEY (TenantId, ConnectorId, SourceId, SourceKind, StaleSinceRunId)
        REFERENCES dbo.DataDiscoveryRuns (TenantId, ConnectorId, SourceId, SourceKind, RunId);

CREATE INDEX IX_DataCatalogueAssets_Stale
    ON dbo.DataCatalogueAssets (TenantId, ConnectorId, SourceId, SourceKind, AssetId)
    INCLUDE (StaleSinceRunId)
    WHERE StaleSinceRunId IS NOT NULL;
