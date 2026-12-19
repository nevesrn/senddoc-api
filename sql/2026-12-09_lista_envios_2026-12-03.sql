-- Lista envios notificacao — PrimeiroEnvio 03/12/2026 (portal / Notificacao_Arquivo_Status)
SET NOCOUNT ON;

DECLARE @D date = '2026-12-03';

SELECT
    s.Arquivo_Id,
    LTRIM(RTRIM(s.Arquivo_Nome)) AS Arquivo_Nome,
    s.Total,
    s.Sucesso,
    s.Insucesso,
    s.Processado,
    s.Pendente,
    s.ResendStatus,
    s.PrimeiroEnvio,
    b.BatchId,
    b.Status AS BatchStatus,
    b.In11FilePath
FROM dbo.Notificacao_Arquivo_Status s WITH (NOLOCK)
OUTER APPLY (
    SELECT TOP 1 rb.BatchId, rb.Status, rb.In11FilePath
    FROM dbo.Notificacao_Resend_Batch rb WITH (NOLOCK)
    WHERE rb.Arquivo_Id = s.Arquivo_Id
    ORDER BY rb.BatchId DESC
) b
WHERE CONVERT(date, s.PrimeiroEnvio) = @D
ORDER BY s.Arquivo_Nome;