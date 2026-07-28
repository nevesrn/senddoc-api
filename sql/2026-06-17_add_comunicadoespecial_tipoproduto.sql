-- Identifica o produto do registro: COMUNICADO, IMOTIVADO ou INADIMPLENCIA.
-- IMPORTANTE: GO separa batches no SQL Server (coluna nova so existe no batch seguinte).

IF COL_LENGTH('dbo.ComunicadoEspecial_Registro', 'TipoProduto') IS NULL
BEGIN
    ALTER TABLE dbo.ComunicadoEspecial_Registro ADD TipoProduto NVARCHAR(20) NULL;
END;
GO

UPDATE r
   SET r.TipoProduto = UPPER(LTRIM(RTRIM(l.Tipo)))
  FROM dbo.ComunicadoEspecial_Registro r
  JOIN dbo.ComunicadoEspecial_Lote l ON l.LoteId = r.LoteId
 WHERE r.TipoProduto IS NULL
   AND NULLIF(LTRIM(RTRIM(l.Tipo)), '') IS NOT NULL;
GO

UPDATE dbo.ComunicadoEspecial_Registro
   SET TipoProduto = N'INADIMPLENCIA'
 WHERE TipoProduto IS NULL
   AND LTRIM(RTRIM(ISNULL(Cnpj, ''))) = '00000000000000';
GO

UPDATE dbo.ComunicadoEspecial_Registro
   SET TipoProduto = N'IMOTIVADO'
 WHERE TipoProduto IS NULL
   AND NULLIF(LTRIM(RTRIM(ISNULL(Cnpj, ''))), '') IS NOT NULL;
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE name = 'IX_ComunicadoEspecial_Registro_TipoProduto'
      AND object_id = OBJECT_ID('dbo.ComunicadoEspecial_Registro')
)
BEGIN
    CREATE INDEX IX_ComunicadoEspecial_Registro_TipoProduto
        ON dbo.ComunicadoEspecial_Registro (TipoProduto);
END;
GO
