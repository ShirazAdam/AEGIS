CREATE TABLE dbo.ExecutionAuditEvents
(
    TenantId uniqueidentifier NOT NULL,
    ExecutionId uniqueidentifier NOT NULL,
    SequenceNumber bigint NOT NULL,
    EventId uniqueidentifier NOT NULL,
    EventKind int NOT NULL,
    EventName nvarchar(128) NOT NULL,
    ActorId nvarchar(256) NOT NULL,
    OperationId uniqueidentifier NULL,
    Phase int NOT NULL,
    OccurredAt datetimeoffset(7) NOT NULL,
    RecordedAt datetimeoffset(7) NOT NULL,
    AttributesJson nvarchar(max) NOT NULL,
    PreviousHash varchar(64) NOT NULL,
    EventHash varchar(64) NOT NULL,
    CONSTRAINT PK_ExecutionAuditEvents
        PRIMARY KEY (TenantId, ExecutionId, SequenceNumber),
    CONSTRAINT UQ_ExecutionAuditEvents_Tenant_Event
        UNIQUE (TenantId, EventId),
    CONSTRAINT CK_ExecutionAuditEvents_Sequence
        CHECK (SequenceNumber > 0),
    CONSTRAINT CK_ExecutionAuditEvents_Kind
        CHECK (EventKind BETWEEN 0 AND 9),
    CONSTRAINT CK_ExecutionAuditEvents_Phase
        CHECK (Phase BETWEEN 0 AND 3),
    CONSTRAINT CK_ExecutionAuditEvents_AttributesJson
        CHECK (ISJSON(AttributesJson) = 1),
    CONSTRAINT CK_ExecutionAuditEvents_Hashes
        CHECK
        (
            LEN(PreviousHash) = 64 AND PreviousHash NOT LIKE '%[^0-9A-Fa-f]%'
            AND LEN(EventHash) = 64 AND EventHash NOT LIKE '%[^0-9A-Fa-f]%'
        )
);

CREATE INDEX IX_ExecutionAuditEvents_Tenant_Execution
    ON dbo.ExecutionAuditEvents (TenantId, ExecutionId, SequenceNumber)
    INCLUDE (EventId, EventHash);

GO

CREATE TRIGGER dbo.TR_ExecutionAuditEvents_AppendOnly
ON dbo.ExecutionAuditEvents
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    ;THROW 51010, 'Execution audit events are append-only.', 1;
END;
