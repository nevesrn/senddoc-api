-- Relatório: codigo | empresa | arq | envio | total
-- Todas as operadoras — notificação PF + PJ enviada no período (dtEnvio em Emails).
-- Legado: NT.*.TXT_EMAIL* (PF e *.PJ.*). API: NT_{cod}_*_EMAIL / *_PJ_EMAIL (sem _PME_).
-- Empresa = Cliente vinculado aos e-mails do lote (Email_Cliente.cliente_id).

DECLARE @DtFrom DATE = '2026-09-01';
DECLARE @DtTo   DATE = '2026-09-30';

SELECT
    c.Cliente_Id AS codigo,
    RTRIM(c.Cliente_NickName) AS empresa,
    ea.Arquivo_Id AS arq,
    RTRIM(ea.Arquivo_Nome) AS envio,
    COALESCE(NULLIF(s.Total, 0), ea.Arquivo_Quant) AS total
FROM (
    SELECT e.Arquivo_id, MIN(ec.cliente_id) AS cliente_id
    FROM dbo.Emails e WITH (NOLOCK)
    INNER JOIN dbo.Email_Cliente ec WITH (NOLOCK) ON ec.Id = e.Email_Cliente_Id
    WHERE e.dtEnvio >= @DtFrom
      AND e.dtEnvio < DATEADD(DAY, 1, @DtTo)
    GROUP BY e.Arquivo_id
) agg
INNER JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = agg.Arquivo_id
INNER JOIN dbo.Cliente c WITH (NOLOCK) ON c.Cliente_Id = agg.cliente_id
LEFT JOIN dbo.Notificacao_Arquivo_Status s WITH (NOLOCK) ON s.Arquivo_Id = ea.Arquivo_Id
WHERE
    ea.Arquivo_Nome LIKE N'NT.%TXT_EMAIL%'
    OR (
        ea.Arquivo_Nome LIKE N'NT[_]%' AND ea.Arquivo_Nome LIKE N'%EMAIL%'
        AND ea.Arquivo_Nome NOT LIKE N'%[_]PME[_]%'
    )
ORDER BY
    c.Cliente_Id,
    RTRIM(c.Cliente_NickName),
    ea.Arquivo_Id;

-- Opcional: total por empresa no período
/*
SELECT
    c.Cliente_Id AS codigo,
    RTRIM(c.Cliente_NickName) AS empresa,
    COUNT(*) AS qtd_arquivos,
    SUM(COALESCE(NULLIF(s.Total, 0), ea.Arquivo_Quant)) AS soma_total
FROM (...) mesmo FROM/WHERE acima ...
GROUP BY c.Cliente_Id, c.Cliente_NickName
ORDER BY c.Cliente_Id;
*/
