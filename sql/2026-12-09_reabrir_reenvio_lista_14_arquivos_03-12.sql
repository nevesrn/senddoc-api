-- Reabre reenvio (supressao SendGrid) para lista fixa — remessas 03/12/2026 (14 arquivos).
-- Worker 101: RemoveSpamReports / RemoveHardBounces = true.
-- @DryRun = 1 preview.

SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;

DECLARE @DryRun bit = 0;

IF OBJECT_ID('tempdb..#TargetArquivo') IS NOT NULL DROP TABLE #TargetArquivo;
CREATE TABLE #TargetArquivo (Arquivo_Id INT NOT NULL PRIMARY KEY);

INSERT INTO #TargetArquivo (Arquivo_Id)
SELECT DISTINCT s.Arquivo_Id
FROM dbo.Notificacao_Arquivo_Status s
WHERE s.Arquivo_Nome IN (
    N'NT_10_1798_319905_PME_EMAIL.TXT',
    N'NT_9_1795_319902_PME_EMAIL.TXT',
    N'NT_9_1794_319901_PJ_EMAIL.TXT',
    N'NT_9_1793_319900_EMAIL.TXT',
    N'NT_10_1797_319904_PJ_EMAIL.TXT',
    N'NT_10_1796_319903_EMAIL.TXT',
    N'NT_14_1792_319899_PME_EMAIL.TXT',
    N'NT_14_1791_319898_PJ_EMAIL.TXT',
    N'NT_14_1790_319897_EMAIL.TXT',
    N'NT_8_1786_319893_PME_EMAIL.TXT',
    N'NT_8_1785_319892_PJ_EMAIL.TXT',
    N'NT_8_1784_319891_EMAIL.TXT',
    N'NT_1_1783_319890_PME_EMAIL.TXT',
    N'NT_1_1782_319889_PJ_EMAIL.TXT'
);

IF OBJECT_ID('tempdb..#EligibleBatch') IS NOT NULL DROP TABLE #EligibleBatch;
SELECT b.BatchId, b.Arquivo_Id, b.Arquivo_Nome, b.Status AS BatchStatus
INTO #EligibleBatch
FROM dbo.Notificacao_Resend_Batch b
JOIN #TargetArquivo t ON t.Arquivo_Id = b.Arquivo_Id;

PRINT '=== Escopo (14 arquivos) ===';
SELECT eb.Arquivo_Id, eb.Arquivo_Nome, eb.BatchStatus,
       s.Insucesso, s.Sucesso, s.ResendStatus
FROM #EligibleBatch eb
LEFT JOIN dbo.Notificacao_Arquivo_Status s ON s.Arquivo_Id = eb.Arquivo_Id
ORDER BY s.Insucesso DESC;

PRINT '=== PREVIEW Skipped supressao ===';
SELECT i.SendGridAction, COUNT(*) AS Qtd
FROM dbo.Notificacao_Resend_Item i
JOIN #EligibleBatch eb ON eb.BatchId = i.BatchId
WHERE i.Status = N'Skipped'
  AND i.SendGridAction IN (N'SpamReportSuppressed', N'HardBounceSuppressed', N'BounceSuppressed')
GROUP BY i.SendGridAction;

PRINT '=== PREVIEW fila ativa (Pending/Queued) ===';
SELECT eb.Arquivo_Nome, eb.BatchStatus,
       SUM(CASE WHEN i.Status = N'Pending' THEN 1 ELSE 0 END) AS Pending,
       SUM(CASE WHEN i.Status = N'Queued' THEN 1 ELSE 0 END) AS Queued
FROM #EligibleBatch eb
LEFT JOIN dbo.Notificacao_Resend_Item i ON i.BatchId = eb.BatchId
GROUP BY eb.Arquivo_Nome, eb.BatchStatus
HAVING SUM(CASE WHEN i.Status IN (N'Pending', N'Queued') THEN 1 ELSE 0 END) > 0
ORDER BY Pending DESC;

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
           i.SendGridReason = N'Reaberto 09/12 — lista 14 arquivos 03/12, remocao supressao.',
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
           i.SendGridReason = N'Reaberto 09/12 (Queued preso) — lista 14.',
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
       OR EXISTS (
            SELECT 1 FROM dbo.Notificacao_Resend_Item i
            WHERE i.BatchId = b.BatchId AND i.Status IN (N'Pending', N'Queued')
       );

    COMMIT TRAN;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRAN;
    THROW;
END CATCH

EXEC dbo.RebuildNotificacao_Arquivo_Status @DtInicio = '2026-04-29', @FullRefresh = 0;