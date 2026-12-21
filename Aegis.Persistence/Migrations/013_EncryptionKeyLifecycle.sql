CREATE TABLE dbo.AegisRetiredEncryptionKeys
(
    StoreName varchar(24) COLLATE Latin1_General_100_BIN2 NOT NULL,
    KeyId varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    RetiredAt datetimeoffset(7) NOT NULL,
    CONSTRAINT PK_AegisRetiredEncryptionKeys PRIMARY KEY (StoreName, KeyId),
    CONSTRAINT CK_AegisRetiredEncryptionKeys_Store
        CHECK (StoreName IN ('responses', 'sessions', 'history'))
);

ALTER TABLE dbo.ExecutionGoalResponses ADD AegisKeyScanId bigint IDENTITY NOT NULL;
ALTER TABLE dbo.OrleansStorage ADD AegisKeyScanId bigint IDENTITY NOT NULL;

GO

CREATE UNIQUE INDEX UX_ExecutionGoalResponses_KeyScan ON dbo.ExecutionGoalResponses (AegisKeyScanId);
CREATE UNIQUE INDEX UX_OrleansStorage_KeyScan ON dbo.OrleansStorage (GrainTypeString, AegisKeyScanId);

CREATE ROLE AegisKeyMaintainer;
GRANT SELECT, INSERT ON dbo.AegisRetiredEncryptionKeys TO AegisKeyMaintainer;
GRANT SELECT ON dbo.ExecutionGoalResponses TO AegisKeyMaintainer;
GRANT UPDATE (KeyId, Nonce, Ciphertext, AuthenticationTag) ON dbo.ExecutionGoalResponses TO AegisKeyMaintainer;
GRANT SELECT ON dbo.OrleansStorage TO AegisKeyMaintainer;
GRANT UPDATE (PayloadBinary, Version, ModifiedOn) ON dbo.OrleansStorage TO AegisKeyMaintainer;
GRANT SELECT, INSERT ON dbo.ExecutionAuditEvents TO AegisKeyMaintainer;

GO

CREATE TRIGGER dbo.TR_AegisRetiredEncryptionKeys_Immutable ON dbo.AegisRetiredEncryptionKeys
INSTEAD OF UPDATE, DELETE AS
BEGIN
    THROW 51014, 'Retired encryption key records are immutable.', 1;
END;

GO

ALTER TRIGGER dbo.TR_ExecutionGoalResponses_AppendOnly ON dbo.ExecutionGoalResponses
AFTER INSERT, UPDATE, DELETE AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM deleted)
       AND (APPLOCK_MODE('public', 'Aegis.KeyMaintenance', 'Transaction') <> 'Exclusive'
            OR (ISNULL(IS_ROLEMEMBER('AegisKeyMaintainer'), 0) <> 1 AND ISNULL(IS_MEMBER('db_owner'), 0) <> 1)
            OR UPDATE(WorkId) OR UPDATE(TenantId) OR UPDATE(ExecutionId) OR UPDATE(ResponseSha256)
            OR EXISTS (SELECT WorkId FROM deleted EXCEPT SELECT WorkId FROM inserted))
        THROW 51003, 'Goal response evidence is immutable outside authorised envelope migration.', 1;

    IF EXISTS (
        SELECT 1 FROM inserted i
        JOIN dbo.AegisRetiredEncryptionKeys k
          ON k.StoreName = 'responses' AND k.KeyId = i.KeyId COLLATE Latin1_General_100_BIN2)
        THROW 51013, 'A retired key cannot protect a goal response.', 1;
END;
