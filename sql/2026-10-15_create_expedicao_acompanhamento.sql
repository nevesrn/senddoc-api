-- Acompanhamento de expedicao: uma tabela por processo.
-- Nao altera Telegrama_*, ComunicadoEspecial_* nem tabelas Hapvida.
-- Rodar no catalogo operacional do PortalEnvios (mesmo DefaultConnection).
--
-- Layouts de origem (texto separado por ponto e virgula):
-- Devolucao eletronica: Identificador;Cliente;Contrato;Endereco;bairro;cep;Cidade;UF;
--   Data de Vencimento;Motivo de Devolucao;Usuario de Inclusao;Data de Inclusao
-- Boleto Acomp: QR CODE BOLETO;CONTRATO;BENEFICIARIO;ENDERECO;BAIRRO;CIDADE;UF;CEP;
--   Faixa_Registro;Mes referencia;DATA POSTAGEM FISICA;LISTA DE POSTAGEM

IF OBJECT_ID('dbo.ExpedicaoDevolucaoEletronica', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ExpedicaoDevolucaoEletronica
    (
        Id                BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ExpedicaoDevolucaoEletronica PRIMARY KEY,
        ImportId          UNIQUEIDENTIFIER     NOT NULL,
        FileName          NVARCHAR(260)        NOT NULL,
        ImportedBy        NVARCHAR(200)        NOT NULL,
        ImportedAt        DATETIME2(0)         NOT NULL CONSTRAINT DF_ExpedicaoDevolucaoEletronica_ImportedAt DEFAULT (SYSUTCDATETIME()),
        Identificador     NVARCHAR(80)         NULL,
        Operadora         NVARCHAR(80)         NULL,
        Cliente           NVARCHAR(200)        NULL,
        Contrato          NVARCHAR(40)         NULL,
        Endereco          NVARCHAR(300)        NULL,
        Bairro            NVARCHAR(160)        NULL,
        Cep               NVARCHAR(20)         NULL,
        Cidade            NVARCHAR(120)        NULL,
        Uf                NVARCHAR(8)          NULL,
        DataVencimento    NVARCHAR(20)         NULL,
        MotivoDevolucao   NVARCHAR(160)        NULL,
        UsuarioInclusao  NVARCHAR(80)         NULL,
        DataInclusao      NVARCHAR(20)         NULL
    );
END;
GO

IF COL_LENGTH('dbo.ExpedicaoDevolucaoEletronica', 'Operadora') IS NULL
BEGIN
    ALTER TABLE dbo.ExpedicaoDevolucaoEletronica ADD Operadora NVARCHAR(80) NULL;
END;
GO

UPDATE dbo.ExpedicaoDevolucaoEletronica
   SET Operadora = CASE LEFT(LTRIM(RTRIM(Identificador)), 10)
            WHEN '0065633040' THEN N'Hapvida'
            ELSE LEFT(LTRIM(RTRIM(Identificador)), 10)
        END,
       Identificador = LEFT(LTRIM(RTRIM(Identificador)), 15)
 WHERE Identificador IS NOT NULL
   AND (
        LEN(LTRIM(RTRIM(Identificador))) > 15
        OR Operadora IS NULL
   );
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_ExpedicaoDevolucaoEletronica_ImportId'
      AND object_id = OBJECT_ID('dbo.ExpedicaoDevolucaoEletronica')
)
BEGIN
    CREATE INDEX IX_ExpedicaoDevolucaoEletronica_ImportId
        ON dbo.ExpedicaoDevolucaoEletronica (ImportId, Id);
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_ExpedicaoDevolucaoEletronica_Cliente'
      AND object_id = OBJECT_ID('dbo.ExpedicaoDevolucaoEletronica')
)
BEGIN
    CREATE INDEX IX_ExpedicaoDevolucaoEletronica_Cliente
        ON dbo.ExpedicaoDevolucaoEletronica (Cliente, Contrato, Identificador);
END;
GO

WITH repetidos AS (
    SELECT Id,
           ROW_NUMBER() OVER (
               PARTITION BY Identificador, Contrato
               ORDER BY ImportedAt, Id) AS n
      FROM dbo.ExpedicaoDevolucaoEletronica
     WHERE NULLIF(LTRIM(RTRIM(Identificador)), N'') IS NOT NULL
       AND NULLIF(LTRIM(RTRIM(Contrato)), N'') IS NOT NULL
)
DELETE FROM repetidos WHERE n > 1;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_ExpedicaoDevolucaoEletronica_IdentificadorContrato'
      AND object_id = OBJECT_ID('dbo.ExpedicaoDevolucaoEletronica')
)
BEGIN
    CREATE UNIQUE INDEX UX_ExpedicaoDevolucaoEletronica_IdentificadorContrato
        ON dbo.ExpedicaoDevolucaoEletronica (Identificador, Contrato)
        WHERE Identificador IS NOT NULL AND Contrato IS NOT NULL;
