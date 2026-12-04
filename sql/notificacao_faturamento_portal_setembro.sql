-- Faturamento notificacao — mesma base do portal /notificacoes (Notificacao_Arquivo_Status.Total).
-- Setembro/2026: lotes com envio no periodo (UltimoEnvio; alinhado ao filtro operacional do portal).
-- Codigo operadora: 1 Hapvida (NT.HP / NT_1..7,12), 8 CCG, 9 Clinipam, 10 NDI-MG, 14 NDI-SP.

DECLARE @DtFrom DATE = '2026-09-01';
DECLARE @DtTo   DATE = '2026-09-30';

;WITH Base AS (
    SELECT
        s.Arquivo_Id,
        RTRIM(s.Arquivo_Nome) AS envio,
        s.Total AS total,
        s.UltimoEnvio,
        s.PrimeiroEnvio
    FROM dbo.Notificacao_Arquivo_Status s WITH (NOLOCK)
    WHERE s.UltimoEnvio >= @DtFrom
      AND s.UltimoEnvio < DATEADD(DAY, 1, @DtTo)
),
Parsed AS (
    SELECT
        b.*,
        CASE
            WHEN b.envio LIKE N'NT[_]%'
                 AND CHARINDEX(N'_', b.envio, 4) > 0
            THEN TRY_CAST(
                SUBSTRING(
                    b.envio,
                    4,
                    CHARINDEX(N'_', b.envio, 4) - 4
                ) AS INT)
            WHEN b.envio LIKE N'NT.CC.%' OR b.envio LIKE N'NT.CC[_]%' THEN 8
            WHEN b.envio LIKE N'NT.CP.%' OR b.envio LIKE N'NT.CP[_]%' THEN 9
            WHEN b.envio LIKE N'NT.MG.%' OR b.envio LIKE N'NT.ND.%'
              OR b.envio LIKE N'NT.MG[_]%' OR b.envio LIKE N'NT.ND[_]%' THEN 10
            WHEN b.envio LIKE N'NT.SP.%' OR b.envio LIKE N'NT.SP[_]%' THEN 14
            WHEN b.envio LIKE N'NT.HP.%' OR b.envio LIKE N'NT.HP[_]%' THEN 1
            ELSE NULL
        END AS codigo,
        CASE
            WHEN b.envio LIKE N'NT[_]%'
                 AND CHARINDEX(N'_', b.envio, 4) > 0
            THEN TRY_CAST(
                SUBSTRING(
                    b.envio,
                    CHARINDEX(N'_', b.envio, 4) + 1,
                    CHARINDEX(
                        N'_',
                        b.envio,
                        CHARINDEX(N'_', b.envio, 4) + 1
                    ) - CHARINDEX(N'_', b.envio, 4) - 1
                ) AS INT)
            ELSE b.Arquivo_Id
        END AS numero
    FROM Base b
)
SELECT
    p.codigo,
    CASE p.codigo
        WHEN 1  THEN N'HAPVIDA'
        WHEN 8  THEN N'CCG'
        WHEN 9  THEN N'CLINIPAM'
        WHEN 10 THEN N'NDI-MG'
        WHEN 14 THEN N'NDI-SP'
        ELSE N'?'
    END AS empresa,
    p.numero,
    p.envio,
    p.total,
    p.Arquivo_Id AS arq,
    p.UltimoEnvio
FROM Parsed p
WHERE p.codigo IN (1, 8, 9, 10, 14)
ORDER BY
    p.codigo,
    p.numero,
    p.envio;

-- Resumo por operadora
/*
SELECT codigo, empresa, COUNT(*) AS qtd_arquivos, SUM(total) AS soma_total
FROM ( ... mesmo SELECT acima sem arq/UltimoEnvio ... ) x
GROUP BY codigo, empresa
ORDER BY codigo;
*/
