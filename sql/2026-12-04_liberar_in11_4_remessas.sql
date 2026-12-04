-- Liberacao manual IN11 — 319328 + 319888/319889/319890 (operador 2026-12-04)
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;

BEGIN TRY
    BEGIN TRAN;

    -- 319328: item Pending trava worker (SendGridReason longo)
    UPDATE dbo.Notificacao_Resend_Item
       SET Status = 'Skipped',
           SendGridAction = 'ManualIn11Release',
           SendGridReason = N'Liberacao manual IN11: bounce final StatusEnvio=23; item retirado da fila Pending.',
           FinalStatus = 23,
           StatusCurrent = 23,
           UpdatedAt = SYSUTCDATETIME()
     WHERE ItemId = 55521614 AND BatchId = 518;

    UPDATE dbo.Notificacao_Resend_Batch
       SET Status = 'ResendCompleted',
           ResendCompletedAt = COALESCE(ResendCompletedAt, SYSUTCDATETIME()),
           UpdatedAt = SYSUTCDATETIME()
     WHERE BatchId = 518
       AND NOT EXISTS (
           SELECT 1 FROM dbo.Notificacao_Resend_Item i
            WHERE i.BatchId = 518 AND i.Status = 'Pending'
       );

    UPDATE dbo.Notificacao_Resend_Batch
       SET Status = 'In11Ready',
           In11ReadyAt = SYSUTCDATETIME(),
           UpdatedAt = SYSUTCDATETIME()
     WHERE BatchId = 518;

    -- 319888 / 319889 / 319890: lote ainda nao existia — liberacao antecipada (override operacional)
    ;WITH El AS (
        SELECT ea.Arquivo_Id, ea.Arquivo_Nome,
               MIN(COALESCE(CAST(ec.SentAt AS datetime2(3)), CAST(e.dtEnvio AS datetime2(3)))) AS FirstSentAt
          FROM dbo.Email_Arquivo ea
          JOIN dbo.Emails e ON e.Arquivo_Id = ea.Arquivo_Id
          LEFT JOIN dbo.Email_Comunicado ec ON ec.X_Id_Message = e.X_Id_Message
         WHERE ea.Arquivo_Id IN (114075, 114076, 114077)
         GROUP BY ea.Arquivo_Id, ea.Arquivo_Nome
    )
    INSERT INTO dbo.Notificacao_Resend_Batch
        (Arquivo_Id, Arquivo_Nome, FirstSentAt, EligibleAt, In11EligibleAt, Status, ResendCompletedAt, In11ReadyAt)
    SELECT el.Arquivo_Id, el.Arquivo_Nome, el.FirstSentAt,
           DATEADD(HOUR, 24, el.FirstSentAt),
           DATEADD(HOUR, 48, el.FirstSentAt),
           'In11Ready', SYSUTCDATETIME(), SYSUTCDATETIME()
      FROM El el
     WHERE NOT EXISTS (SELECT 1 FROM dbo.Notificacao_Resend_Batch b WHERE b.Arquivo_Id = el.Arquivo_Id);

    UPDATE b
       SET Status = 'In11Ready',
           In11ReadyAt = SYSUTCDATETIME(),
           ResendCompletedAt = COALESCE(b.ResendCompletedAt, SYSUTCDATETIME()),
           UpdatedAt = SYSUTCDATETIME()
      FROM dbo.Notificacao_Resend_Batch b
     WHERE b.Arquivo_Id IN (114075, 114076, 114077)
       AND b.Status NOT IN ('In11Ready', 'In11Generated');

    COMMIT TRAN;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRAN;
    THROW;
END CATCH

EXEC dbo.RebuildNotificacao_Arquivo_Status @FullRefresh = 1;

SELECT b.BatchId, b.Arquivo_Nome, b.Status, b.In11ReadyAt
  FROM dbo.Notificacao_Resend_Batch b
 WHERE b.Arquivo_Id IN (113508, 114075, 114076, 114077)
 ORDER BY b.Arquivo_Id;

SELECT s.Arquivo_Nome, s.ResendStatus, s.In11ReadyAt, s.IsProcessed
  FROM dbo.Notificacao_Arquivo_Status s
 WHERE s.Arquivo_Id IN (113508, 114075, 114076, 114077);