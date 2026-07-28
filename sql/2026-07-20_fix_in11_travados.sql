-- ============================================================================
-- Notificacoes Hapvida: destravar IN11 (lotes ResendCompleted / Processing)
--
-- CAUSA (Confirmado em 2026-07-20):
--   Itens em Notificacao_Resend_Item com Status='Queued' e FinalStatus IN (11,31)
--   bloqueiam a liberacao In11Ready mesmo com StatusEnvio final e fila Sent.
--   Lotes ficam em Processing quando NotificacaoResendWorker nao conclui o ciclo.
--
-- USO:
--   @DryRun = 1  preview (default)
--   @DryRun = 0  aplica + rebuild snapshot
-- ============================================================================

SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;

DECLARE @DryRun bit = 1;

PRINT '=== ANTES: lotes travados ===';
SELECT
    b.Status,
    COUNT(*) AS Lotes,
    SUM(CASE WHEN b.In11EligibleAt <= SYSUTCDATETIME() THEN 1 ELSE 0 END) AS Prazo48hOk
FROM dbo.Notificacao_Resend_Batch b WITH (NOLOCK)
WHERE b.Status NOT IN ('In11Ready', 'In11Generated')
GROUP BY b.Status
ORDER BY b.Status;

PRINT '';
PRINT '=== ANTES: bloqueadores Queued ===';
SELECT
    b.BatchId,
    LEFT(b.Arquivo_Nome, 45) AS Arquivo,
    b.Status AS BatchStatus,
    COUNT(*) AS QueuedBloqueando
FROM dbo.Notificacao_Resend_Batch b WITH (NOLOCK)
JOIN dbo.Notificacao_Resend_Item i WITH (NOLOCK) ON i.BatchId = b.BatchId
WHERE b.Status IN ('ResendCompleted', 'Processing')
  AND i.Status = 'Queued'
  AND (i.FinalStatus IS NULL OR i.FinalStatus IN (11, 31))
GROUP BY b.BatchId, b.Arquivo_Nome, b.Status
ORDER BY QueuedBloqueando DESC;

IF @DryRun = 1
BEGIN
    PRINT '';
    PRINT 'DRY RUN — altere @DryRun = 0 para aplicar.';
    RETURN;
END

