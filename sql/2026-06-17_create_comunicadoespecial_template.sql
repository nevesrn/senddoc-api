IF OBJECT_ID('dbo.ComunicadoEspecial_Template', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ComunicadoEspecial_Template
    (
        TemplateId     UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_ComunicadoEspecial_Template PRIMARY KEY,
        Nome           NVARCHAR(200)    NOT NULL,
        Tipo           NVARCHAR(20)     NOT NULL,
        HtmlBody       NVARCHAR(MAX)    NOT NULL,
        Subject        NVARCHAR(500)    NULL,
        IsActive       BIT              NOT NULL CONSTRAINT DF_ComunicadoEspecial_Template_IsActive DEFAULT (1),
        Version        INT              NOT NULL CONSTRAINT DF_ComunicadoEspecial_Template_Version DEFAULT (1),
        LegacyFileName NVARCHAR(260)    NULL,
        CreatedBy      NVARCHAR(200)    NOT NULL,
        CreatedAt      DATETIME2(0)     NOT NULL CONSTRAINT DF_ComunicadoEspecial_Template_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedBy      NVARCHAR(200)    NULL,
        UpdatedAt      DATETIME2(0)     NULL
    );
END;
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE name = 'IX_ComunicadoEspecial_Template_Tipo'
      AND object_id = OBJECT_ID('dbo.ComunicadoEspecial_Template')
)
BEGIN
    CREATE INDEX IX_ComunicadoEspecial_Template_Tipo
        ON dbo.ComunicadoEspecial_Template (Tipo, IsActive DESC, UpdatedAt DESC);
END;
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE name = 'UX_ComunicadoEspecial_Template_Tipo_Active'
      AND object_id = OBJECT_ID('dbo.ComunicadoEspecial_Template')
)
BEGIN
    CREATE UNIQUE INDEX UX_ComunicadoEspecial_Template_Tipo_Active
        ON dbo.ComunicadoEspecial_Template (Tipo)
        WHERE IsActive = 1;
END;
GO
