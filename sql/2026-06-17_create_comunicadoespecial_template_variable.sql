IF OBJECT_ID('dbo.ComunicadoEspecial_TemplateVariable', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ComunicadoEspecial_TemplateVariable
    (
        VariableId   INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ComunicadoEspecial_TemplateVariable PRIMARY KEY,
        TemplateId   UNIQUEIDENTIFIER  NOT NULL,
        Placeholder  NVARCHAR(100)     NOT NULL,
        Source       NVARCHAR(20)      NOT NULL,
        ColumnName   NVARCHAR(100)     NULL,
        ConfigKey    NVARCHAR(50)      NULL,
        ComputedKey  NVARCHAR(50)      NULL,
        DefaultValue NVARCHAR(500)     NULL,
        Required     BIT               NOT NULL CONSTRAINT DF_ComunicadoEspecial_TemplateVariable_Required DEFAULT (0),
        SortOrder    INT               NOT NULL CONSTRAINT DF_ComunicadoEspecial_TemplateVariable_SortOrder DEFAULT (0),
        CONSTRAINT FK_ComunicadoEspecial_TemplateVariable_Template
            FOREIGN KEY (TemplateId) REFERENCES dbo.ComunicadoEspecial_Template (TemplateId)
    );
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_ComunicadoEspecial_TemplateVariable_TemplateId'
      AND object_id = OBJECT_ID('dbo.ComunicadoEspecial_TemplateVariable')
)
BEGIN
    CREATE INDEX IX_ComunicadoEspecial_TemplateVariable_TemplateId
        ON dbo.ComunicadoEspecial_TemplateVariable (TemplateId, SortOrder, VariableId);
END;
GO
