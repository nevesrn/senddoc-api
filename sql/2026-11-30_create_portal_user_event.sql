-- Auditoria de acoes do portal (resumo diario 20h).
-- A API tambem cria estas tabelas sozinha na primeira gravacao.

IF OBJECT_ID(N'dbo.PortalUserEvent', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PortalUserEvent (
        Id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
        UserName nvarchar(200) NOT NULL,
        EventType nvarchar(40) NOT NULL,
        Detail nvarchar(200) NULL,
        Ip nvarchar(64) NULL,
        CreatedAt datetime2 NOT NULL CONSTRAINT DF_PortalUserEvent_CreatedAt DEFAULT SYSUTCDATETIME()
    );
    CREATE INDEX IX_PortalUserEvent_CreatedAt_Type
        ON dbo.PortalUserEvent (CreatedAt, EventType);
END
GO

IF OBJECT_ID(N'dbo.PortalDigestSent', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PortalDigestSent (
        DateKey char(8) NOT NULL PRIMARY KEY,
        SentAt datetime2 NOT NULL CONSTRAINT DF_PortalDigestSent_SentAt DEFAULT SYSUTCDATETIME()
    );
END
GO
