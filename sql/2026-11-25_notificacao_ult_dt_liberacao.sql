-- Portal /notificacoes coluna Ult: DtLiberacaoEnvio (fallback Aprovacao/Download) via Remessa portal.
-- Procedure: atualizar com 2026-08-13_fix_notificacao_processados_revert.sql (CREATE OR ALTER, sem o EXEC full no fim).
-- Este script: corrige snapshot existente + rebuild incremental.

SET NOCOUNT ON;

UPDATE s
   SET s.PrimeiroEnvio = v.DtInicio,
       s.UltimoEnvio   = v.DtInicio,
       s.UpdatedAt     = SYSUTCDATETIME()
FROM dbo.Notificacao_Arquivo_Status s
INNER JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = s.Arquivo_Id
INNER JOIN dbo.Notificacao_Remessa_Arquivo ara WITH (NOLOCK)
    ON ara.TipoSaida = N'Email'
   AND LTRIM(RTRIM(ara.NomeArquivo)) = LTRIM(RTRIM(ea.Arquivo_Nome))
INNER JOIN dbo.Notificacao_Remessa_Aprovacao rap WITH (NOLOCK) ON rap.Id = ara.RemessaId
CROSS APPLY (
    SELECT COALESCE(rap.DtLiberacaoEnvio, rap.DtAprovacao, rap.DtDownload) AS DtInicio
) v
WHERE v.DtInicio IS NOT NULL
  AND (
        s.PrimeiroEnvio IS NULL
     OR s.UltimoEnvio IS NULL
     OR s.PrimeiroEnvio <> v.DtInicio
     OR s.UltimoEnvio <> v.DtInicio
      );

PRINT 'Datas snapshot corrigidas: ' + CAST(@@ROWCOUNT AS varchar(20));

-- Rebuild incremental opcional (pesado): EXEC dbo.RebuildNotificacao_Arquivo_Status @FullRefresh = 0;

GO