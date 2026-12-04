-- Telegrama: tabelas isoladas. Nao altera ComunicadoEspecial_* nem Email_Comunicado.
-- Rodar no catalogo operacional do PortalEnvios (mesmo DefaultConnection).

IF OBJECT_ID('dbo.Telegrama_Template', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Telegrama_Template
    (
        TemplateId  UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_Telegrama_Template PRIMARY KEY,
        Nome        NVARCHAR(200)    NOT NULL,
        Tipo        NVARCHAR(64)     NOT NULL,
        HtmlBody    NVARCHAR(MAX)    NOT NULL,
        Subject     NVARCHAR(500)    NULL,
        IsActive    BIT              NOT NULL CONSTRAINT DF_Telegrama_Template_IsActive DEFAULT (1),
        Version     INT              NOT NULL CONSTRAINT DF_Telegrama_Template_Version DEFAULT (1),
        CreatedBy   NVARCHAR(200)    NOT NULL,
        CreatedAt   DATETIME2(0)     NOT NULL CONSTRAINT DF_Telegrama_Template_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedBy   NVARCHAR(200)    NULL,
        UpdatedAt   DATETIME2(0)     NULL
    );
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_Telegrama_Template_Tipo'
      AND object_id = OBJECT_ID('dbo.Telegrama_Template')
)
BEGIN
    CREATE INDEX IX_Telegrama_Template_Tipo
        ON dbo.Telegrama_Template (Tipo, IsActive DESC, UpdatedAt DESC);
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_Telegrama_Template_Tipo_Active'
      AND object_id = OBJECT_ID('dbo.Telegrama_Template')
)
BEGIN
    CREATE UNIQUE INDEX UX_Telegrama_Template_Tipo_Active
        ON dbo.Telegrama_Template (Tipo)
        WHERE IsActive = 1;
END;
GO

IF OBJECT_ID('dbo.Telegrama_TemplateVariable', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Telegrama_TemplateVariable
    (
        VariableId   INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Telegrama_TemplateVariable PRIMARY KEY,
        TemplateId   UNIQUEIDENTIFIER  NOT NULL,
        Placeholder  NVARCHAR(100)     NOT NULL,
        Source       NVARCHAR(20)      NOT NULL,
        ColumnName   NVARCHAR(100)     NULL,
        ConfigKey    NVARCHAR(50)      NULL,
        ComputedKey  NVARCHAR(50)      NULL,
        DefaultValue NVARCHAR(500)     NULL,
        Required     BIT               NOT NULL CONSTRAINT DF_Telegrama_TemplateVariable_Required DEFAULT (0),
        SortOrder    INT               NOT NULL CONSTRAINT DF_Telegrama_TemplateVariable_SortOrder DEFAULT (0),
        CONSTRAINT FK_Telegrama_TemplateVariable_Template
            FOREIGN KEY (TemplateId) REFERENCES dbo.Telegrama_Template (TemplateId)
    );
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_Telegrama_TemplateVariable_TemplateId'
      AND object_id = OBJECT_ID('dbo.Telegrama_TemplateVariable')
)
BEGIN
    CREATE INDEX IX_Telegrama_TemplateVariable_TemplateId
        ON dbo.Telegrama_TemplateVariable (TemplateId, SortOrder, VariableId);
END;
GO

