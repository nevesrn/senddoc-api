SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRAN;

UPDATE e
   SET e.StatusEnvio = 11
FROM dbo.Emails e
WHERE e.Arquivo_id = 114655
  AND e.StatusEnvio = 31
  AND EXISTS (
        SELECT 1
        FROM dbo.Email_Comunicado ec
        WHERE ec.X_Id_Message = e.X_Id_Message
          AND ec.Status = N'Sent'
  )
  AND EXISTS (
        SELECT 1
        FROM dbo.Notificacao_Resend_Item i
        WHERE i.BatchId = 560
          AND i.ItemId IN (55528059, 55527568)
          AND i.Status = N'Skipped'
          AND i.X_Id_Message = e.X_Id_Message
          AND i.dtVencimento = e.dtVencimento
  );

IF @@ROWCOUNT <> 2
BEGIN
    ROLLBACK TRAN;
    RAISERROR(N'Esperava 2 linhas em StatusEnvio 31.', 16, 1);
    RETURN;
END

UPDATE i
   SET i.FinalStatus = 11,
       i.StatusCurrent = 11,
       i.UpdatedAt = SYSUTCDATETIME()
FROM dbo.Notificacao_Resend_Item i
WHERE i.ItemId IN (55528059, 55527568)
  AND i.BatchId = 560
  AND i.Status = N'Skipped';

UPDATE s
   SET s.Processado = 6,
       s.Pendente = 0,
       s.Resend = 0,
       s.ContagemOk = 1,
       s.UpdatedAt = SYSUTCDATETIME()
FROM dbo.Notificacao_Arquivo_Status s
WHERE s.Arquivo_Id = 114655
  AND s.Pendente = 2
  AND s.Resend = 2
  AND s.Processado = 4;

IF @@ROWCOUNT <> 1
BEGIN
    ROLLBACK TRAN;
    RAISERROR(N'Snapshot do 114655 nao estava com pendente 2.', 16, 1);
    RETURN;
END

COMMIT TRAN;

SELECT s.Arquivo_Id, s.Pendente, s.Resend, s.Processado, s.Sucesso, s.Insucesso
FROM dbo.Notificacao_Arquivo_Status s
WHERE s.Arquivo_Id = 114655;

SELECT e.StatusEnvio, COUNT(*) AS qtd
FROM dbo.Emails e
WHERE e.Arquivo_id = 114655
GROUP BY e.StatusEnvio
ORDER BY e.StatusEnvio;
