-- Fecha itens Queued cujo Email_Comunicado ja esta Sent (reenvio disparado; gap sync worker).
-- Escopo: PrimeiroEnvio 03/12/2026.

SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;

DECLARE @D date = '2026-12-03';

UPDATE i
   SET i.Status = N'Skipped',
       i.SendGridReason = COALESCE(NULLIF(LTRIM(RTRIM(i.SendGridReason)), N''), N'') + N' | Fechado 11/12: fila Sent.',
       i.FinalStatus = e.StatusEnvio,
       i.StatusCurrent = e.StatusEnvio,
       i.UpdatedAt = SYSUTCDATETIME()
FROM dbo.Notificacao_Resend_Item i
JOIN dbo.Notificacao_Resend_Batch b ON b.BatchId = i.BatchId
JOIN dbo.Notificacao_Arquivo_Status s ON s.Arquivo_Id = b.Arquivo_Id
JOIN dbo.Emails e ON e.X_Id_Message = i.X_Id_Message AND e.dtVencimento = i.dtVencimento
WHERE CONVERT(date, s.PrimeiroEnvio) = @D
  AND i.Status = N'Queued'
  AND EXISTS (
      SELECT 1 FROM dbo.Email_Comunicado ec
      WHERE ec.X_Id_Message = i.X_Id_Message AND ec.Status = N'Sent'
  );

PRINT 'Itens Queued fechados (fila Sent): ' + CAST(@@ROWCOUNT AS varchar(20));