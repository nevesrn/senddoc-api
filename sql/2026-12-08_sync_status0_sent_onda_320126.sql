-- Onda 07/12/2026 (remessas 320126-320143): Email_Comunicado=Sent, StatusEnvio=0.
-- Aplicado em 2026-12-08 via reconciliacao + RebuildNotificacao_Arquivo_Status incremental.

SET NOCOUNT ON;

UPDATE e
   SET e.StatusEnvio = 11
FROM dbo.Emails e
JOIN dbo.Email_Comunicado ec ON ec.X_Id_Message = e.X_Id_Message
JOIN dbo.Notificacao_Arquivo_Status s ON s.Arquivo_Id = e.Arquivo_id
WHERE s.IsProcessed = 0
  AND e.StatusEnvio = 0
  AND ec.Status = 'Sent'
  AND (
        NULLIF(LTRIM(RTRIM(e.Produto)), N'') = N'Notificacao'
     OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = N'N'
  );

PRINT 'Atualizados: ' + CAST(@@ROWCOUNT AS varchar(20));

EXEC dbo.RebuildNotificacao_Arquivo_Status @DtInicio = '2026-04-29', @FullRefresh = 0;