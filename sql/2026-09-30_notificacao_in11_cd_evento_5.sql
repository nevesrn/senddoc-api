/*
    Default CdEvento=5 para novos inserts (comentario ClSFormat: 5 = carta).
    Linhas Sent com 6 nao sao "erradas" — incluiNotificacao ja foi aceito na Hapvida.

    Se rodou UPDATE em massa 6->5 em Sent, opcional restaurar auditoria (comentado abaixo).
*/

-- Nao usar UPDATE em massa em todas as linhas. Somente portal:
-- 2026-09-30_notificacao_in11_cd_evento_5_somente_portal.sql
GO

/*
UPDATE dbo.Notificacao_In11_Hapvida_Evento
   SET CdEvento = 6
 WHERE Status = N'Sent'
   AND SentAt IS NOT NULL;
GO
*/

IF EXISTS (
    SELECT 1
      FROM sys.default_constraints
     WHERE parent_object_id = OBJECT_ID(N'dbo.Notificacao_In11_Hapvida_Evento')
       AND name = N'DF_Notif_In11_Hap_Ev_Cd')
BEGIN
    ALTER TABLE dbo.Notificacao_In11_Hapvida_Evento
        DROP CONSTRAINT DF_Notif_In11_Hap_Ev_Cd;
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.default_constraints
     WHERE parent_object_id = OBJECT_ID(N'dbo.Notificacao_In11_Hapvida_Evento')
       AND name = N'DF_Notif_In11_Hap_Ev_Cd')
BEGIN
    ALTER TABLE dbo.Notificacao_In11_Hapvida_Evento
        ADD CONSTRAINT DF_Notif_In11_Hap_Ev_Cd DEFAULT (5) FOR CdEvento;
END
GO

-- Backfill quem nunca foi gravado: 2026-09-30_notificacao_in11_gravar_carta_hapvida.sql
