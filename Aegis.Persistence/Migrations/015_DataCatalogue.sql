CREATE TABLE dbo.DataCatalogueSources
(
    TenantId uniqueidentifier NOT NULL,
    ConnectorId varchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    SourceId varchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    SourceKind varchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
    FirstCataloguedAt datetimeoffset(7) NOT NULL,
    FirstExecutionId uniqueidentifier NOT NULL,
    CONSTRAINT PK_DataCatalogueSources PRIMARY KEY (TenantId, ConnectorId, SourceId),
    CONSTRAINT UQ_DataCatalogueSources_Kind UNIQUE (TenantId, ConnectorId, SourceId, SourceKind),
    CONSTRAINT CK_DataCatalogueSources_Alias CHECK
        (LEN(ConnectorId) > 0 AND LEN(SourceId) > 0
         AND ConnectorId NOT LIKE '%[^A-Za-z0-9._-]%' AND SourceId NOT LIKE '%[^A-Za-z0-9._-]%'),
    CONSTRAINT CK_DataCatalogueSources_Kind CHECK (SourceKind IN
        ('SqlServer', 'PostgreSql', 'Oracle', 'MySql', 'MicrosoftGraph', 'SharePoint', 'GitHub',
         'Azure', 'Aws', 'GoogleCloud', 'Jira', 'Confluence', 'ServiceNow'))
);

CREATE TABLE dbo.DataCatalogueAssets
(
    TenantId uniqueidentifier NOT NULL,
    AssetId uniqueidentifier NOT NULL,
    ConnectorId varchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    SourceId varchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    SourceKind varchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
    Name nvarchar(256) NOT NULL,
    Description nvarchar(2048) NULL,
    SemanticDescription nvarchar(2048) NULL,
    BusinessMeaning nvarchar(2048) NULL,
    Owner nvarchar(256) NULL,
    Classification varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
    DiscoveryStatus varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
    ProvenanceMethod varchar(24) COLLATE Latin1_General_100_BIN2 NOT NULL,
    ObservedAt datetimeoffset(7) NOT NULL,
    Confidence decimal(5, 4) NOT NULL,
    FieldCount int NOT NULL,
    LineageCount int NOT NULL,
    Version bigint NOT NULL,
    ContentSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    CreatedAt datetimeoffset(7) NOT NULL,
    UpdatedAt datetimeoffset(7) NOT NULL,
    LastExecutionId uniqueidentifier NOT NULL,
    LastOperationId uniqueidentifier NOT NULL,
    CONSTRAINT PK_DataCatalogueAssets PRIMARY KEY (TenantId, AssetId),
    CONSTRAINT FK_DataCatalogueAssets_Source FOREIGN KEY (TenantId, ConnectorId, SourceId, SourceKind)
        REFERENCES dbo.DataCatalogueSources (TenantId, ConnectorId, SourceId, SourceKind),
    CONSTRAINT CK_DataCatalogueAssets_Classification CHECK
        (Classification IN ('Public', 'Internal', 'Confidential', 'Restricted', 'Unknown')),
    CONSTRAINT CK_DataCatalogueAssets_Status CHECK
        (DiscoveryStatus IN ('Complete', 'Partial', 'Failed', 'Unsupported', 'NotAuthorised')),
    CONSTRAINT CK_DataCatalogueAssets_Method CHECK
        (ProvenanceMethod IN ('NativeSchema', 'ConnectorMetadata', 'OwnerProvided', 'Inferred', 'Imported')),
    CONSTRAINT CK_DataCatalogueAssets_Confidence CHECK (Confidence BETWEEN 0 AND 1),
    CONSTRAINT CK_DataCatalogueAssets_Counts CHECK
        (FieldCount BETWEEN 0 AND 2000 AND LineageCount BETWEEN 0 AND 1000),
    CONSTRAINT CK_DataCatalogueAssets_Version CHECK (Version > 0),
    CONSTRAINT CK_DataCatalogueAssets_Hash CHECK (LEN(ContentSha256) = 64 AND ContentSha256 NOT LIKE '%[^0-9A-F]%')
);

CREATE INDEX IX_DataCatalogueAssets_Source
    ON dbo.DataCatalogueAssets (TenantId, ConnectorId, SourceId, SourceKind, AssetId)
    INCLUDE (Name, Classification, DiscoveryStatus, FieldCount, LineageCount, Version, UpdatedAt);

