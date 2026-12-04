/*
    TipoLote BE: arquivos H/C/N/P.FE.BE e *.FECOP.BE (fluxo grafica, igual PF).
    I.FE / I.FECOP continuam PJ.
    Idempotente.
*/

IF EXISTS (
    SELECT 1
      FROM sys.check_constraints
     WHERE name = N'CK_Hapvida_Remessa_Aprovacao_Tipo'
       AND definition NOT LIKE '%''BE''%'
)
BEGIN
    ALTER TABLE dbo.Hapvida_Remessa_Aprovacao
        DROP CONSTRAINT CK_Hapvida_Remessa_Aprovacao_Tipo;
END
GO

IF NOT EXISTS (
    SELECT 1
      FROM sys.check_constraints
     WHERE name = N'CK_Hapvida_Remessa_Aprovacao_Tipo'
)
BEGIN
    ALTER TABLE dbo.Hapvida_Remessa_Aprovacao
        ADD CONSTRAINT CK_Hapvida_Remessa_Aprovacao_Tipo
            CHECK (TipoLote IN ('PF', 'PJ', 'MISTO', 'BE'));
END
GO
