-- Fila de carimbo Serpro (ComunicadoStampWorker no SRV-101).
IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE name = 'IX_ComunicadoEspecial_Registro_PendingStamp'
      AND object_id = OBJECT_ID('dbo.ComunicadoEspecial_Registro')
)
BEGIN
    CREATE INDEX IX_ComunicadoEspecial_Registro_PendingStamp
        ON dbo.ComunicadoEspecial_Registro (Status, RegistroId)
        WHERE Status = 'PendingStamp';
END
GO
