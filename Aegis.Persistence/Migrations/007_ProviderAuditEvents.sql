ALTER TABLE dbo.ExecutionAuditEvents
    DROP CONSTRAINT CK_ExecutionAuditEvents_Kind;

ALTER TABLE dbo.ExecutionAuditEvents
    ADD CONSTRAINT CK_ExecutionAuditEvents_Kind
        CHECK (EventKind BETWEEN 0 AND 10);
