-- Apelido de layout: slugs customizados alem dos 3 tipos legados de import.
IF COL_LENGTH('dbo.ComunicadoEspecial_Template', 'Tipo') IS NOT NULL
BEGIN
    ALTER TABLE dbo.ComunicadoEspecial_Template
        ALTER COLUMN Tipo NVARCHAR(64) NOT NULL;
END;
GO
