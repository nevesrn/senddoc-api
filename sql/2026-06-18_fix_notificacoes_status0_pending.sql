-- ============================================================================
-- Notificacoes: diagnostico de diferenca + requeue Email_Comunicado Pending
-- Banco: senddoc
--
-- Diferenca = (Sucesso + Insucesso + Processado) - Total
-- Valor negativo = registros fora desses buckets (quase sempre StatusEnvio = 0)
--
-- FIX: coloca Email_Comunicado em Pending para Emails com StatusEnvio=0
--      SOMENTE quando ja existe fila e status atual permite reenvio seguro.
--      NAO re-enfileira linhas ja Sent (evita duplicata no SendGrid).
-- ============================================================================

SET NOCOUNT ON;

DECLARE @DryRun bit = 1;  -- 1 = so mostra | 0 = executa UPDATE

DECLARE @Arquivos TABLE (Nome nvarchar(260) NOT NULL);
INSERT INTO @Arquivos (Nome) VALUES
 (N'NT16062026151033.TXT_EMAIL.TXT'),
 (N'NT.ND.16062026151420.TXT_EMAIL.TXT'),
 (N'NT12062026104023.TXT_EMAIL.TXT'),
 (N'NT.CC.12062026104712.TXT_EMAIL.TXT'),
 (N'NT03062026130334.TXT_EMAIL.TXT'),
 (N'NT09062026151018.TXT_EMAIL.TXT'),
 (N'NT.ND.14052026174821.TXT_EMAIL.TXT');

PRINT '=== RESUMO POR ARQUIVO ===';
;WITH Base AS (
    SELECT
        ea.Arquivo_Id,
        LTRIM(RTRIM(ea.Arquivo_Nome)) AS Arquivo_Nome,
        COUNT(*) AS TotalEmails,
        SUM(CASE WHEN e.StatusEnvio IN (12,13,14) THEN 1 ELSE 0 END) AS Sucesso,
        SUM(CASE WHEN e.StatusEnvio BETWEEN 21 AND 29 THEN 1 ELSE 0 END) AS Insucesso,
        SUM(CASE WHEN e.StatusEnvio = 11 THEN 1 ELSE 0 END) AS Processado,
        SUM(CASE WHEN e.StatusEnvio = 0 THEN 1 ELSE 0 END) AS Status0
    FROM dbo.Email_Arquivo ea WITH (NOLOCK)
    JOIN dbo.Emails e WITH (NOLOCK) ON e.Arquivo_id = ea.Arquivo_Id
    JOIN @Arquivos a ON a.Nome = LTRIM(RTRIM(ea.Arquivo_Nome))
    WHERE (
            NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
         OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'
    )
    GROUP BY ea.Arquivo_Id, ea.Arquivo_Nome
)
SELECT
    *,
    (Sucesso + Insucesso + Processado) AS SomaContada,
    (Sucesso + Insucesso + Processado) - TotalEmails AS Diferenca,
    Status0 AS ProvavelExplicacaoDiff
FROM Base
ORDER BY Arquivo_Nome;

PRINT '';
PRINT '=== StatusEnvio=0 x Fila Email_Comunicado ===';
SELECT
    LTRIM(RTRIM(ea.Arquivo_Nome)) AS Arquivo_Nome,
    COALESCE(ec.Status, '(sem fila)') AS FilaStatus,
    COUNT(*) AS Qtd
FROM dbo.Emails e WITH (NOLOCK)
JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
JOIN @Arquivos a ON a.Nome = LTRIM(RTRIM(ea.Arquivo_Nome))
LEFT JOIN dbo.Email_Comunicado ec WITH (NOLOCK) ON ec.X_Id_Message = e.X_Id_Message
WHERE e.StatusEnvio = 0
  AND (
        NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
     OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'
  )
GROUP BY ea.Arquivo_Nome, COALESCE(ec.Status, '(sem fila)')
ORDER BY ea.Arquivo_Nome, Qtd DESC;

PRINT '';
PRINT '=== Lote reenvio / IN11 (NT16062026151033 etc.) ===';
SELECT
    LTRIM(RTRIM(ea.Arquivo_Nome)) AS Arquivo_Nome,
    b.BatchId,
    b.Status AS ResendStatus,
    b.ResendCompletedAt,
    b.In11EligibleAt,
    b.In11ReadyAt,
    CASE WHEN b.In11EligibleAt <= SYSUTCDATETIME() THEN 'SIM' ELSE 'NAO' END AS In11PrazoOk,
    (SELECT COUNT(*) FROM dbo.Notificacao_Resend_Item i WITH (NOLOCK) WHERE i.BatchId = b.BatchId AND i.Status = 'Queued') AS QueuedItems,
    (SELECT COUNT(*) FROM dbo.Notificacao_Resend_Item i WITH (NOLOCK) WHERE i.BatchId = b.BatchId AND i.Status = 'Queued' AND (i.FinalStatus IS NULL OR i.FinalStatus IN (11,31))) AS QueuedBloqueandoIn11
