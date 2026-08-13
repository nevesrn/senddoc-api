-- =============================================================================
-- Email_Comunicado: 1 linha por notificacao (X_Id N%)
-- =============================================================================
-- ORDEM OBRIGATORIA:
--   1) _deploy_staging/dedup_email_comunicado_manter_primeiro.sql (@Executar=1, COMMIT)
--   2) Este script (criar indice)
--   3) Deploy HapvidaNotificacaoConsole + SenddocUploadComunicados (upsert por X_Id)
--
-- NOTA: indice FILTRADO no SQL Server NAO aceita LIKE no WHERE.
--       Filtro usado: Tipo = 'N' (mesmo valor gravado pelo console/upload).
--
-- Comunicados especiais (C%) ficam fora do indice — cadencia repete codigo.
-- Rollback: DROP INDEX UX_Email_Comunicado_XId_N ON dbo.Email_Comunicado;
-- =============================================================================

SET NOCOUNT ON;

IF COL_LENGTH('dbo.Email_Comunicado', 'Tipo') IS NULL
BEGIN
    RAISERROR('Coluna Tipo ausente em Email_Comunicado.', 16, 1);
    RETURN;
END;

PRINT '=== Linhas N% com Tipo <> N (corrigir antes do indice, se houver) ===';

SELECT COUNT(*) AS QtdInconsistente
FROM dbo.Email_Comunicado ec WITH (NOLOCK)
WHERE ec.X_Id_Message LIKE 'N%'
  AND ISNULL(LTRIM(RTRIM(ec.Tipo)), '') <> 'N';

IF EXISTS (
    SELECT 1
    FROM dbo.Email_Comunicado ec WITH (NOLOCK)
    WHERE ec.X_Id_Message LIKE 'N%'
    GROUP BY ec.X_Id_Message
    HAVING COUNT(*) > 1
)
BEGIN
    RAISERROR('Duplicatas N%% em Email_Comunicado. Rode dedup_email_comunicado_manter_primeiro.sql antes.', 16, 1);
    RETURN;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_Email_Comunicado_XId_N'
      AND object_id = OBJECT_ID('dbo.Email_Comunicado')
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_Email_Comunicado_XId_N
    ON dbo.Email_Comunicado (X_Id_Message)
    WHERE Tipo = 'N'
      AND X_Id_Message IS NOT NULL;

    PRINT 'Indice UX_Email_Comunicado_XId_N criado.';
END
ELSE
    PRINT 'Indice UX_Email_Comunicado_XId_N ja existe.';
