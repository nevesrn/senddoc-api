IF OBJECT_ID('dbo.Boleto_Resend_Batch', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Boleto_Resend_Batch (
        BatchId           bigint IDENTITY(1,1) NOT NULL,
        Wave              varchar(20)  NOT NULL,
        DateKey           char(8)      NULL,
        VencFrom          date         NOT NULL,
        VencTo            date         NOT NULL,
        Status            varchar(30)  NOT NULL,
        CreatedAt         datetime2(3) NOT NULL CONSTRAINT DF_Boleto_Resend_Batch_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedAt         datetime2(3) NOT NULL CONSTRAINT DF_Boleto_Resend_Batch_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        ResendCompletedAt datetime2(3) NULL,
        LastError         nvarchar(4000) NULL,
        CONSTRAINT PK_Boleto_Resend_Batch PRIMARY KEY CLUSTERED (BatchId)
    );
END
GO

IF OBJECT_ID('dbo.Boleto_Resend_Item', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Boleto_Resend_Item (
        ItemId          bigint IDENTITY(1,1) NOT NULL,
        BatchId         bigint         NOT NULL,
        X_Id_Message    varchar(50)    NOT NULL,
        XId_Num         bigint         NULL,
        dtVencimento    datetime       NOT NULL,
        DateKey         char(8)        NOT NULL,
        Email           nvarchar(320)  NULL,
        StatusOriginal  int            NOT NULL,
        StatusCurrent   int            NULL,
        SendGridAction  varchar(40)    NULL,
        SendGridReason  nvarchar(4000) NULL,
        FilePath        nvarchar(512)  NULL,
        Status          varchar(30)    NOT NULL,
        CreatedAt       datetime2(3)   NOT NULL CONSTRAINT DF_Boleto_Resend_Item_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedAt       datetime2(3)   NOT NULL CONSTRAINT DF_Boleto_Resend_Item_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_Boleto_Resend_Item PRIMARY KEY CLUSTERED (ItemId),
        CONSTRAINT FK_Boleto_Resend_Item_Batch FOREIGN KEY (BatchId) REFERENCES dbo.Boleto_Resend_Batch (BatchId),
        CONSTRAINT UQ_Boleto_Resend_Item_Message UNIQUE (X_Id_Message)
    );
END
GO

IF COL_LENGTH('dbo.Boleto_Resend_Batch', 'DateKey') IS NULL
    ALTER TABLE dbo.Boleto_Resend_Batch ADD DateKey char(8) NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Boleto_Resend_Batch_Wave' AND object_id = OBJECT_ID('dbo.Boleto_Resend_Batch'))
    CREATE INDEX IX_Boleto_Resend_Batch_Wave ON dbo.Boleto_Resend_Batch (Wave, Status);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Boleto_Resend_Batch_Wave_DateKey' AND object_id = OBJECT_ID('dbo.Boleto_Resend_Batch'))
    CREATE INDEX IX_Boleto_Resend_Batch_Wave_DateKey ON dbo.Boleto_Resend_Batch (Wave, DateKey);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Boleto_Resend_Item_Status' AND object_id = OBJECT_ID('dbo.Boleto_Resend_Item'))
    CREATE INDEX IX_Boleto_Resend_Item_Status ON dbo.Boleto_Resend_Item (Status, BatchId);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Boleto_Resend_Item_DateKey' AND object_id = OBJECT_ID('dbo.Boleto_Resend_Item'))
    CREATE INDEX IX_Boleto_Resend_Item_DateKey ON dbo.Boleto_Resend_Item (DateKey, Status);
GO

IF COL_LENGTH('dbo.Boleto_Resend_Item', 'EmailReenvioId') IS NULL
    ALTER TABLE dbo.Boleto_Resend_Item ADD EmailReenvioId bigint NULL;
GO
