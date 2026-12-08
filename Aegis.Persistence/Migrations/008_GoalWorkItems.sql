CREATE TABLE dbo.ExecutionWorkItems
(
    WorkId uniqueidentifier NOT NULL CONSTRAINT PK_ExecutionWorkItems PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    ExecutionId uniqueidentifier NOT NULL,
    OperationId uniqueidentifier NOT NULL,
    GoalId uniqueidentifier NOT NULL,
    TaskId uniqueidentifier NOT NULL,
    SubjectId nvarchar(256) NOT NULL,
    ActorId nvarchar(256) NOT NULL,
    ContentSha256 varchar(64) NOT NULL,
    SubmittedAt datetimeoffset(7) NOT NULL,
    Status varchar(16) NOT NULL,
    Attempt int NOT NULL CONSTRAINT DF_ExecutionWorkItems_Attempt DEFAULT (0),
    NextAttemptAt datetimeoffset(7) NOT NULL,
    LeaseToken uniqueidentifier NULL,
    LeaseOwner nvarchar(128) NULL,
    LeaseUntil datetimeoffset(7) NULL,
    DispatchStartedAt datetimeoffset(7) NULL,
    LastErrorCode varchar(128) NULL,
    CompletedAt datetimeoffset(7) NULL,
    CONSTRAINT UQ_ExecutionWorkItems_Tenant_Operation UNIQUE (TenantId, OperationId),
    CONSTRAINT CK_ExecutionWorkItems_Status
        CHECK (Status IN ('Pending', 'Leased', 'Dispatching', 'Completed', 'Failed', 'Uncertain')),
    CONSTRAINT CK_ExecutionWorkItems_Attempt CHECK (Attempt >= 0),
    CONSTRAINT CK_ExecutionWorkItems_ContentHash
        CHECK (LEN(ContentSha256) = 64 AND ContentSha256 NOT LIKE '%[^0-9A-Fa-f]%')
);

CREATE INDEX IX_ExecutionWorkItems_Claim
    ON dbo.ExecutionWorkItems (Status, NextAttemptAt, SubmittedAt)
    INCLUDE (WorkId, TenantId, ExecutionId, OperationId, GoalId, TaskId, Attempt, LeaseUntil);

CREATE INDEX IX_ExecutionWorkItems_ExpiredLease
    ON dbo.ExecutionWorkItems (Status, LeaseUntil)
    INCLUDE (WorkId, DispatchStartedAt);