IF OBJECT_ID('dbo.Telegrama_Lote', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Telegrama_Lote
    (
        LoteId      BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Telegrama_Lote PRIMARY KEY,
        Origem      VARCHAR(20)          NOT NULL,
        FileName    NVARCHAR(260)        NULL,
        FilePath    NVARCHAR(500)        NULL,
        SourceHash  VARBINARY(32)        NULL,
        ImportedBy  NVARCHAR(200)        NOT NULL,
        ImportedAt  DATETIME2(0)         NOT NULL CONSTRAINT DF_Telegrama_Lote_ImportedAt DEFAULT (SYSUTCDATETIME())
    );
END;
GO

IF OBJECT_ID('dbo.Telegrama_ImportDraft', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Telegrama_ImportDraft
    (
        DraftId     UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_Telegrama_ImportDraft PRIMARY KEY,
        TemplateId  UNIQUEIDENTIFIER NULL,
        Tipo        NVARCHAR(64)     NOT NULL,
        FileName    NVARCHAR(260)    NOT NULL,
        BlobPath    NVARCHAR(500)    NOT NULL,
        Status      NVARCHAR(20)     NOT NULL CONSTRAINT DF_Telegrama_ImportDraft_Status DEFAULT ('Draft'),
        [RowCount]  INT              NOT NULL,
        ImportedBy  NVARCHAR(200)    NOT NULL,
        ImportedAt  DATETIME2(0)     NOT NULL CONSTRAINT DF_Telegrama_ImportDraft_ImportedAt DEFAULT (SYSUTCDATETIME()),
        FileHash    VARBINARY(32)    NULL
    );
END;
GO

IF OBJECT_ID('dbo.Telegrama_Carta', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Telegrama_Carta
    (
        CartaId      UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_Telegrama_Carta PRIMARY KEY,
        TemplateId   UNIQUEIDENTIFIER NULL,
        LoteId       BIGINT           NULL,
        Codigo       NVARCHAR(32)     NOT NULL,
        Origem       VARCHAR(20)      NOT NULL,
        Subject      NVARCHAR(500)    NULL,
        HtmlSnapshot NVARCHAR(MAX)    NOT NULL,
        ContentHash  VARBINARY(32)    NULL,
        Status       VARCHAR(20)      NOT NULL CONSTRAINT DF_Telegrama_Carta_Status DEFAULT ('Released'),
        CreatedBy    NVARCHAR(200)    NOT NULL,
        CreatedAt    DATETIME2(0)     NOT NULL CONSTRAINT DF_Telegrama_Carta_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT UX_Telegrama_Carta_Codigo UNIQUE (Codigo)
    );
END;
GO

IF OBJECT_ID('dbo.Telegrama_Registro', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Telegrama_Registro
    (
        RegistroId            BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Telegrama_Registro PRIMARY KEY,
        LoteId                BIGINT           NOT NULL,
        CartaId               UNIQUEIDENTIFIER NULL,
        Codigo                NVARCHAR(32)     NOT NULL,
        NomeDestinatario      NVARCHAR(250)    NULL,
        Email                 NVARCHAR(320)    NULL,
        Email2                NVARCHAR(320)    NULL,
        Email3                NVARCHAR(320)    NULL,
        Whatsapp1             NVARCHAR(20)     NULL,
        Whatsapp2             NVARCHAR(20)     NULL,
        Status                VARCHAR(40)      NOT NULL CONSTRAINT DF_Telegrama_Registro_Status DEFAULT ('Pending'),
        Attempts              INT              NOT NULL CONSTRAINT DF_Telegrama_Registro_Attempts DEFAULT (0),
        CurrentContactStep    TINYINT          NOT NULL CONSTRAINT DF_Telegrama_Registro_CurrentContactStep DEFAULT (1),
        ContactSequenceStatus VARCHAR(20)      NULL,
        JoinPath              NVARCHAR(500)    NULL,
        QueueBlobPath         NVARCHAR(500)    NULL,
        SentAt                DATETIME2(0)     NULL,
        LastEventAt           DATETIME2(0)     NULL,
        CreatedAt             DATETIME2(0)     NOT NULL CONSTRAINT DF_Telegrama_Registro_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedAt             DATETIME2(0)     NULL,
        CONSTRAINT UX_Telegrama_Registro_Codigo UNIQUE (Codigo)
    );
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_Telegrama_Registro_LoteId'
      AND object_id = OBJECT_ID('dbo.Telegrama_Registro')
)
BEGIN
    CREATE INDEX IX_Telegrama_Registro_LoteId
        ON dbo.Telegrama_Registro (LoteId, CreatedAt DESC);
END;
GO

IF OBJECT_ID('dbo.Telegrama_Evento', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Telegrama_Evento
    (
        EventoId   BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Telegrama_Evento PRIMARY KEY,
        RegistroId BIGINT           NOT NULL,
        EventType  VARCHAR(80)      NOT NULL,
        EventAt    DATETIME2(0)     NOT NULL CONSTRAINT DF_Telegrama_Evento_EventAt DEFAULT (SYSUTCDATETIME()),
        ProviderId NVARCHAR(200)    NULL,
        RawJson    NVARCHAR(MAX)    NULL,
        CreatedAt  DATETIME2(0)     NOT NULL CONSTRAINT DF_Telegrama_Evento_CreatedAt DEFAULT (SYSUTCDATETIME())
    );
END;
GO

IF OBJECT_ID('dbo.Telegrama_WhatsAppFluxo', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Telegrama_WhatsAppFluxo
    (
        FluxoId          BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Telegrama_WhatsAppFluxo PRIMARY KEY,
        RegistroId       BIGINT           NOT NULL,
        TelefoneWhatsapp NVARCHAR(20)     NOT NULL,
        ConsentStatus    VARCHAR(20)      NOT NULL CONSTRAINT DF_Telegrama_WhatsAppFluxo_Consent DEFAULT ('Pending'),
        Step             VARCHAR(40)      NOT NULL CONSTRAINT DF_Telegrama_WhatsAppFluxo_Step DEFAULT ('consent_requested'),
        LastProviderId   NVARCHAR(200)    NULL,
        AcceptedAt       DATETIME2(0)     NULL,
        RejectedAt       DATETIME2(0)     NULL,
        CreatedAt        DATETIME2(0)     NOT NULL CONSTRAINT DF_Telegrama_WhatsAppFluxo_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedAt        DATETIME2(0)     NULL,
        CONSTRAINT UX_Telegrama_WhatsAppFluxo_Registro UNIQUE (RegistroId)
    );
END;
GO
