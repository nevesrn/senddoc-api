-- Fila de pedidos Recupera (portal admin nivel 0)
-- Executar no banco do PortalEnvios (DefaultConnection)

IF OBJECT_ID(N'dbo.Recupera_ChangeRequest', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Recupera_ChangeRequest (
        RequestId           UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_Recupera_ChangeRequest PRIMARY KEY DEFAULT NEWID(),
        CreatedAt           DATETIME2(0)     NOT NULL CONSTRAINT DF_Recupera_ChangeRequest_CreatedAt DEFAULT SYSUTCDATETIME(),
        CreatedBy           NVARCHAR(200)    NOT NULL,
        RequestType         NVARCHAR(50)     NOT NULL,
        ProcessName         NVARCHAR(200)    NOT NULL,
        BaseProcessName     NVARCHAR(200)    NULL,
        Description         NVARCHAR(MAX)    NULL,
        LayoutFileName      NVARCHAR(260)    NULL,
        LayoutStoragePath   NVARCHAR(500)    NULL,
        SampleFileName      NVARCHAR(260)    NULL,
        SampleStoragePath   NVARCHAR(500)    NULL,
        LayoutJson          NVARCHAR(MAX)    NULL,
        Status              NVARCHAR(30)     NOT NULL CONSTRAINT DF_Recupera_ChangeRequest_Status DEFAULT N'Submitted',
        BuildLog            NVARCHAR(MAX)    NULL,
        ErrorMessage        NVARCHAR(MAX)    NULL,
        ApprovedBy          NVARCHAR(200)    NULL,
        ApprovedAt          DATETIME2(0)     NULL,
        DeployedAt          DATETIME2(0)     NULL,
        PublishedAt         DATETIME2(0)     NULL,
        RevisionBefore      INT              NULL,
        RevisionAfter       INT              NULL,
        GeneratedMethodName NVARCHAR(120)    NULL
    );

    CREATE INDEX IX_Recupera_ChangeRequest_Status_CreatedAt
        ON dbo.Recupera_ChangeRequest (Status, CreatedAt DESC);

    CREATE INDEX IX_Recupera_ChangeRequest_CreatedBy
        ON dbo.Recupera_ChangeRequest (CreatedBy, CreatedAt DESC);
END
GO

IF OBJECT_ID(N'dbo.Recupera_ChangeMessage', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Recupera_ChangeMessage (
        MessageId   BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Recupera_ChangeMessage PRIMARY KEY,
        RequestId   UNIQUEIDENTIFIER     NOT NULL,
        CreatedAt   DATETIME2(0)         NOT NULL CONSTRAINT DF_Recupera_ChangeMessage_CreatedAt DEFAULT SYSUTCDATETIME(),
        Author      NVARCHAR(200)        NOT NULL,
        Body        NVARCHAR(MAX)        NOT NULL,
        IsSystem    BIT                  NOT NULL CONSTRAINT DF_Recupera_ChangeMessage_IsSystem DEFAULT 0,
        CONSTRAINT FK_Recupera_ChangeMessage_Request
            FOREIGN KEY (RequestId) REFERENCES dbo.Recupera_ChangeRequest(RequestId)
    );

    CREATE INDEX IX_Recupera_ChangeMessage_RequestId
        ON dbo.Recupera_ChangeMessage (RequestId, CreatedAt);
END
GO
