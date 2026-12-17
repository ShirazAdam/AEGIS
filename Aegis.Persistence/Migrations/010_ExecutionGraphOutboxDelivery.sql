ALTER TABLE dbo.ExecutionGraphOutbox ADD
    LeaseOwner nvarchar(128) NULL,
    LeaseToken uniqueidentifier NULL,
    LeaseUntil datetimeoffset(7) NULL,
    NextAttemptAt datetimeoffset(7) NULL,
    AttemptCount bigint NOT NULL CONSTRAINT DF_ExecutionGraphOutbox_AttemptCount DEFAULT (0),
    DeliveredAt datetimeoffset(7) NULL;

GO

ALTER TABLE dbo.ExecutionGraphOutbox ADD CONSTRAINT CK_ExecutionGraphOutbox_Lease CHECK
    ((LeaseOwner IS NULL AND LeaseToken IS NULL AND LeaseUntil IS NULL)
     OR (LeaseOwner IS NOT NULL AND LeaseToken IS NOT NULL AND LeaseUntil IS NOT NULL));

CREATE INDEX IX_ExecutionGraphOutbox_Delivery
    ON dbo.ExecutionGraphOutbox (TenantId, DeliveredAt, NextAttemptAt, LeaseUntil, OccurredAt, OutboxId);
