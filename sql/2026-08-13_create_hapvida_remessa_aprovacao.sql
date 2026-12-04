/*
    Aprovacao de boletos Hapvida (portal + ProcessoMonitoraApiArquivos).
    Banco: senddoc (DefaultConnection).
    Grao: 1 remessa (NuRemessa no nome do arquivo) + N arquivos origem + N PDFs de teste.

    Idempotente.
*/

IF OBJECT_ID(N'dbo.Hapvida_Remessa_Aprovacao', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Hapvida_Remessa_Aprovacao
    (
        Id                  BIGINT          IDENTITY(1,1) NOT NULL,
        NuRemessa           NVARCHAR(32)    NOT NULL,
        TipoLote            VARCHAR(8)      NOT NULL,
        StatusPortal        VARCHAR(32)     NOT NULL CONSTRAINT DF_HapRemApr_Status DEFAULT ('AguardandoTeste'),
        DtDownload          DATETIME2(0)    NOT NULL CONSTRAINT DF_HapRemApr_DtDown DEFAULT (SYSUTCDATETIME()),
        DtStatusHapvida     DATETIME2(0)    NULL,
        DtFinalizacao       DATETIME2(0)    NULL,
        MensagemStatus      NVARCHAR(1000)  NULL,
        CONSTRAINT PK_Hapvida_Remessa_Aprovacao PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT UQ_Hapvida_Remessa_Aprovacao_Nu UNIQUE (NuRemessa),
        CONSTRAINT CK_Hapvida_Remessa_Aprovacao_Tipo
            CHECK (TipoLote IN ('PF', 'PJ', 'MISTO')),
        CONSTRAINT CK_Hapvida_Remessa_Aprovacao_Status
            CHECK (StatusPortal IN (
                'AguardandoTeste', 'EmConferencia', 'Rejeitado',
                'Aprovado', 'Finalizado', 'Automatico'))
    );

    CREATE NONCLUSTERED INDEX IX_Hapvida_Remessa_Aprovacao_Status
        ON dbo.Hapvida_Remessa_Aprovacao (StatusPortal, DtDownload DESC);

    CREATE NONCLUSTERED INDEX IX_Hapvida_Remessa_Aprovacao_Tipo
        ON dbo.Hapvida_Remessa_Aprovacao (TipoLote, DtDownload DESC);
END
GO

IF OBJECT_ID(N'dbo.Hapvida_Remessa_Arquivo', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Hapvida_Remessa_Arquivo
    (
        Id                  BIGINT          IDENTITY(1,1) NOT NULL,
        RemessaId           BIGINT          NOT NULL,
        NumArquivo          NVARCHAR(32)    NULL,
        NomeArquivo         NVARCHAR(260)   NOT NULL,
        CaminhoArquivo      NVARCHAR(1000)  NULL,
        EhCop               BIT             NOT NULL CONSTRAINT DF_HapRemArq_Cop DEFAULT (0),
        TpEspecie           SMALLINT        NOT NULL CONSTRAINT DF_HapRemArq_Esp DEFAULT (53),
        DtDownload          DATETIME2(0)    NOT NULL CONSTRAINT DF_HapRemArq_Dt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_Hapvida_Remessa_Arquivo PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT FK_Hapvida_Remessa_Arquivo_Remessa
            FOREIGN KEY (RemessaId) REFERENCES dbo.Hapvida_Remessa_Aprovacao (Id),
        CONSTRAINT UQ_Hapvida_Remessa_Arquivo_Nome UNIQUE (RemessaId, NomeArquivo),
        CONSTRAINT CK_Hapvida_Remessa_Arquivo_Especie
            CHECK (TpEspecie IN (53, 54))
    );

    CREATE NONCLUSTERED INDEX IX_Hapvida_Remessa_Arquivo_Remessa
        ON dbo.Hapvida_Remessa_Arquivo (RemessaId, DtDownload DESC);
END
GO

IF OBJECT_ID(N'dbo.Hapvida_Remessa_Pdf', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Hapvida_Remessa_Pdf
    (
        Id                  BIGINT          IDENTITY(1,1) NOT NULL,
        RemessaId           BIGINT          NOT NULL,
        TpEnvio             CHAR(1)         NOT NULL,
        TpEspecie           SMALLINT        NOT NULL,
        NomeArquivoPdf      NVARCHAR(260)   NULL,
        FlStatus            CHAR(1)         NOT NULL CONSTRAINT DF_HapRemPdf_St DEFAULT ('P'),
        DsMotivoRejeicao    NVARCHAR(1000)  NULL,
        CdRetornoPdf        INT             NULL,
        NmOperador          NVARCHAR(128)   NULL,
        DtUpload            DATETIME2(0)    NULL,
        DtValidacao         DATETIME2(0)    NULL,
        DtFinalizacao       DATETIME2(0)    NULL,
        CONSTRAINT PK_Hapvida_Remessa_Pdf PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT FK_Hapvida_Remessa_Pdf_Remessa
            FOREIGN KEY (RemessaId) REFERENCES dbo.Hapvida_Remessa_Aprovacao (Id),
        CONSTRAINT UQ_Hapvida_Remessa_Pdf_Modalidade UNIQUE (RemessaId, TpEnvio, TpEspecie),
        CONSTRAINT CK_Hapvida_Remessa_Pdf_Envio CHECK (TpEnvio IN ('E', 'I')),
        CONSTRAINT CK_Hapvida_Remessa_Pdf_Especie CHECK (TpEspecie IN (53, 54)),
        CONSTRAINT CK_Hapvida_Remessa_Pdf_Status CHECK (FlStatus IN ('P', 'V', 'R', 'F'))
    );

    CREATE NONCLUSTERED INDEX IX_Hapvida_Remessa_Pdf_Remessa
        ON dbo.Hapvida_Remessa_Pdf (RemessaId, FlStatus);
END
GO
