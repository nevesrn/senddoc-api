-- Diagnostico: diferenca entre Total e (Sucesso+Insucesso+Processado)
-- Diferenca negativa = registros fora desses buckets (geralmente StatusEnvio=0)

SET NOCOUNT ON;

DECLARE @Arquivos TABLE (Nome nvarchar(260) NOT NULL);
INSERT INTO @Arquivos (Nome) VALUES
 (N'NT16062026151033.TXT_EMAIL.TXT'),
 (N'NT.ND.16062026151420.TXT_EMAIL.TXT'),
 (N'NT12062026104023.TXT_EMAIL.TXT'),
 (N'NT.CC.12062026104712.TXT_EMAIL.TXT'),
 (N'NT03062026130334.TXT_EMAIL.TXT'),
 (N'NT09062026151018.TXT_EMAIL.TXT'),
 (N'NT.ND.14052026174821.TXT_EMAIL.TXT');

;WITH Base AS (
    SELECT
        ea.Arquivo_Id,
        LTRIM(RTRIM(ea.Arquivo_Nome)) AS Arquivo_Nome,
        ea.Arquivo_Quant,
        COUNT(*) AS TotalEmails,
        SUM(CASE WHEN e.StatusEnvio IN (12,13,14) THEN 1 ELSE 0 END) AS Sucesso,
        SUM(CASE WHEN e.StatusEnvio BETWEEN 21 AND 29 THEN 1 ELSE 0 END) AS Insucesso,
        SUM(CASE WHEN e.StatusEnvio = 11 THEN 1 ELSE 0 END) AS Processado,
        SUM(CASE WHEN e.StatusEnvio = 0 THEN 1 ELSE 0 END) AS Status0,
        SUM(CASE WHEN e.StatusEnvio = 31 THEN 1 ELSE 0 END) AS Resend31,
        SUM(CASE WHEN e.StatusEnvio NOT IN (0,11,12,13,14) AND e.StatusEnvio NOT BETWEEN 21 AND 29 AND e.StatusEnvio <> 31 THEN 1 ELSE 0 END) AS Outros
    FROM dbo.Email_Arquivo ea WITH (NOLOCK)
    JOIN dbo.Emails e WITH (NOLOCK) ON e.Arquivo_id = ea.Arquivo_Id
    JOIN @Arquivos a ON a.Nome = LTRIM(RTRIM(ea.Arquivo_Nome))
    WHERE (
            NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
         OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'
    )
    GROUP BY ea.Arquivo_Id, ea.Arquivo_Nome, ea.Arquivo_Quant
)
SELECT
    Arquivo_Id,
    Arquivo_Nome,
    Arquivo_Quant,
    TotalEmails,
    Sucesso,
    Insucesso,
    Processado,
    Status0,
    Resend31,
    Outros,
    (Sucesso + Insucesso + Processado) AS SomaContada,
    (Sucesso + Insucesso + Processado) - TotalEmails AS Diferenca
FROM Base
ORDER BY Arquivo_Nome;

-- Fila Email_Comunicado para StatusEnvio=0
SELECT
    LTRIM(RTRIM(ea.Arquivo_Nome)) AS Arquivo_Nome,
    COALESCE(ec.Status, '(sem fila)') AS FilaStatus,
    COUNT(*) AS Qtd
FROM dbo.Emails e WITH (NOLOCK)
JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
JOIN @Arquivos a ON a.Nome = LTRIM(RTRIM(ea.Arquivo_Nome))
LEFT JOIN dbo.Email_Comunicado ec WITH (NOLOCK) ON ec.X_Id_Message = e.X_Id_Message
WHERE e.StatusEnvio = 0
  AND (
        NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
     OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'
  )
GROUP BY ea.Arquivo_Nome, COALESCE(ec.Status, '(sem fila)')
ORDER BY ea.Arquivo_Nome, Qtd DESC;

-- Lote reenvio / IN11
SELECT
    LTRIM(RTRIM(ea.Arquivo_Nome)) AS Arquivo_Nome,
    b.BatchId,
    b.Status AS ResendStatus,
    b.FirstSentAt,
    b.EligibleAt,
    b.ResendCompletedAt,
    b.In11EligibleAt,
    b.In11ReadyAt,
    b.In11FilePath,
    (SELECT COUNT(*) FROM dbo.Notificacao_Resend_Item i WITH (NOLOCK) WHERE i.BatchId = b.BatchId AND i.Status = 'Queued') AS QueuedItems,
    (SELECT COUNT(*) FROM dbo.Notificacao_Resend_Item i WITH (NOLOCK) WHERE i.BatchId = b.BatchId AND i.Status = 'Queued' AND (i.FinalStatus IS NULL OR i.FinalStatus IN (11,31))) AS QueuedBloqueandoIn11
FROM dbo.Email_Arquivo ea WITH (NOLOCK)
JOIN @Arquivos a ON a.Nome = LTRIM(RTRIM(ea.Arquivo_Nome))
LEFT JOIN dbo.Notificacao_Resend_Batch b WITH (NOLOCK) ON b.Arquivo_Id = ea.Arquivo_Id
ORDER BY ea.Arquivo_Nome, b.BatchId DESC;