END;
GO

IF OBJECT_ID('dbo.ExpedicaoBoletoAcomp', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ExpedicaoBoletoAcomp
    (
        Id                   BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ExpedicaoBoletoAcomp PRIMARY KEY,
        ImportId             UNIQUEIDENTIFIER     NOT NULL,
        FileName             NVARCHAR(260)        NOT NULL,
        ImportedBy           NVARCHAR(200)        NOT NULL,
        ImportedAt           DATETIME2(0)         NOT NULL CONSTRAINT DF_ExpedicaoBoletoAcomp_ImportedAt DEFAULT (SYSUTCDATETIME()),
        QrCodeBoleto         NVARCHAR(40)         NULL,
        Contrato             NVARCHAR(40)         NULL,
        Beneficiario         NVARCHAR(200)        NULL,
        Endereco             NVARCHAR(300)        NULL,
        Bairro               NVARCHAR(160)        NULL,
        Cidade               NVARCHAR(120)        NULL,
        Uf                   NVARCHAR(8)          NULL,
        Cep                  NVARCHAR(20)         NULL,
        FaixaRegistro        NVARCHAR(40)         NULL,
        MesReferencia        NVARCHAR(20)         NULL,
        DataPostagemFisica   NVARCHAR(20)         NULL,
        ListaPostagem        NVARCHAR(40)         NULL,
        Arquivo              NVARCHAR(120)        NULL,
        StatusAr             NVARCHAR(80)         NULL,
        ImagemBlob           NVARCHAR(400)        NULL,
        ArConsultadoEm       DATETIME2(0)         NULL
    );
END;
GO

IF COL_LENGTH('dbo.ExpedicaoBoletoAcomp', 'Arquivo') IS NULL
    ALTER TABLE dbo.ExpedicaoBoletoAcomp ADD Arquivo NVARCHAR(120) NULL;
GO

IF COL_LENGTH('dbo.ExpedicaoBoletoAcomp', 'StatusAr') IS NULL
    ALTER TABLE dbo.ExpedicaoBoletoAcomp ADD StatusAr NVARCHAR(80) NULL;
GO

IF COL_LENGTH('dbo.ExpedicaoBoletoAcomp', 'ImagemBlob') IS NULL
    ALTER TABLE dbo.ExpedicaoBoletoAcomp ADD ImagemBlob NVARCHAR(400) NULL;
GO

IF COL_LENGTH('dbo.ExpedicaoBoletoAcomp', 'ArConsultadoEm') IS NULL
    ALTER TABLE dbo.ExpedicaoBoletoAcomp ADD ArConsultadoEm DATETIME2(0) NULL;
GO

IF COL_LENGTH('dbo.ExpedicaoBoletoAcomp', 'MotivoDevolucao') IS NULL
    ALTER TABLE dbo.ExpedicaoBoletoAcomp ADD MotivoDevolucao NVARCHAR(80) NULL;
GO

IF COL_LENGTH('dbo.ExpedicaoBoletoAcomp', 'DevolucaoLida') IS NULL
    ALTER TABLE dbo.ExpedicaoBoletoAcomp ADD DevolucaoLida BIT NOT NULL
        CONSTRAINT DF_ExpedicaoBoletoAcomp_DevolucaoLida DEFAULT (0);
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_ExpedicaoBoletoAcomp_ImportId'
      AND object_id = OBJECT_ID('dbo.ExpedicaoBoletoAcomp')
)
BEGIN
    CREATE INDEX IX_ExpedicaoBoletoAcomp_ImportId
        ON dbo.ExpedicaoBoletoAcomp (ImportId, Id);
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_ExpedicaoBoletoAcomp_Beneficiario'
      AND object_id = OBJECT_ID('dbo.ExpedicaoBoletoAcomp')
)
BEGIN
    CREATE INDEX IX_ExpedicaoBoletoAcomp_Beneficiario
        ON dbo.ExpedicaoBoletoAcomp (Beneficiario, Contrato, QrCodeBoleto);
END;
GO
