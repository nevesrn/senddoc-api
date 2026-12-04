-- Backfill: itens Skipped no reenvio (supressao SendGrid) com Emails.StatusEnvio ainda 0/11/31.
-- O NotificacaoResendWorker passa a aplicar isso a cada ciclo; rode uma vez para historico.

SET NOCOUNT ON;

UPDATE e
   SET StatusEnvio = mapped.NewStatus
FROM dbo.Emails e
INNER JOIN dbo.Notificacao_Resend_Item i
        ON i.X_Id_Message = e.X_Id_Message AND i.dtVencimento = e.dtVencimento
CROSS APPLY (
    SELECT CASE
        WHEN i.SendGridAction IN (N'HardBounceSuppressed', N'BounceSuppressed') THEN 21
        WHEN i.SendGridAction = N'TemporaryBounceSuppressed' THEN 22
        WHEN i.SendGridAction IN (N'SpamReportSuppressed', N'GlobalUnsubscribe') THEN 23
        ELSE NULL
    END AS NewStatus
) mapped
WHERE i.Status = N'Skipped'
  AND mapped.NewStatus IS NOT NULL
  AND e.StatusEnvio IN (0, 11, 31);

UPDATE i
   SET FinalStatus = e.StatusEnvio,
       StatusCurrent = e.StatusEnvio,
       UpdatedAt = SYSUTCDATETIME()
FROM dbo.Notificacao_Resend_Item i
INNER JOIN dbo.Emails e ON e.X_Id_Message = i.X_Id_Message AND e.dtVencimento = e.dtVencimento
WHERE i.Status = N'Skipped'
  AND i.SendGridAction IN (
        N'HardBounceSuppressed', N'BounceSuppressed', N'TemporaryBounceSuppressed',
        N'SpamReportSuppressed', N'GlobalUnsubscribe')
  AND (i.FinalStatus IS NULL OR i.FinalStatus IN (0, 11, 31))
  AND e.StatusEnvio NOT IN (0, 11, 31);

-- Opcional: alinhar snapshot de um arquivo (ex. 319330 PME)
-- EXEC dbo.RebuildNotificacao_Arquivo_Status @FullRefresh = 0;