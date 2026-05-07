IF COL_LENGTH('dbo.ComunicadoEspecial_Registro', 'TelefoneWhatsapp') IS NULL
BEGIN
    ALTER TABLE dbo.ComunicadoEspecial_Registro
        ADD TelefoneWhatsapp NVARCHAR(20) NULL;
END;
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE name = 'IX_ComunicadoEspecial_Registro_TelefoneWhatsapp'
      AND object_id = OBJECT_ID('dbo.ComunicadoEspecial_Registro')
)
BEGIN
    CREATE INDEX IX_ComunicadoEspecial_Registro_TelefoneWhatsapp
        ON dbo.ComunicadoEspecial_Registro (TelefoneWhatsapp)
        WHERE TelefoneWhatsapp IS NOT NULL;
END;
GO
