CREATE TABLE dbo.ProviderOperationSeals
(
    TenantId uniqueidentifier NOT NULL,
    ExecutionId uniqueidentifier NOT NULL,
    OperationId uniqueidentifier NOT NULL,
    Disposition varchar(24) NOT NULL,
    EvidenceHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
    SealedAt datetimeoffset(7) NOT NULL,
    CONSTRAINT PK_ProviderOperationSeals PRIMARY KEY (TenantId, ExecutionId, OperationId),
    CONSTRAINT CK_ProviderOperationSeals_Disposition CHECK
        ((Disposition = 'RetainedCompletion' AND EvidenceHash IS NULL)
         OR (Disposition IN ('ConfirmedCompleted', 'ConfirmedNotExecuted', 'Abandoned')
             AND EvidenceHash IS NOT NULL AND EvidenceHash NOT LIKE '%[^0-9A-F]%'))
);

GO

CREATE TRIGGER dbo.TR_ProviderOperationSeals_Immutable ON dbo.ProviderOperationSeals
INSTEAD OF UPDATE, DELETE AS
BEGIN
    THROW 50112, 'Provider operation seals are immutable.', 1;
END;

GO

CREATE INDEX IX_ProviderExecutions_Retention
ON dbo.ProviderExecutions (TenantId, UpdatedAt, ExecutionId, OperationId)
INCLUDE (Status, LeaseToken);
