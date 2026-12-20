CREATE TABLE dbo.ProviderExecutions
(
    TenantId uniqueidentifier NOT NULL,
    ExecutionId uniqueidentifier NOT NULL,
    OperationId uniqueidentifier NOT NULL,
    RequestHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    CanReconcile bit NOT NULL,
    GoalAttempt int NULL,
    Status varchar(16) NOT NULL,
    Attempt int NOT NULL,
    ConfirmedAttempt int NULL,
    CallStarted bit NOT NULL,
    LeaseToken uniqueidentifier NULL,
    LeaseUntil datetimeoffset(7) NULL,
    OutputHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
    UpdatedAt datetimeoffset(7) NOT NULL,
    CONSTRAINT PK_ProviderExecutions PRIMARY KEY (TenantId, ExecutionId, OperationId),
    CONSTRAINT CK_ProviderExecutions_Status CHECK
        (Status IN ('NotStarted', 'Dispatching', 'Rejected', 'Uncertain', 'Completed')),
    CONSTRAINT CK_ProviderExecutions_Attempt CHECK (Attempt > 0 AND (GoalAttempt IS NULL OR GoalAttempt > 0)),
    CONSTRAINT CK_ProviderExecutions_Lease CHECK
        ((LeaseToken IS NULL AND LeaseUntil IS NULL AND Status NOT IN ('NotStarted', 'Dispatching'))
         OR (LeaseToken IS NOT NULL AND LeaseUntil IS NOT NULL)),
    CONSTRAINT CK_ProviderExecutions_Hashes CHECK
        (RequestHash NOT LIKE '%[^0-9A-F]%' AND
         ((Status = 'Completed' AND ConfirmedAttempt IS NOT NULL AND ConfirmedAttempt BETWEEN 1 AND Attempt
           AND OutputHash IS NOT NULL AND OutputHash NOT LIKE '%[^0-9A-F]%')
          OR (Status <> 'Completed' AND ConfirmedAttempt IS NULL AND OutputHash IS NULL)))
);

GO

ALTER TABLE dbo.ExecutionWorkItems ADD ProviderRecoveryOnly bit NOT NULL
    CONSTRAINT DF_ExecutionWorkItems_ProviderRecoveryOnly DEFAULT (0);
