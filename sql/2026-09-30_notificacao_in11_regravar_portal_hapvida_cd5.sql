/*
    Reenviar incluiNotificacao na Hapvida para IN11 baixado no portal (cd_evento=5 via API Azure).

    Pre-requisitos:
    - SendDoc.Api Azure Running, NotificacaoIn11Hapvida:Enabled=true, CdEvento=5
    - HapvidaGrafica configurada no App Service
    - Validar com Hapvida se segundo POST para mesmo nu_notificacao e aceitavel

    NAO reenvia e-mail. Exclui StatusEnvio 12/13/14 (entregue/aberto).

    1) SELECT dry-run  2) descomente UPDATE  3) acompanhe Pending -> Sent no Azure Log
*/

DECLARE @cdEvento INT = 5;

SELECT h.Status, COUNT(*) AS qtd
  FROM dbo.Notificacao_In11_Hapvida_Evento h
  JOIN dbo.Emails e ON e.X_Id_Message = h.X_Id_Message
 WHERE h.Source IN (N'PortalIn11Download', N'PortalIn11')
   AND (e.StatusEnvio = 11 OR e.StatusEnvio BETWEEN 21 AND 29)
 GROUP BY h.Status;

SELECT COUNT(*) AS serao_pending
  FROM dbo.Notificacao_In11_Hapvida_Evento h
  JOIN dbo.Emails e ON e.X_Id_Message = h.X_Id_Message
 WHERE h.Source IN (N'PortalIn11Download', N'PortalIn11')
   AND (e.StatusEnvio = 11 OR e.StatusEnvio BETWEEN 21 AND 29);

/*
UPDATE h
   SET Status = N'Pending',
       CdEvento = @cdEvento,
       Attempts = 0,
       HttpStatus = NULL,
       ResponseText = N'Regravacao portal IN11 cd_evento=5 na Hapvida',
       SentAt = NULL
  FROM dbo.Notificacao_In11_Hapvida_Evento h
  JOIN dbo.Emails e ON e.X_Id_Message = h.X_Id_Message
 WHERE h.Source IN (N'PortalIn11Download', N'PortalIn11')
   AND (e.StatusEnvio = 11 OR e.StatusEnvio BETWEEN 21 AND 29);
*/

GO
