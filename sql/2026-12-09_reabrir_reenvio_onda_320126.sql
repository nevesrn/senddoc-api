-- Reabre reenvio (supressao SendGrid) só para arquivos elegiveis e SEM IN11 baixado.
-- Usar apos habilitar RemoveSpamReports / RemoveHardBounces no worker.
-- @DryRun = 1 apenas preview.
--
-- Escopo: preencha #TargetArquivo com Arquivo_Id OU NuRemessa (numeros Hapvida).
-- Arquivos com batch Status = In11Generated sao ignorados (IN11 ja baixado no portal).

SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;

DECLARE @DryRun bit = 1;

IF OBJECT_ID('tempdb..#TargetArquivo') IS NOT NULL DROP TABLE #TargetArquivo;
CREATE TABLE #TargetArquivo (Arquivo_Id INT NOT NULL PRIMARY KEY);

-- Opcao A: intervalo da onda 07/12 (320126-320143) — comente se for usar só lista.
INSERT INTO #TargetArquivo (Arquivo_Id)
SELECT DISTINCT b.Arquivo_Id
FROM dbo.Notificacao_Resend_Batch b
WHERE b.Arquivo_Id BETWEEN 114651 AND 114665;

-- Opcao B: lista de numeros de remessa (NuRemessa Hapvida no nome NT_* / snapshot)
/*
DELETE FROM #TargetArquivo;
INSERT INTO #TargetArquivo (Arquivo_Id)
SELECT DISTINCT s.Arquivo_Id
FROM dbo.Notificacao_Arquivo_Status s
WHERE s.Arquivo_Nome LIKE N'%320126%'  -- repetir UNION por remessa OU:
   OR s.Arquivo_Nome LIKE N'%320127%';
-- Alternativa: JOIN dbo.Notificacao_Remessa_Aprovacao a ON a.NuRemessa IN (N'320126', N'320127') ...
*/

-- Opcao C: Arquivo_Id direto
/*
DELETE FROM #TargetArquivo;
INSERT INTO #TargetArquivo (Arquivo_Id) VALUES (114651), (114652);
*/

IF OBJECT_ID('tempdb..#EligibleBatch') IS NOT NULL DROP TABLE #EligibleBatch;
SELECT b.BatchId, b.Arquivo_Id, b.Arquivo_Nome, b.Status AS BatchStatus
INTO #EligibleBatch
FROM dbo.Notificacao_Resend_Batch b
JOIN #TargetArquivo t ON t.Arquivo_Id = b.Arquivo_Id
WHERE b.Status <> N'In11Generated';

PRINT '=== Escopo (sem IN11 baixado) ===';
SELECT eb.Arquivo_Id, eb.Arquivo_Nome, eb.BatchStatus,
       s.ResendStatus, s.Insucesso, s.IsProcessed
FROM #EligibleBatch eb
LEFT JOIN dbo.Notificacao_Arquivo_Status s ON s.Arquivo_Id = eb.Arquivo_Id
ORDER BY eb.Arquivo_Id;

PRINT '=== Excluidos (IN11 ja baixado) ===';
SELECT b.Arquivo_Id, b.Arquivo_Nome, b.Status, b.In11FilePath
FROM dbo.Notificacao_Resend_Batch b
JOIN #TargetArquivo t ON t.Arquivo_Id = b.Arquivo_Id
WHERE b.Status = N'In11Generated';

PRINT '=== PREVIEW itens Skipped por supressao (elegiveis) ===';
SELECT i.SendGridAction, COUNT(*) AS Qtd
FROM dbo.Notificacao_Resend_Item i
JOIN #EligibleBatch eb ON eb.BatchId = i.BatchId
WHERE i.Status = N'Skipped'
  AND i.SendGridAction IN (N'SpamReportSuppressed', N'HardBounceSuppressed', N'BounceSuppressed')
GROUP BY i.SendGridAction;

IF @DryRun = 1
BEGIN
    PRINT 'DRY RUN — defina @DryRun = 0 para aplicar.';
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

    PRINT 'Emails 21/22/23 -> 11: ' + CAST(@@ROWCOUNT AS varchar(20));

    UPDATE i
       SET i.Status = N'Pending',
           i.SendGridAction = NULL,
           i.SendGridReason = N'Reaberto para reenvio com remocao de supressao SendGrid.',
           i.FinalStatus = NULL,
           i.StatusCurrent = i.StatusOriginal,
           i.UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Notificacao_Resend_Item i
    JOIN #EligibleBatch eb ON eb.BatchId = i.BatchId
    WHERE i.Status = N'Skipped'
      AND i.SendGridAction IN (N'SpamReportSuppressed', N'HardBounceSuppressed', N'BounceSuppressed');

    PRINT 'Itens Skipped -> Pending: ' + CAST(@@ROWCOUNT AS varchar(20));

    UPDATE i
       SET i.Status = N'Pending',
           i.SendGridAction = NULL,
           i.SendGridReason = N'Reaberto (Queued preso).',
           i.UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Notificacao_Resend_Item i
    JOIN #EligibleBatch eb ON eb.BatchId = i.BatchId
    WHERE i.Status = N'Queued';

    PRINT 'Itens Queued -> Pending: ' + CAST(@@ROWCOUNT AS varchar(20));

    UPDATE b
       SET b.Status = N'Processing',
           b.ResendCompletedAt = NULL,
           b.In11ReadyAt = NULL,
           b.UpdatedAt = SYSUTCDATETIME(),
           b.LastError = NULL
    FROM dbo.Notificacao_Resend_Batch b
    JOIN #EligibleBatch eb ON eb.BatchId = b.BatchId
    WHERE b.Status = N'ResendCompleted';

    PRINT 'Lotes ResendCompleted -> Processing: ' + CAST(@@ROWCOUNT AS varchar(20));

    COMMIT TRAN;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRAN;
    THROW;
END CATCH

EXEC dbo.RebuildNotificacao_Arquivo_Status @DtInicio = '2026-04-29', @FullRefresh = 0;