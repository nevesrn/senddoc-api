IF COL_LENGTH('dbo.ComunicadoEspecial_Lote', 'ImportedAt') IS NULL
BEGIN
    ALTER TABLE dbo.ComunicadoEspecial_Lote
        ADD ImportedAt DATETIME2(0) NULL;
END;
GO

UPDATE l
   SET ImportedAt = x.FirstSent
  FROM dbo.ComunicadoEspecial_Lote l
  JOIN (
        SELECT LoteId, MIN(SentAt) AS FirstSent
          FROM dbo.ComunicadoEspecial_Registro WITH (NOLOCK)
         GROUP BY LoteId
       ) x ON x.LoteId = l.LoteId
 WHERE l.ImportedAt IS NULL
   AND x.FirstSent IS NOT NULL;
