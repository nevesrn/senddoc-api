-- Lotes ResendCompleted com itens Queued nao sao processados pelo worker (so Pending/Processing).
SET NOCOUNT ON;
BEGIN TRY
    BEGIN TRAN;

    UPDATE i
       SET i.Status = N'Pending',
           i.SendGridReason = COALESCE(i.SendGridReason, N'') + N' | Queued->Pending fix 09/12.',
           i.UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Notificacao_Resend_Item i
    JOIN dbo.Notificacao_Resend_Batch b ON b.BatchId = i.BatchId
    JOIN dbo.Notificacao_Arquivo_Status s ON s.Arquivo_Id = b.Arquivo_Id
    WHERE CONVERT(date, s.PrimeiroEnvio) = '2026-12-03'
      AND i.Status = N'Queued';

    UPDATE b
       SET b.Status = N'Processing',
           b.ResendCompletedAt = NULL,
           b.In11ReadyAt = NULL,
           b.UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Notificacao_Resend_Batch b
    JOIN dbo.Notificacao_Arquivo_Status s ON s.Arquivo_Id = b.Arquivo_Id
    WHERE CONVERT(date, s.PrimeiroEnvio) = '2026-12-03'
      AND b.Status = N'ResendCompleted'
      AND EXISTS (SELECT 1 FROM dbo.Notificacao_Resend_Item i WHERE i.BatchId = b.BatchId AND i.Status = N'Pending');

    COMMIT TRAN;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRAN;
    THROW;
END CATCH