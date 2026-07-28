IF COL_LENGTH('dbo.ComunicadoEspecial_Registro', 'Lote') IS NULL
BEGIN
    ALTER TABLE dbo.ComunicadoEspecial_Registro
    ADD Lote NVARCHAR(100) NULL;
END;
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE name = 'IX_ComunicadoEspecial_Registro_Lote'
      AND object_id = OBJECT_ID('dbo.ComunicadoEspecial_Registro')
)
BEGIN
    CREATE INDEX IX_ComunicadoEspecial_Registro_Lote
        ON dbo.ComunicadoEspecial_Registro (Lote);
END;
GO
