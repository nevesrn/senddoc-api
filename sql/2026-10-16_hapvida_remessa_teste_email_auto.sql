/*
    Idempotencia do worker HapvidaPortalEmailTestWorker.
    Banco: senddoc (mesmo de Hapvida_Preprocesso_Entrada_PF e Hapvida_Remessa_*).

    Nao altera Recupera nem as tabelas de producao de envio.
*/
IF OBJECT_ID(N'dbo.Hapvida_Remessa_TesteEmailAuto', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Hapvida_Remessa_TesteEmailAuto
    (
        Id                  BIGINT          IDENTITY(1,1) NOT NULL,
        PreprocessoId       BIGINT          NULL,
        NuRemessa           VARCHAR(20)     NOT NULL,
        TpEspecie           INT             NOT NULL,
        EmailFileName       NVARCHAR(260)   NOT NULL,
        EmailFullPath       NVARCHAR(1000)  NULL,
        PdfFileName         NVARCHAR(260)   NULL,
        Status              VARCHAR(20)     NOT NULL CONSTRAINT DF_HapTesteEmailAuto_Status DEFAULT ('PENDENTE'),
        MotivoCodigo        VARCHAR(40)     NULL,
        Mensagem            NVARCHAR(1000)  NULL,
        DtCriacao           DATETIME2(0)    NOT NULL CONSTRAINT DF_HapTesteEmailAuto_DtCri DEFAULT (SYSUTCDATETIME()),
        DtAtualizacao       DATETIME2(0)    NOT NULL CONSTRAINT DF_HapTesteEmailAuto_DtUpd DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_Hapvida_Remessa_TesteEmailAuto PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT UQ_Hapvida_Remessa_TesteEmailAuto UNIQUE (NuRemessa, TpEspecie),
        CONSTRAINT CK_Hapvida_Remessa_TesteEmailAuto_Status
            CHECK (Status IN ('PENDENTE', 'OK', 'ERRO', 'PULADO')),
        CONSTRAINT CK_Hapvida_Remessa_TesteEmailAuto_Especie
            CHECK (TpEspecie IN (53, 54))
    );

    CREATE NONCLUSTERED INDEX IX_Hapvida_Remessa_TesteEmailAuto_Status
        ON dbo.Hapvida_Remessa_TesteEmailAuto (Status, DtAtualizacao DESC);
END
GO
