-- Reabre reenvio NT_1_1781_319888_EMAIL.TXT (Arquivo_Id 114077) — @DryRun = 1 preview.

SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;

DECLARE @DryRun bit = 0;

IF OBJECT_ID('tempdb..#TargetArquivo') IS NOT NULL DROP TABLE #TargetArquivo;
CREATE TABLE #TargetArquivo (Arquivo_Id INT NOT NULL PRIMARY KEY);
INSERT INTO #TargetArquivo (Arquivo_Id) VALUES (114077);

IF OBJECT_ID('tempdb..#EligibleBatch') IS NOT NULL DROP TABLE #EligibleBatch;
SELECT b.BatchId, b.Arquivo_Id, b.Arquivo_Nome, b.Status AS BatchStatus
INTO #EligibleBatch
FROM dbo.Notificacao_Resend_Batch b
JOIN #TargetArquivo t ON t.Arquivo_Id = b.Arquivo_Id;

SELECT s.Arquivo_Nome, s.Total, s.Sucesso, s.Insucesso, s.ResendStatus, eb.BatchStatus
FROM #EligibleBatch eb
JOIN dbo.Notificacao_Arquivo_Status s ON s.Arquivo_Id = eb.Arquivo_Id;

SELECT i.SendGridAction, i.Status, COUNT(*) AS Qtd
FROM dbo.Notificacao_Resend_Item i
JOIN #EligibleBatch eb ON eb.BatchId = i.BatchId
WHERE i.Status = N'Skipped'
  AND i.SendGridAction IN (N'SpamReportSuppressed', N'HardBounceSuppressed', N'BounceSuppressed')
GROUP BY i.SendGridAction, i.Status;

SELECT SUM(CASE WHEN i.Status = N'Pending' THEN 1 ELSE 0 END) AS Pending,
       SUM(CASE WHEN i.Status = N'Queued' THEN 1 ELSE 0 END) AS Queued,
       SUM(CASE WHEN i.Status = N'Skipped' AND i.SendGridAction = N'AlreadyDelivered' THEN 1 ELSE 0 END) AS SkipAlreadyDel
FROM dbo.Notificacao_Resend_Item i
JOIN #EligibleBatch eb ON eb.BatchId = i.BatchId;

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
    JOIN dbo.Notificacao_Resend_Item i ON i.X_Id_Message = e.X_Id_Message AND i.dtVencimento = e.dtVencimento
    JOIN #EligibleBatch eb ON eb.BatchId = i.BatchId
    WHERE i.Status = N'Skipped'
      AND i.SendGridAction IN (N'SpamReportSuppressed', N'HardBounceSuppressed', N'BounceSuppressed')
      AND e.StatusEnvio IN (21, 22, 23);

    UPDATE i
       SET i.Status = N'Pending',
           i.SendGridAction = NULL,
           i.SendGridReason = N'Reaberto 09/12 — NT_1_1781_319888.',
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
           i.SendGridReason = N'Reaberto 09/12 (Queued) — NT_1_1781.',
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
       OR EXISTS (SELECT 1 FROM dbo.Notificacao_Resend_Item i WHERE i.BatchId = b.BatchId AND i.Status IN (N'Pending', N'Queued'));

    COMMIT TRAN;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRAN;
    THROW;
END CATCH

-- Rebuild leve: so este arquivo via incremental (evita timeout do rebuild global)
EXEC dbo.RebuildNotificacao_Arquivo_Status @DtInicio = '2026-12-01', @FullRefresh = 0;