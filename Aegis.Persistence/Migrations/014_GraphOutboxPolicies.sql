ALTER TABLE dbo.ExecutionGraphOutbox ADD
    AttemptsInCycle int NOT NULL CONSTRAINT DF_ExecutionGraphOutbox_AttemptsInCycle DEFAULT (0),
    DeadLetteredAt datetimeoffset(7) NULL,
    DeadLetterToken uniqueidentifier NULL,
    DeadLetterReason varchar(24) NULL;

GO

ALTER TABLE dbo.ExecutionGraphOutbox ADD CONSTRAINT CK_ExecutionGraphOutbox_DeadLetter CHECK
    (AttemptsInCycle >= 0 AND
     ((DeadLetteredAt IS NULL AND DeadLetterToken IS NULL AND DeadLetterReason IS NULL)
      OR (DeadLetteredAt IS NOT NULL AND DeadLetterToken IS NOT NULL AND DeadLetterReason IS NOT NULL
          AND DeadLetterReason IN ('SinkFailure', 'LeaseExpired', 'AttemptLimit')
          AND DeliveredAt IS NULL AND LeaseToken IS NULL AND NextAttemptAt IS NULL)));

CREATE INDEX IX_ExecutionGraphOutbox_DeadLetter
    ON dbo.ExecutionGraphOutbox (TenantId, DeadLetteredAt, OutboxId)
    WHERE DeadLetteredAt IS NOT NULL;
