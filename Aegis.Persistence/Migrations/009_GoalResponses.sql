CREATE TABLE dbo.ExecutionGoalResponses
(
    WorkId uniqueidentifier NOT NULL CONSTRAINT PK_ExecutionGoalResponses PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    ExecutionId uniqueidentifier NOT NULL,
    ResponseSha256 varchar(64) NOT NULL,
    KeyId varchar(64) NOT NULL,
    Nonce varchar(16) NOT NULL,
    Ciphertext varchar(max) NOT NULL,
    AuthenticationTag varchar(24) NOT NULL,
    CONSTRAINT FK_ExecutionGoalResponses_Work FOREIGN KEY (WorkId)
        REFERENCES dbo.ExecutionWorkItems (WorkId),
    CONSTRAINT CK_ExecutionGoalResponses_Hash CHECK
        (LEN(ResponseSha256) = 64 AND ResponseSha256 NOT LIKE '%[^0-9A-Fa-f]%')
);

GO

CREATE TRIGGER dbo.TR_ExecutionGoalResponses_AppendOnly
ON dbo.ExecutionGoalResponses
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    ;THROW 51003, 'Goal responses are append-only.', 1;
END;
