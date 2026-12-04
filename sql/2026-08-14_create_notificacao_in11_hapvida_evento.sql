-- Fila/controle: IN11 baixado -> cd_evento 5 na API Hapvida (enviado por carta). Ver 2026-09-30_notificacao_in11_cd_evento_5.sql.
IF OBJECT_ID(N'dbo.Notificacao_In11_Hapvida_Evento', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Notificacao_In11_Hapvida_Evento (
        Id              BIGINT         IDENTITY(1,1) NOT NULL,
        NuNotificacao   INT            NOT NULL,
        X_Id_Message    AS (N'N' + CONVERT(VARCHAR(20), NuNotificacao)) PERSISTED,
        CdEvento        INT            NOT NULL CONSTRAINT DF_Notif_In11_Hap_Ev_Cd DEFAULT (5),
        Arquivo_Id      INT            NULL,
        BatchId         BIGINT         NULL,
        Source          NVARCHAR(32)   NOT NULL,
        Status          NVARCHAR(16)   NOT NULL CONSTRAINT DF_Notif_In11_Hap_Ev_St DEFAULT (N'Pending'),
        HttpStatus      INT            NULL,
        ResponseText    NVARCHAR(4000) NULL,
        Attempts        INT            NOT NULL CONSTRAINT DF_Notif_In11_Hap_Ev_Att DEFAULT (0),
        CreatedAt       DATETIME2(3)   NOT NULL CONSTRAINT DF_Notif_In11_Hap_Ev_Cr DEFAULT (SYSUTCDATETIME()),
        SentAt          DATETIME2(3)   NULL,
        CONSTRAINT PK_Notificacao_In11_Hapvida_Evento PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT UQ_Notificacao_In11_Hapvida_Nu UNIQUE (NuNotificacao)
    );

    CREATE NONCLUSTERED INDEX IX_Notificacao_In11_Hapvida_Status
        ON dbo.Notificacao_In11_Hapvida_Evento (Status, Id)
        INCLUDE (NuNotificacao, CdEvento, Attempts);
END
GO
