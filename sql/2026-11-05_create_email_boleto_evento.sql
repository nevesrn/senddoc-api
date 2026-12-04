-- Trilha slim de eventos SendGrid para boleto (laudo operacional).
-- Um registro por obrigacao + tipo de evento (o mais antigo). Sem PDF, sem JSON bruto.
-- Gravado pelo SendGridWebhookProcessor (SRV-101). Lido pelo PortalEnvios.

IF OBJECT_ID('dbo.Email_Boleto_Evento', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Email_Boleto_Evento
    (
        EventoId      BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Email_Boleto_Evento PRIMARY KEY,
        X_Id_Message  NVARCHAR(40)  NOT NULL,
        EventType     VARCHAR(32)   NOT NULL,
        TimestampUnix BIGINT        NOT NULL,
        EventAt       DATETIME2(0)  NOT NULL,
        Email         NVARCHAR(256) NULL,
        Ip            NVARCHAR(64)  NULL,
        UserAgent     NVARCHAR(400) NULL,
        SgMessageId   NVARCHAR(256) NULL,
        Reason        NVARCHAR(500) NULL,
        BounceType    NVARCHAR(64)  NULL,
        SmtpStatus    NVARCHAR(64)  NULL,
        CreatedAt     DATETIME2(0)  NOT NULL CONSTRAINT DF_Email_Boleto_Evento_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT UQ_Email_Boleto_Evento UNIQUE (X_Id_Message, EventType)
    );

    CREATE INDEX IX_Email_Boleto_Evento_EventAt
        ON dbo.Email_Boleto_Evento (EventAt DESC);
END;
GO
