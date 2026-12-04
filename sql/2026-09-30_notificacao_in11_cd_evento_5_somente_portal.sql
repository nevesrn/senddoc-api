/*
    Desfaz UPDATE em massa (50k) e deixa CdEvento=5 SOMENTE no IN11 baixado no portal.

    Nao reenvia e-mail nem chama a API Hapvida de novo — so coluna CdEvento na fila local.

    Ordem: SELECT (dry-run) -> UPDATE -> SELECT (conferencia).
*/

-- Dry-run
SELECT Source, CdEvento, COUNT(*) AS qtd
  FROM dbo.Notificacao_In11_Hapvida_Evento
 GROUP BY Source, CdEvento
 ORDER BY Source, CdEvento;

SELECT COUNT(*) AS portal_cd5_alvo
  FROM dbo.Notificacao_In11_Hapvida_Evento
 WHERE Source IN (N'PortalIn11Download', N'PortalIn11');

SELECT COUNT(*) AS backfill_csv_reverter_para_6
  FROM dbo.Notificacao_In11_Hapvida_Evento
 WHERE Source = N'BackfillCsv'
   AND CdEvento <> 6;

GO

BEGIN TRANSACTION;

UPDATE dbo.Notificacao_In11_Hapvida_Evento
   SET CdEvento = 6
 WHERE Source = N'BackfillCsv';

UPDATE dbo.Notificacao_In11_Hapvida_Evento
   SET CdEvento = 5
 WHERE Source IN (N'PortalIn11Download', N'PortalIn11');

-- Conferencia antes do COMMIT
IF (SELECT COUNT(*) FROM dbo.Notificacao_In11_Hapvida_Evento
     WHERE Source IN (N'PortalIn11Download', N'PortalIn11') AND CdEvento <> 5) > 0
BEGIN
    ROLLBACK TRANSACTION;
    RAISERROR(N'Portal: nem todas as linhas ficaram CdEvento=5.', 16, 1);
    RETURN;
END;

IF (SELECT COUNT(*) FROM dbo.Notificacao_In11_Hapvida_Evento
     WHERE Source = N'BackfillCsv' AND CdEvento <> 6) > 0
BEGIN
    ROLLBACK TRANSACTION;
    RAISERROR(N'BackfillCsv: nem todas as linhas ficaram CdEvento=6.', 16, 1);
    RETURN;
END;

COMMIT TRANSACTION;
GO

SELECT Source, CdEvento, Status, COUNT(*) AS qtd
  FROM dbo.Notificacao_In11_Hapvida_Evento
 GROUP BY Source, CdEvento, Status
 ORDER BY Source, CdEvento, Status;

GO
