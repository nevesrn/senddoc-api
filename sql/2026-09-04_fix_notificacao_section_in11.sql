-- Corrige fila do portal /notificacoes:
--   Processando (topo)  = IN11Ready jul/2026+ aguardando download
--   Processados (abaixo) = todo o historico incl. IN11 baixado e pre-julho
--
-- Rodar no banco senddoc (PortalEnvios). Idempotente.

SET NOCOUNT ON;

DECLARE @Cutoff datetime2(3) = '20260701';

-- IN11 liberado antigo (antes jul/2026) -> Processados / Baixados
UPDATE s
   SET s.IsProcessed = 1,
       s.FrozenAt    = COALESCE(s.FrozenAt, SYSUTCDATETIME()),
       s.UpdatedAt   = SYSUTCDATETIME()
FROM dbo.Notificacao_Arquivo_Status s
WHERE s.IsProcessed = 0
  AND s.ResendStatus = N'In11Ready'
  AND COALESCE(s.In11ReadyAt, s.UltimoEnvio, s.PrimeiroEnvio) < @Cutoff;

-- Demais pendentes antigos (nao IN11Ready) -> Processados / Baixados
UPDATE s
   SET s.IsProcessed = 1,
       s.FrozenAt    = COALESCE(s.FrozenAt, SYSUTCDATETIME()),
       s.UpdatedAt   = SYSUTCDATETIME()
FROM dbo.Notificacao_Arquivo_Status s
WHERE s.IsProcessed = 0
  AND ISNULL(s.ResendStatus, N'') <> N'In11Ready'
  AND COALESCE(s.UltimoEnvio, s.PrimeiroEnvio) < @Cutoff;

SELECT
    SUM(CASE WHEN s.IsProcessed = 0 AND s.ResendStatus = N'In11Ready'
              AND COALESCE(s.In11ReadyAt, s.UltimoEnvio, s.PrimeiroEnvio) >= @Cutoff
         THEN 1 ELSE 0 END) AS In11Pending_Top,
    SUM(CASE WHEN s.IsProcessed = 1 OR ISNULL(s.ResendStatus, N'') <> N'In11Ready'
              OR COALESCE(s.In11ReadyAt, s.UltimoEnvio, s.PrimeiroEnvio) < @Cutoff
         THEN 1 ELSE 0 END) AS Processados_Bottom
FROM dbo.Notificacao_Arquivo_Status s WITH (NOLOCK);

GO
