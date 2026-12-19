-- NT_1_1821_320126_EMAIL.TXT (Arquivo_Id 114655, BatchId 560)
-- 1 item Queued + Email_Comunicado Sent + StatusEnvio 21 travava fechamento da fila de reenvio.

SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;

BEGIN TRY
    BEGIN TRAN;

    UPDATE i
       SET i.Status = N'Skipped',
           i.SendGridAction = N'ManualIn11Release',
           i.SendGridReason = N'Liberacao manual IN11 11/12: reenvio na fila Sent; StatusEnvio=21; item retirado de Queued.',
           i.FinalStatus = 21,
           i.StatusCurrent = 21,
           i.UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Notificacao_Resend_Item i
    WHERE i.ItemId = 55528279 AND i.BatchId = 560 AND i.Status = N'Queued';

    UPDATE b
       SET b.Status = N'In11Ready',
           b.ResendCompletedAt = COALESCE(b.ResendCompletedAt, SYSUTCDATETIME()),
           b.In11ReadyAt = COALESCE(b.In11ReadyAt, SYSUTCDATETIME()),
           b.UpdatedAt = SYSUTCDATETIME(),
           b.LastError = NULL
    FROM dbo.Notificacao_Resend_Batch b
    WHERE b.BatchId = 560
      AND NOT EXISTS (
          SELECT 1 FROM dbo.Notificacao_Resend_Item i
          WHERE i.BatchId = 560 AND i.Status IN (N'Pending', N'Queued')
      );

    COMMIT TRAN;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRAN;
    THROW;
END CATCH

EXEC dbo.RebuildNotificacao_Arquivo_Status @DtInicio = '2026-12-01', @FullRefresh = 0;

SELECT s.Arquivo_Nome, s.Pendente, s.Insucesso, s.ResendStatus, s.IsProcessed,
       b.Status AS BatchStatus, b.In11ReadyAt, b.In11FilePath
FROM dbo.Notificacao_Arquivo_Status s
LEFT JOIN dbo.Notificacao_Resend_Batch b ON b.Arquivo_Id = s.Arquivo_Id
WHERE s.Arquivo_Id = 114655;