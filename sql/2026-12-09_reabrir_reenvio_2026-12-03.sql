-- Reabre reenvio supressao SendGrid — primeiro envio 03/12/2026.
-- Inclui arquivos com IN11 ja baixado (In11Generated) se @IncluirIn11Baixado = 1.
-- Worker: RemoveSpamReports / RemoveHardBounces true. @DryRun = 1 preview.

SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;

DECLARE @DryRun bit = 0;
DECLARE @IncluirIn11Baixado bit = 1;
DECLARE @D date = '2026-12-03';

IF OBJECT_ID('tempdb..#TargetArquivo') IS NOT NULL DROP TABLE #TargetArquivo;
SELECT s.Arquivo_Id
INTO #TargetArquivo
FROM dbo.Notificacao_Arquivo_Status s
WHERE CONVERT(date, s.PrimeiroEnvio) = @D;

IF OBJECT_ID('tempdb..#EligibleBatch') IS NOT NULL DROP TABLE #EligibleBatch;
SELECT b.BatchId, b.Arquivo_Id, b.Arquivo_Nome, b.Status AS BatchStatus, b.In11FilePath
INTO #EligibleBatch
FROM dbo.Notificacao_Resend_Batch b
JOIN #TargetArquivo t ON t.Arquivo_Id = b.Arquivo_Id
WHERE @IncluirIn11Baixado = 1 OR b.Status <> N'In11Generated';

PRINT '=== Envios 03/12/2026 (escopo) ===';
SELECT eb.Arquivo_Id, eb.Arquivo_Nome, eb.BatchStatus, eb.In11FilePath,
       s.Insucesso, s.Sucesso, s.Total
FROM #EligibleBatch eb
LEFT JOIN dbo.Notificacao_Arquivo_Status s ON s.Arquivo_Id = eb.Arquivo_Id
ORDER BY eb.Arquivo_Id;

PRINT '=== PREVIEW Skipped supressao ===';
SELECT i.SendGridAction, COUNT(*) AS Qtd
FROM dbo.Notificacao_Resend_Item i
JOIN #EligibleBatch eb ON eb.BatchId = i.BatchId
WHERE i.Status = N'Skipped'
  AND i.SendGridAction IN (N'SpamReportSuppressed', N'HardBounceSuppressed', N'BounceSuppressed')
GROUP BY i.SendGridAction;

IF @DryRun = 1
BEGIN
    PRINT 'DRY RUN — @DryRun = 0 para aplicar.';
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
      AND i.SendGridAction IN (N'SpamReportSuppressed', N'HardBounceSuppressed', N'BounceSuppressed')
      AND e.StatusEnvio IN (21, 22, 23)
      AND e.StatusEnvio NOT IN (12, 13, 14);

    UPDATE i
       SET i.Status = N'Pending',
           i.SendGridAction = NULL,
           i.SendGridReason = N'Reaberto 03/12 — reenvio pos-IN11 com remocao supressao.',
           i.FinalStatus = NULL,
           i.StatusCurrent = i.StatusOriginal,
           i.UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Notificacao_Resend_Item i
    JOIN #EligibleBatch eb ON eb.BatchId = i.BatchId
    WHERE i.Status = N'Skipped'
      AND i.SendGridAction IN (N'SpamReportSuppressed', N'HardBounceSuppressed', N'BounceSuppressed');

    UPDATE i
       SET i.Status = N'Pending',
           i.SendGridAction = NULL,
           i.SendGridReason = N'Reaberto (Queued preso) 03/12.',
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
    WHERE b.Status IN (N'ResendCompleted', N'In11Ready', N'In11Generated');

    COMMIT TRAN;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRAN;
    THROW;
END CATCH

EXEC dbo.RebuildNotificacao_Arquivo_Status @DtInicio = '2026-04-29', @FullRefresh = 0;