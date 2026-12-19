-- 2a rodada 03/12: itens Skipped com SpamReportRemoved/HardBounceRemoved (supressao ja removida, envio nao enfileirou).
-- Inclui Queued preso em lote In11Ready/ResendCompleted.
-- Worker 101: RemoveSpamReports / RemoveHardBounces true.
-- @DryRun = 1 preview.

SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;

DECLARE @DryRun bit = 0;
DECLARE @D date = '2026-12-03';

IF OBJECT_ID('tempdb..#TargetArquivo') IS NOT NULL DROP TABLE #TargetArquivo;
SELECT DISTINCT s.Arquivo_Id
INTO #TargetArquivo
FROM dbo.Notificacao_Arquivo_Status s
WHERE CONVERT(date, s.PrimeiroEnvio) = @D;

IF OBJECT_ID('tempdb..#EligibleBatch') IS NOT NULL DROP TABLE #EligibleBatch;
SELECT b.BatchId, b.Arquivo_Id, b.Arquivo_Nome, b.Status AS BatchStatus
INTO #EligibleBatch
FROM dbo.Notificacao_Resend_Batch b
JOIN #TargetArquivo t ON t.Arquivo_Id = b.Arquivo_Id;

PRINT '=== PREVIEW reabrir pos-remove ===';
SELECT i.SendGridAction, COUNT(*) AS Qtd
FROM dbo.Notificacao_Resend_Item i
JOIN #EligibleBatch eb ON eb.BatchId = i.BatchId
WHERE i.Status = N'Skipped'
  AND i.SendGridAction IN (N'SpamReportRemoved', N'HardBounceRemoved', N'TemporaryBounceRemoved')
GROUP BY i.SendGridAction;

SELECT i.Status, COUNT(*) AS Qtd
FROM dbo.Notificacao_Resend_Item i
JOIN #EligibleBatch eb ON eb.BatchId = i.BatchId
WHERE i.Status IN (N'Queued', N'Pending')
GROUP BY i.Status;

IF @DryRun = 1
BEGIN
    PRINT 'DRY RUN';
    RETURN;
END

BEGIN TRY
    BEGIN TRAN;

    UPDATE e
       SET e.StatusEnvio = 11
    FROM dbo.Emails e
    JOIN dbo.Notificacao_Resend_Item i
      ON i.X_Id_Message = e.X_Id_Message AND i.dtVencimento = e.dtVencimento
    JOIN #EligibleBatch eb ON eb.BatchId = i.BatchId
    WHERE i.Status = N'Skipped'
      AND i.SendGridAction IN (N'SpamReportRemoved', N'HardBounceRemoved', N'TemporaryBounceRemoved')
      AND e.StatusEnvio IN (21, 22, 23)
      AND e.StatusEnvio NOT IN (12, 13, 14);

    UPDATE i
       SET i.Status = N'Pending',
           i.SendGridAction = NULL,
           i.SendGridReason = N'Reaberto 10/12 — pos-remove SendGrid, retentar enfileirar.',
           i.FinalStatus = NULL,
           i.StatusCurrent = i.StatusOriginal,
           i.UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Notificacao_Resend_Item i
    JOIN #EligibleBatch eb ON eb.BatchId = i.BatchId
    WHERE i.Status = N'Skipped'
      AND i.SendGridAction IN (N'SpamReportRemoved', N'HardBounceRemoved', N'TemporaryBounceRemoved');

    UPDATE i
       SET i.Status = N'Pending',
           i.SendGridAction = NULL,
           i.SendGridReason = N'Reaberto 10/12 (Queued preso).',
           i.UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Notificacao_Resend_Item i
    JOIN #EligibleBatch eb ON eb.BatchId = i.BatchId
    WHERE i.Status = N'Queued';

    UPDATE b
       SET b.Status = N'Processing',
           b.ResendCompletedAt = NULL,
           b.In11ReadyAt = NULL,
           b.UpdatedAt = SYSUTCDATETIME(),
           b.LastError = NULL
    FROM dbo.Notificacao_Resend_Batch b
    JOIN #EligibleBatch eb ON eb.BatchId = b.BatchId
    WHERE b.Status IN (N'ResendCompleted', N'In11Ready', N'In11Generated')
      AND EXISTS (
          SELECT 1 FROM dbo.Notificacao_Resend_Item i
          WHERE i.BatchId = b.BatchId AND i.Status = N'Pending'
      );

    COMMIT TRAN;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRAN;
    THROW;
END CATCH