BEGIN TRY
    BEGIN TRAN;

    -- Webhook gap: fila Sent mas StatusEnvio=0
    UPDATE e
       SET e.StatusEnvio = 11
    FROM dbo.Emails e
    JOIN dbo.Email_Comunicado ec WITH (NOLOCK) ON ec.X_Id_Message = e.X_Id_Message
    WHERE e.StatusEnvio = 0
      AND ec.Status = 'Sent'
      AND e.X_Id_Message LIKE 'N%'
      AND e.dtEnvio >= '2025-06-01';

    PRINT 'Emails StatusEnvio 0->11 (fila Sent): ' + CAST(@@ROWCOUNT AS varchar(20));

    -- Reenvio concluido: nao deve permanecer Queued bloqueando IN11
    UPDATE i
       SET i.Status = 'Skipped',
           i.SendGridAction = COALESCE(NULLIF(LTRIM(RTRIM(i.SendGridAction)), ''), 'ResendComplete'),
           i.SendGridReason = COALESCE(NULLIF(LTRIM(RTRIM(i.SendGridReason)), ''), 'Concluido: StatusEnvio final e fila Sent.'),
           i.FinalStatus = e.StatusEnvio,
           i.StatusCurrent = e.StatusEnvio,
           i.UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Notificacao_Resend_Item i
    JOIN dbo.Notificacao_Resend_Batch b ON b.BatchId = i.BatchId
    JOIN dbo.Emails e ON e.X_Id_Message = i.X_Id_Message AND e.dtVencimento = i.dtVencimento
    WHERE b.Status IN ('ResendCompleted', 'Processing')
      AND i.Status = 'Queued'
      AND (i.FinalStatus IS NULL OR i.FinalStatus IN (11, 31))
      AND e.StatusEnvio NOT IN (0, 31)
      AND EXISTS (
          SELECT 1
          FROM dbo.Email_Comunicado ec WITH (NOLOCK)
          WHERE ec.X_Id_Message = e.X_Id_Message
            AND ec.Status = 'Sent'
      );

    PRINT 'Itens Queued concluidos (Skipped): ' + CAST(@@ROWCOUNT AS varchar(20));

    -- Processing sem Pending -> ResendCompleted
    UPDATE b
       SET b.Status = 'ResendCompleted',
           b.ResendCompletedAt = COALESCE(b.ResendCompletedAt, SYSUTCDATETIME()),
           b.UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Notificacao_Resend_Batch b
    WHERE b.Status = 'Processing'
      AND NOT EXISTS (
          SELECT 1
          FROM dbo.Notificacao_Resend_Item i
          WHERE i.BatchId = b.BatchId
            AND i.Status = 'Pending'
      );

    PRINT 'Lotes Processing -> ResendCompleted: ' + CAST(@@ROWCOUNT AS varchar(20));

    -- Insucesso final ainda com FinalStatus 11/NULL
    UPDATE i
       SET i.FinalStatus = e.StatusEnvio,
           i.StatusCurrent = e.StatusEnvio,
           i.UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Notificacao_Resend_Item i
    JOIN dbo.Notificacao_Resend_Batch b ON b.BatchId = i.BatchId
    JOIN dbo.Emails e ON e.X_Id_Message = i.X_Id_Message AND e.dtVencimento = i.dtVencimento
    WHERE b.Status = 'ResendCompleted'
      AND i.Status = 'Queued'
      AND e.StatusEnvio NOT IN (0, 11, 31)
      AND (i.FinalStatus IS NULL OR i.FinalStatus IN (11, 31));

    PRINT 'Itens FinalStatus sincronizado (insucesso): ' + CAST(@@ROWCOUNT AS varchar(20));

    -- Liberar IN11
    UPDATE b
       SET b.Status = 'In11Ready',
           b.In11ReadyAt = SYSUTCDATETIME(),
           b.UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Notificacao_Resend_Batch b
    WHERE b.Status = 'ResendCompleted'
      AND b.In11EligibleAt <= SYSUTCDATETIME()
      AND NOT EXISTS (
          SELECT 1
          FROM dbo.Notificacao_Resend_Item i
          WHERE i.BatchId = b.BatchId
            AND i.Status = 'Queued'
            AND (i.FinalStatus IS NULL OR i.FinalStatus IN (11, 31))
      );

    PRINT 'Lotes liberados In11Ready: ' + CAST(@@ROWCOUNT AS varchar(20));

    -- Lotes Processing/ResendCompleted sem pendencias (worker interrompido)
    UPDATE b
       SET b.Status = 'In11Ready',
           b.ResendCompletedAt = COALESCE(b.ResendCompletedAt, SYSUTCDATETIME()),
           b.In11ReadyAt = SYSUTCDATETIME(),
           b.UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Notificacao_Resend_Batch b
    WHERE b.Status IN ('Processing', 'ResendCompleted')
      AND b.In11EligibleAt <= SYSUTCDATETIME()
      AND NOT EXISTS (
          SELECT 1
          FROM dbo.Notificacao_Resend_Item i
          WHERE i.BatchId = b.BatchId
            AND i.Status IN ('Pending', 'Queued')
            AND (i.FinalStatus IS NULL OR i.FinalStatus IN (11, 31))
      );

    PRINT 'Lotes finais In11Ready (Processing/ResendCompleted): ' + CAST(@@ROWCOUNT AS varchar(20));

    COMMIT TRAN;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRAN;
    THROW;
END CATCH

PRINT '';
PRINT '=== Rebuild snapshot portal ===';
EXEC dbo.RebuildNotificacao_Arquivo_Status @FullRefresh = 1;

PRINT '';
PRINT '=== DEPOIS ===';
SELECT
    b.Status,
    COUNT(*) AS Lotes
FROM dbo.Notificacao_Resend_Batch b WITH (NOLOCK)
WHERE b.Status NOT IN ('In11Generated')
GROUP BY b.Status
ORDER BY b.Status;