CREATE TABLE dbo.DataCatalogueFields
(
    TenantId uniqueidentifier NOT NULL,
    AssetId uniqueidentifier NOT NULL,
    FieldId uniqueidentifier NOT NULL,
    Ordinal int NOT NULL,
    Name nvarchar(256) NOT NULL,
    DataType nvarchar(128) NOT NULL,
    Description nvarchar(2048) NULL,
    BusinessMeaning nvarchar(2048) NULL,
    Classification varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
    ProvenanceMethod varchar(24) COLLATE Latin1_General_100_BIN2 NOT NULL,
    ObservedAt datetimeoffset(7) NOT NULL,
    Confidence decimal(5, 4) NOT NULL,
    CONSTRAINT PK_DataCatalogueFields PRIMARY KEY (TenantId, AssetId, FieldId),
    CONSTRAINT UQ_DataCatalogueFields_Ordinal UNIQUE (TenantId, AssetId, Ordinal),
    CONSTRAINT FK_DataCatalogueFields_Asset FOREIGN KEY (TenantId, AssetId)
        REFERENCES dbo.DataCatalogueAssets (TenantId, AssetId),
    CONSTRAINT CK_DataCatalogueFields_Ordinal CHECK (Ordinal BETWEEN 0 AND 1999),
    CONSTRAINT CK_DataCatalogueFields_Classification CHECK
        (Classification IN ('Public', 'Internal', 'Confidential', 'Restricted', 'Unknown')),
    CONSTRAINT CK_DataCatalogueFields_Method CHECK
        (ProvenanceMethod IN ('NativeSchema', 'ConnectorMetadata', 'OwnerProvided', 'Inferred', 'Imported')),
    CONSTRAINT CK_DataCatalogueFields_Confidence CHECK (Confidence BETWEEN 0 AND 1),
    CONSTRAINT CK_DataCatalogueFields_Identity CHECK (FieldId <> '00000000-0000-0000-0000-000000000000')
);

CREATE TABLE dbo.DataCatalogueLineage
(
    TenantId uniqueidentifier NOT NULL,
    TargetAssetId uniqueidentifier NOT NULL,
    Ordinal int NOT NULL,
    SourceAssetId uniqueidentifier NOT NULL,
    SourceFieldId uniqueidentifier NULL,
    TargetFieldId uniqueidentifier NULL,
    LineageKind varchar(24) COLLATE Latin1_General_100_BIN2 NOT NULL,
    ProvenanceMethod varchar(24) COLLATE Latin1_General_100_BIN2 NOT NULL,
    ObservedAt datetimeoffset(7) NOT NULL,
    Confidence decimal(5, 4) NOT NULL,
    CONSTRAINT PK_DataCatalogueLineage PRIMARY KEY (TenantId, TargetAssetId, Ordinal),
    CONSTRAINT FK_DataCatalogueLineage_Asset FOREIGN KEY (TenantId, TargetAssetId)
        REFERENCES dbo.DataCatalogueAssets (TenantId, AssetId),
    CONSTRAINT CK_DataCatalogueLineage_Ordinal CHECK (Ordinal BETWEEN 0 AND 999),
    CONSTRAINT CK_DataCatalogueLineage_Kind CHECK
        (LineageKind IN ('DerivedFrom', 'CopiedFrom', 'TransformedFrom', 'AggregatedFrom', 'SynchronizedFrom')),
    CONSTRAINT CK_DataCatalogueLineage_Method CHECK
        (ProvenanceMethod IN ('NativeSchema', 'ConnectorMetadata', 'OwnerProvided', 'Inferred', 'Imported')),
    CONSTRAINT CK_DataCatalogueLineage_Confidence CHECK (Confidence BETWEEN 0 AND 1),
    CONSTRAINT CK_DataCatalogueLineage_Identity CHECK
        (SourceAssetId <> '00000000-0000-0000-0000-000000000000'
         AND (SourceFieldId IS NULL OR SourceFieldId <> '00000000-0000-0000-0000-000000000000')
         AND (TargetFieldId IS NULL OR TargetFieldId <> '00000000-0000-0000-0000-000000000000'))
);

CREATE INDEX IX_DataCatalogueLineage_SourceAsset
    ON dbo.DataCatalogueLineage (TenantId, SourceAssetId);
