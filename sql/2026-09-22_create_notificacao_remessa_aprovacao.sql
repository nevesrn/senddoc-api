/*
    Aprovacao de notificacao Hapvida (portal + ProcessoMonitoraApiArquivos).
    Banco: senddoc (DefaultConnection).
    Grao: 1 arquivo NT_* por linha (NuRemessa + NuArquivo).

    Idempotente.
*/

IF OBJECT_ID(N'dbo.Notificacao_Remessa_Aprovacao', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Notificacao_Remessa_Aprovacao
    (
        Id                  BIGINT          IDENTITY(1,1) NOT NULL,
        NuRemessa           NVARCHAR(32)    NOT NULL,
        NuArquivo           NVARCHAR(32)    NOT NULL,
        CodEmpresa          NVARCHAR(16)    NULL,
        TipoArquivo         VARCHAR(8)      NOT NULL,
        NomeOriginal        NVARCHAR(260)   NOT NULL,
        CaminhoRecebido     NVARCHAR(1000)  NULL,
        CaminhoPipelineBase NVARCHAR(1000)  NULL,
        StatusPortal        VARCHAR(32)     NOT NULL CONSTRAINT DF_NotRemApr_Status DEFAULT ('AguardandoAprovacao'),
        QtdTotal            INT             NOT NULL CONSTRAINT DF_NotRemApr_QtdTot DEFAULT (0),
        QtdEmail            INT             NOT NULL CONSTRAINT DF_NotRemApr_QtdEmail DEFAULT (0),
        QtdImpresso         INT             NOT NULL CONSTRAINT DF_NotRemApr_QtdImp DEFAULT (0),
        QtdErro             INT             NOT NULL CONSTRAINT DF_NotRemApr_QtdErro DEFAULT (0),
        DtDownload          DATETIME2(0)    NOT NULL CONSTRAINT DF_NotRemApr_DtDown DEFAULT (SYSUTCDATETIME()),
        DtAprovacao         DATETIME2(0)    NULL,
        DtLiberacaoEnvio    DATETIME2(0)    NULL,
        MensagemStatus      NVARCHAR(1000)  NULL,
        CONSTRAINT PK_Notificacao_Remessa_Aprovacao PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT UQ_Notificacao_Remessa_Aprovacao_Nu UNIQUE (NuRemessa, NuArquivo),
        CONSTRAINT CK_Notificacao_Remessa_Aprovacao_Tipo
            CHECK (TipoArquivo IN ('PF', 'PJ', 'PME')),
        CONSTRAINT CK_Notificacao_Remessa_Aprovacao_Status
            CHECK (StatusPortal IN (
                'AguardandoAprovacao', 'EmConferencia', 'Rejeitado',
                'Aprovado', 'LiberadoEnvio', 'Enviado', 'Finalizado'))
    );

    CREATE NONCLUSTERED INDEX IX_Notificacao_Remessa_Aprovacao_Status
        ON dbo.Notificacao_Remessa_Aprovacao (StatusPortal, DtDownload DESC);

    CREATE NONCLUSTERED INDEX IX_Notificacao_Remessa_Aprovacao_Tipo
        ON dbo.Notificacao_Remessa_Aprovacao (TipoArquivo, DtDownload DESC);
END
GO

IF OBJECT_ID(N'dbo.Notificacao_Remessa_Arquivo', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Notificacao_Remessa_Arquivo
    (
        Id                  BIGINT          IDENTITY(1,1) NOT NULL,
        RemessaId           BIGINT          NOT NULL,
        TipoSaida           VARCHAR(16)     NOT NULL,
        NomeArquivo         NVARCHAR(260)   NOT NULL,
        CaminhoArquivo      NVARCHAR(1000)  NULL,
        QtdRegistros        INT             NOT NULL CONSTRAINT DF_NotRemArq_Qtd DEFAULT (0),
        DtCriacao           DATETIME2(0)    NOT NULL CONSTRAINT DF_NotRemArq_Dt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_Notificacao_Remessa_Arquivo PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT FK_Notificacao_Remessa_Arquivo_Remessa
            FOREIGN KEY (RemessaId) REFERENCES dbo.Notificacao_Remessa_Aprovacao (Id),
        CONSTRAINT UQ_Notificacao_Remessa_Arquivo_Nome UNIQUE (RemessaId, TipoSaida, NomeArquivo),
        CONSTRAINT CK_Notificacao_Remessa_Arquivo_TipoSaida
            CHECK (TipoSaida IN ('Recebido', 'Impresso', 'Email', 'Erro', 'Zip', 'IN11'))
    );

    CREATE NONCLUSTERED INDEX IX_Notificacao_Remessa_Arquivo_Remessa
        ON dbo.Notificacao_Remessa_Arquivo (RemessaId, TipoSaida);
END
GO