FROM dbo.Email_Arquivo ea WITH (NOLOCK)
JOIN @Arquivos a ON a.Nome = LTRIM(RTRIM(ea.Arquivo_Nome))
LEFT JOIN dbo.Notificacao_Resend_Batch b WITH (NOLOCK) ON b.Arquivo_Id = ea.Arquivo_Id
ORDER BY ea.Arquivo_Nome, b.BatchId DESC;

PRINT '';
PRINT '=== CANDIDATOS A REQUEUE (StatusEnvio=0, fila Error ou Pending travado) ===';
SELECT
    ea.Arquivo_Id,
    LTRIM(RTRIM(ea.Arquivo_Nome)) AS Arquivo_Nome,
    COUNT(*) AS QtdRequeue
FROM dbo.Emails e WITH (NOLOCK)
JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
JOIN @Arquivos a ON a.Nome = LTRIM(RTRIM(ea.Arquivo_Nome))
JOIN dbo.Email_Comunicado ec WITH (NOLOCK) ON ec.X_Id_Message = e.X_Id_Message
WHERE e.StatusEnvio = 0
  AND ec.Status IN ('Error', 'Pending')
  AND (
        NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
     OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'
  )
GROUP BY ea.Arquivo_Id, ea.Arquivo_Nome
ORDER BY ea.Arquivo_Nome;

PRINT '';
PRINT '=== SEM FILA (precisa recovery HapvidaNotificacaoRecovery, nao so Pending) ===';
SELECT
    LTRIM(RTRIM(ea.Arquivo_Nome)) AS Arquivo_Nome,
    COUNT(*) AS SemFila
FROM dbo.Emails e WITH (NOLOCK)
JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
JOIN @Arquivos a ON a.Nome = LTRIM(RTRIM(ea.Arquivo_Nome))
WHERE e.StatusEnvio = 0
  AND NOT EXISTS (SELECT 1 FROM dbo.Email_Comunicado ec WITH (NOLOCK) WHERE ec.X_Id_Message = e.X_Id_Message)
  AND (
        NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
     OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'
  )
GROUP BY ea.Arquivo_Nome
ORDER BY ea.Arquivo_Nome;

IF @DryRun = 1
BEGIN
    PRINT '';
    PRINT 'DRY RUN: nenhum UPDATE executado. Para aplicar, altere @DryRun = 0.';
END
ELSE
BEGIN
    PRINT '';
    PRINT '=== APLICANDO REQUEUE Email_Comunicado -> Pending ===';

    UPDATE ec
       SET ec.Status = 'Pending',
           ec.LastError = NULL,
           ec.UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Email_Comunicado ec
    JOIN dbo.Emails e WITH (NOLOCK) ON e.X_Id_Message = ec.X_Id_Message
    JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
    JOIN @Arquivos a ON a.Nome = LTRIM(RTRIM(ea.Arquivo_Nome))
    WHERE e.StatusEnvio = 0
      AND ec.Status IN ('Error', 'Pending')
      AND (
            NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
         OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'
      );

    PRINT 'Linhas atualizadas em Email_Comunicado: ' + CAST(@@ROWCOUNT AS varchar(20));
END

-- Sync FinalStatus para destravar IN11 (ResendCompleted + Queued aguardando webhook)
IF @DryRun = 0
BEGIN
    UPDATE i
       SET i.FinalStatus = e.StatusEnvio,
           i.StatusCurrent = e.StatusEnvio,
           i.UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Notificacao_Resend_Item i
    JOIN dbo.Notificacao_Resend_Batch b ON b.BatchId = i.BatchId
    JOIN dbo.Emails e ON e.X_Id_Message = i.X_Id_Message AND e.dtVencimento = i.dtVencimento
    JOIN dbo.Email_Arquivo ea ON ea.Arquivo_Id = e.Arquivo_id
    JOIN @Arquivos a ON a.Nome = LTRIM(RTRIM(ea.Arquivo_Nome))
    WHERE b.Status = 'ResendCompleted'
      AND i.Status = 'Queued'
      AND e.StatusEnvio NOT IN (0, 11, 31)
      AND (i.FinalStatus IS NULL OR i.FinalStatus IN (11, 31));

    PRINT 'Itens reenvio com FinalStatus sincronizado: ' + CAST(@@ROWCOUNT AS varchar(20));
END
