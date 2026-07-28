IF COL_LENGTH('dbo.ComunicadoEspecial_Template', 'Subject') IS NULL
BEGIN
    ALTER TABLE dbo.ComunicadoEspecial_Template
        ADD Subject NVARCHAR(500) NULL;
END;
GO
