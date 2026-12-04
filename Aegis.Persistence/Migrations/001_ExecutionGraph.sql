CREATE TABLE dbo.ExecutionGraphNodes
(
    TenantId uniqueidentifier NOT NULL,
    NodeId uniqueidentifier NOT NULL,
    NodeType int NOT NULL,
    Name nvarchar(max) NOT NULL,
    CreatedAt datetimeoffset(7) NOT NULL,
    AttributesJson nvarchar(max) NOT NULL,
    CONSTRAINT PK_ExecutionGraphNodes PRIMARY KEY (TenantId, NodeId),
    CONSTRAINT CK_ExecutionGraphNodes_NodeType CHECK (NodeType BETWEEN 0 AND 13),
    CONSTRAINT CK_ExecutionGraphNodes_AttributesJson CHECK (ISJSON(AttributesJson) = 1)
);

CREATE TABLE dbo.ExecutionGraphRelationships
(
    TenantId uniqueidentifier NOT NULL,
    RelationshipId uniqueidentifier NOT NULL,
    SourceNodeId uniqueidentifier NOT NULL,
    TargetNodeId uniqueidentifier NOT NULL,
    RelationshipType int NOT NULL,
    CreatedAt datetimeoffset(7) NOT NULL,
    AttributesJson nvarchar(max) NOT NULL,
    CONSTRAINT PK_ExecutionGraphRelationships PRIMARY KEY (TenantId, RelationshipId),
    CONSTRAINT FK_ExecutionGraphRelationships_Source FOREIGN KEY (TenantId, SourceNodeId)
        REFERENCES dbo.ExecutionGraphNodes (TenantId, NodeId),
    CONSTRAINT FK_ExecutionGraphRelationships_Target FOREIGN KEY (TenantId, TargetNodeId)
        REFERENCES dbo.ExecutionGraphNodes (TenantId, NodeId),
    CONSTRAINT CK_ExecutionGraphRelationships_Type CHECK (RelationshipType BETWEEN 0 AND 9),
    CONSTRAINT CK_ExecutionGraphRelationships_NoSelfLink CHECK (SourceNodeId <> TargetNodeId),
    CONSTRAINT CK_ExecutionGraphRelationships_AttributesJson CHECK (ISJSON(AttributesJson) = 1)
);

CREATE INDEX IX_ExecutionGraphRelationships_Source
    ON dbo.ExecutionGraphRelationships (TenantId, SourceNodeId, RelationshipType, RelationshipId);
CREATE INDEX IX_ExecutionGraphRelationships_Target
    ON dbo.ExecutionGraphRelationships (TenantId, TargetNodeId, RelationshipType, RelationshipId);

CREATE TABLE dbo.ExecutionGraphDependencyClosure
(
    TenantId uniqueidentifier NOT NULL,
    AncestorNodeId uniqueidentifier NOT NULL,
    DescendantNodeId uniqueidentifier NOT NULL,
    CONSTRAINT PK_ExecutionGraphDependencyClosure
        PRIMARY KEY (TenantId, AncestorNodeId, DescendantNodeId),
    CONSTRAINT FK_ExecutionGraphDependencyClosure_Ancestor FOREIGN KEY (TenantId, AncestorNodeId)
        REFERENCES dbo.ExecutionGraphNodes (TenantId, NodeId),
    CONSTRAINT FK_ExecutionGraphDependencyClosure_Descendant FOREIGN KEY (TenantId, DescendantNodeId)
        REFERENCES dbo.ExecutionGraphNodes (TenantId, NodeId),
    CONSTRAINT CK_ExecutionGraphDependencyClosure_NoSelfLink CHECK (AncestorNodeId <> DescendantNodeId)
);
CREATE INDEX IX_ExecutionGraphDependencyClosure_Descendant
    ON dbo.ExecutionGraphDependencyClosure (TenantId, DescendantNodeId, AncestorNodeId);

CREATE TABLE dbo.ExecutionGraphAuditEvents
(
    EventId uniqueidentifier NOT NULL CONSTRAINT PK_ExecutionGraphAuditEvents PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    EntityKind nvarchar(32) NOT NULL,
    EntityId uniqueidentifier NOT NULL,
    EventType nvarchar(64) NOT NULL,
    OccurredAt datetimeoffset(7) NOT NULL,
    PayloadJson nvarchar(max) NOT NULL,
    CONSTRAINT CK_ExecutionGraphAuditEvents_PayloadJson CHECK (ISJSON(PayloadJson) = 1)
);
CREATE INDEX IX_ExecutionGraphAuditEvents_Tenant_OccurredAt
    ON dbo.ExecutionGraphAuditEvents (TenantId, OccurredAt, EventId);
CREATE INDEX IX_ExecutionGraphAuditEvents_Entity
    ON dbo.ExecutionGraphAuditEvents (TenantId, EntityKind, EntityId, OccurredAt);

GO

CREATE TRIGGER dbo.TR_ExecutionGraphAuditEvents_AppendOnly
ON dbo.ExecutionGraphAuditEvents
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    ;THROW 51000, 'Execution graph audit events are append-only.', 1;
END;

GO

CREATE TABLE dbo.ExecutionGraphOutbox
(
    OutboxId uniqueidentifier NOT NULL CONSTRAINT PK_ExecutionGraphOutbox PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    EventType nvarchar(64) NOT NULL,
    OccurredAt datetimeoffset(7) NOT NULL,
    PayloadJson nvarchar(max) NOT NULL,
    CONSTRAINT CK_ExecutionGraphOutbox_PayloadJson CHECK (ISJSON(PayloadJson) = 1)
);
CREATE INDEX IX_ExecutionGraphOutbox_Tenant_OccurredAt
    ON dbo.ExecutionGraphOutbox (TenantId, OccurredAt, OutboxId);

GO

CREATE TRIGGER dbo.TR_ExecutionGraphNodes_AppendOnly
ON dbo.ExecutionGraphNodes
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    ;THROW 51001, 'Execution graph nodes are append-only.', 1;
END;

GO

CREATE TRIGGER dbo.TR_ExecutionGraphRelationships_AppendOnly
ON dbo.ExecutionGraphRelationships
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    ;THROW 51002, 'Execution graph relationships are append-only.', 1;
END;
