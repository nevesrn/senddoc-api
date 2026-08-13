-- =============================================================================
-- CONTADOR UPLOAD + REENVIO + ENVIO REAL
-- Objetivo: cruzar quanto entrou na fila, quanto foi reenvio e quanto saiu no SendGrid.
--
-- Uso:
--   1) Ajuste @DateFrom / @DateTo (DateKey yyyyMMdd ou datas Emails.dtEnvio)
--   2) Rode bloco a bloco no SSMS ou inteiro
--
-- Limitacao atual:
--   Upload "novo" vs "reindex do mesmo FilePath" NAO fica auditado em tabela.
--   Proxy de upload real = linhas novas na fila (1 FilePath = 1 slot) + logs dos uploaders.
--   POSTs reais no SendGrid ≈ SUM(Attempts) na fila + Email_Reenvio.Sent.
-- =============================================================================

SET NOCOUNT ON;

DECLARE @DateFrom char(8) = '20260101';  -- DateKey fila (ajuste)
DECLARE @DateTo   char(8) = '20261231';
DECLARE @DtFrom   date     = '2026-01-01'; -- Emails.dtEnvio (ajuste)
DECLARE @DtTo     date     = '2026-12-31';

PRINT '=== 1) PAINEL GERAL — FILAS (upload/index) ===';

SELECT
    'Email_Envio' AS Tabela,
    ec.DateKey,
    ec.Status,
    COUNT(*)                    AS Linhas,
    COUNT(DISTINCT ec.FilePath) AS FilePaths,
    COUNT(DISTINCT ec.X_Id_Message) AS XIds,
    SUM(ISNULL(ec.Attempts, 0)) AS SomaAttempts,
    SUM(CASE WHEN ISNULL(ec.Attempts, 0) > 1 THEN 1 ELSE 0 END) AS LinhasComRetry
FROM dbo.Email_Envio ec WITH (NOLOCK)
WHERE ec.DateKey BETWEEN @DateFrom AND @DateTo
GROUP BY ec.DateKey, ec.Status

UNION ALL

SELECT
    'Email_Comunicado',
    ec.DateKey,
    ec.Status,
    COUNT(*),
    COUNT(DISTINCT ec.FilePath),
    COUNT(DISTINCT ec.X_Id_Message),
    SUM(ISNULL(ec.Attempts, 0)),
    SUM(CASE WHEN ISNULL(ec.Attempts, 0) > 1 THEN 1 ELSE 0 END)
FROM dbo.Email_Comunicado ec WITH (NOLOCK)
WHERE ec.DateKey BETWEEN @DateFrom AND @DateTo
GROUP BY ec.DateKey, ec.Status
ORDER BY Tabela, DateKey, Status;


PRINT '';
PRINT '=== 2) UPLOAD REAL (proxy) — 1ª fila por mensagem ===';
PRINT 'Boletos S/N: registros Emails vs fila Email_Envio Sent';

SELECT
    CASE WHEN LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) IN ('S','N') THEN LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) ELSE '?' END AS Canal,
    COUNT(*) AS Total_Emails_DB,
    SUM(CASE WHEN ee.Status = 'Sent' THEN 1 ELSE 0 END) AS Com_Fila_Sent,
    SUM(CASE WHEN ee.Status = 'Pending' THEN 1 ELSE 0 END) AS Com_Fila_Pending,
    SUM(CASE WHEN ee.Status = 'Error' THEN 1 ELSE 0 END) AS Com_Fila_Error,
    SUM(CASE WHEN ee.Id IS NULL THEN 1 ELSE 0 END) AS Sem_Fila,
    COUNT(*) - SUM(CASE WHEN ee.Status = 'Sent' THEN 1 ELSE 0 END) AS Gap_vs_Sent
FROM dbo.Emails e WITH (NOLOCK)
LEFT JOIN dbo.Email_Envio ee WITH (NOLOCK)
    ON ee.X_Id_Message = e.X_Id_Message
   AND ee.DateKey BETWEEN @DateFrom AND @DateTo
WHERE e.dtEnvio >= @DtFrom
  AND e.dtEnvio < DATEADD(day, 1, @DtTo)
  AND LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) IN ('S', 'N')
GROUP BY CASE WHEN LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) IN ('S','N') THEN LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) ELSE '?' END;


PRINT '';
PRINT 'Notificacoes/Comunicados C/N: registros Emails vs fila Email_Comunicado Sent';

SELECT
    CASE
        WHEN NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao' THEN 'N'
        WHEN LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N' THEN 'N'
        WHEN LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'C' THEN 'C'
        ELSE LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1)
    END AS Canal,
    COUNT(*) AS Total_Emails_DB,
    SUM(CASE WHEN ec.Status = 'Sent' THEN 1 ELSE 0 END) AS Com_Fila_Sent,
    SUM(CASE WHEN ec.Status = 'Pending' THEN 1 ELSE 0 END) AS Com_Fila_Pending,
    SUM(CASE WHEN ec.Status = 'Error' THEN 1 ELSE 0 END) AS Com_Fila_Error,
    SUM(CASE WHEN ec.Id IS NULL THEN 1 ELSE 0 END) AS Sem_Fila,
    SUM(CASE WHEN e.StatusEnvio = 31 THEN 1 ELSE 0 END) AS StatusEnvio_31_Resend,
    COUNT(*) - SUM(CASE WHEN ec.Status = 'Sent' THEN 1 ELSE 0 END) AS Gap_vs_Sent
FROM dbo.Emails e WITH (NOLOCK)
LEFT JOIN dbo.Email_Comunicado ec WITH (NOLOCK)
    ON ec.X_Id_Message = e.X_Id_Message
   AND ec.DateKey BETWEEN @DateFrom AND @DateTo
WHERE e.dtEnvio >= @DtFrom
  AND e.dtEnvio < DATEADD(day, 1, @DtTo)
  AND (
        NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
     OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) IN ('N', 'C')
  )
GROUP BY
    CASE
        WHEN NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao' THEN 'N'
        WHEN LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N' THEN 'N'
        WHEN LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'C' THEN 'C'
        ELSE LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1)
    END;


PRINT '';
PRINT '=== 3) REENVIOS RASTREADOS (explicitos) ===';

PRINT '3a) Boletos — Email_Reenvio por onda';
SELECT
    DateKey,
    Wave,
    Status,
    COUNT(*) AS Qtd,
    SUM(ISNULL(Attempts, 0)) AS SomaAttempts
FROM dbo.Email_Reenvio WITH (NOLOCK)
WHERE DateKey BETWEEN @DateFrom AND @DateTo
GROUP BY DateKey, Wave, Status
ORDER BY DateKey DESC, Wave, Status;

IF OBJECT_ID('dbo.Email_Reenvio_ResumoDiario', 'U') IS NOT NULL
BEGIN
    PRINT '3b) Boletos — resumo diario (SendDoc.ReenvioMaintenance)';
    SELECT *
    FROM dbo.Email_Reenvio_ResumoDiario WITH (NOLOCK)
    WHERE DateKey BETWEEN @DateFrom AND @DateTo
    ORDER BY DateKey DESC, TipoPessoa;
END

IF OBJECT_ID('dbo.Notificacao_Resend_Batch', 'U') IS NOT NULL
BEGIN
    PRINT '3c) Notificacoes — Notificacao_Resend_Item';
    SELECT
        i.Status,
        COUNT(*) AS Qtd,
        MIN(i.CreatedAt) AS Primeiro,
        MAX(i.UpdatedAt) AS Ultimo
    FROM dbo.Notificacao_Resend_Item i WITH (NOLOCK)
    JOIN dbo.Notificacao_Resend_Batch b WITH (NOLOCK) ON b.BatchId = i.BatchId
    WHERE b.FirstSentAt >= @DtFrom
      AND b.FirstSentAt < DATEADD(day, 1, @DtTo)
    GROUP BY i.Status
    ORDER BY i.Status;

    PRINT '3d) Notificacoes — reenvios efetivamente enfileirados (Queued)';
    SELECT
        b.Arquivo_Nome,
        COUNT(*) AS Reenviados,
        SUM(CASE WHEN i.FinalStatus IS NOT NULL THEN 1 ELSE 0 END) AS ComRetornoFinal
    FROM dbo.Notificacao_Resend_Item i WITH (NOLOCK)
    JOIN dbo.Notificacao_Resend_Batch b WITH (NOLOCK) ON b.BatchId = i.BatchId
    WHERE i.Status = 'Queued'
      AND b.FirstSentAt >= @DtFrom
      AND b.FirstSentAt < DATEADD(day, 1, @DtTo)
    GROUP BY b.Arquivo_Nome
    ORDER BY Reenviados DESC;
END

PRINT '3e) Emails.StatusEnvio = 31 (marcador resend notificacao)';
SELECT
    CAST(e.dtEnvio AS date) AS Dia,
    COUNT(*) AS Qtd_Status31
FROM dbo.Emails e WITH (NOLOCK)
WHERE e.StatusEnvio = 31
  AND e.dtEnvio >= @DtFrom
  AND e.dtEnvio < DATEADD(day, 1, @DtTo)
GROUP BY CAST(e.dtEnvio AS date)
ORDER BY Dia DESC;

IF OBJECT_ID('dbo.ComunicadoEspecial_Evento', 'U') IS NOT NULL
BEGIN
    PRINT '3f) Comunicados especiais — cadencia (sequence_advance = Email2/3 intencional)';
    SELECT
        CAST(CreatedAt AS date) AS Dia,
        EventType,
        COUNT(*) AS Qtd
    FROM dbo.ComunicadoEspecial_Evento WITH (NOLOCK)
    WHERE CreatedAt >= @DtFrom
      AND CreatedAt < DATEADD(day, 1, @DtTo)
      AND EventType IN ('sequence_advance', 'email_sent', 'queue_publish')
    GROUP BY CAST(CreatedAt AS date), EventType
    ORDER BY Dia DESC, EventType;
END


PRINT '';
PRINT '=== 4) ESTIMATIVA POSTs SENDGRID (passagens no worker) ===';
PRINT 'SomaAttempts ≈ vezes que SendGridEnvios pegou a linha (retry/duplicata se > Sent count)';

SELECT 'Email_Envio' AS Tabela,
       SUM(CASE WHEN Status = 'Sent' THEN 1 ELSE 0 END) AS Linhas_Sent,
       SUM(ISNULL(Attempts, 0)) AS SomaAttempts_Total,
       SUM(CASE WHEN Status = 'Sent' THEN ISNULL(Attempts, 0) ELSE 0 END) AS SomaAttempts_Sent,
       SUM(CASE WHEN ISNULL(Attempts, 0) > 1 THEN 1 ELSE 0 END) AS Linhas_Attempts_Maior_1
FROM dbo.Email_Envio WITH (NOLOCK)
WHERE DateKey BETWEEN @DateFrom AND @DateTo

UNION ALL

SELECT 'Email_Comunicado',
       SUM(CASE WHEN Status = 'Sent' THEN 1 ELSE 0 END),
       SUM(ISNULL(Attempts, 0)),
       SUM(CASE WHEN Status = 'Sent' THEN ISNULL(Attempts, 0) ELSE 0 END),
       SUM(CASE WHEN ISNULL(Attempts, 0) > 1 THEN 1 ELSE 0 END)
FROM dbo.Email_Comunicado WITH (NOLOCK)
WHERE DateKey BETWEEN @DateFrom AND @DateTo

UNION ALL

SELECT 'Email_Reenvio',
       SUM(CASE WHEN Status = 'Sent' THEN 1 ELSE 0 END),
       SUM(ISNULL(Attempts, 0)),
       SUM(CASE WHEN Status = 'Sent' THEN ISNULL(Attempts, 0) ELSE 0 END),
       SUM(CASE WHEN ISNULL(Attempts, 0) > 1 THEN 1 ELSE 0 END)
FROM dbo.Email_Reenvio WITH (NOLOCK)
WHERE DateKey BETWEEN @DateFrom AND @DateTo;


PRINT '';
PRINT '=== 5) FORMULA RESUMO (periodo) ===';

;WITH Upload AS (
    SELECT COUNT(*) AS Boletos_Fila_Sent
    FROM dbo.Email_Envio WITH (NOLOCK)
    WHERE DateKey BETWEEN @DateFrom AND @DateTo AND Status = 'Sent'
),
Comunicado AS (
    SELECT COUNT(*) AS Comunicados_Fila_Sent
    FROM dbo.Email_Comunicado WITH (NOLOCK)
    WHERE DateKey BETWEEN @DateFrom AND @DateTo AND Status = 'Sent'
),
ReenvioBoleto AS (
    SELECT COUNT(*) AS Reenvio_Boleto_Sent
    FROM dbo.Email_Reenvio WITH (NOLOCK)
    WHERE DateKey BETWEEN @DateFrom AND @DateTo AND Status = 'Sent'
),
ReenvioNotif AS (
    SELECT COUNT(*) AS Reenvio_Notif_Queued
    FROM dbo.Notificacao_Resend_Item i WITH (NOLOCK)
    JOIN dbo.Notificacao_Resend_Batch b WITH (NOLOCK) ON b.BatchId = i.BatchId
    WHERE i.Status = 'Queued'
      AND b.FirstSentAt >= @DtFrom AND b.FirstSentAt < DATEADD(day, 1, @DtTo)
),
EmailsDb AS (
    SELECT COUNT(*) AS Total_Emails_DB
    FROM dbo.Emails WITH (NOLOCK)
    WHERE dtEnvio >= @DtFrom AND dtEnvio < DATEADD(day, 1, @DtTo)
),
Attempts AS (
    SELECT
        (SELECT SUM(ISNULL(Attempts,0)) FROM dbo.Email_Envio WITH (NOLOCK) WHERE DateKey BETWEEN @DateFrom AND @DateTo) +
        (SELECT SUM(ISNULL(Attempts,0)) FROM dbo.Email_Comunicado WITH (NOLOCK) WHERE DateKey BETWEEN @DateFrom AND @DateTo) +
        (SELECT SUM(ISNULL(Attempts,0)) FROM dbo.Email_Reenvio WITH (NOLOCK) WHERE DateKey BETWEEN @DateFrom AND @DateTo)
        AS SomaAttempts_Todas_Filas
)
SELECT
    e.Total_Emails_DB,
    u.Boletos_Fila_Sent,
    c.Comunicados_Fila_Sent,
    r.Reenvio_Boleto_Sent,
    rn.Reenvio_Notif_Queued,
    u.Boletos_Fila_Sent + c.Comunicados_Fila_Sent AS Primeiro_Envio_Fila_Sent,
    u.Boletos_Fila_Sent + c.Comunicados_Fila_Sent + r.Reenvio_Boleto_Sent + rn.Reenvio_Notif_Queued AS Envios_Incluindo_Reenvios_Rastreados,
    a.SomaAttempts_Todas_Filas AS Estimativa_POSTs_Worker,
    a.SomaAttempts_Todas_Filas - (u.Boletos_Fila_Sent + c.Comunicados_Fila_Sent) AS Excesso_Attempts_vs_Sent,
    e.Total_Emails_DB - (u.Boletos_Fila_Sent + c.Comunicados_Fila_Sent) AS Gap_EmailsDB_vs_FilaSent
FROM EmailsDb e
CROSS JOIN Upload u
CROSS JOIN Comunicado c
CROSS JOIN ReenvioBoleto r
CROSS JOIN ReenvioNotif rn
CROSS JOIN Attempts a;


PRINT '';
PRINT '=== 6) ALERTAS — possivel duplicata / falha ===';

PRINT '6a) Mesmo X_Id_Message com mais de 1 linha na fila';
SELECT TOP 100
    X_Id_Message,
    COUNT(*) AS Linhas,
    STRING_AGG(Status, ', ') AS Statuses,
    SUM(ISNULL(Attempts, 0)) AS SomaAttempts
FROM dbo.Email_Comunicado WITH (NOLOCK)
WHERE X_Id_Message IS NOT NULL
  AND DateKey BETWEEN @DateFrom AND @DateTo
GROUP BY X_Id_Message
HAVING COUNT(*) > 1
ORDER BY Linhas DESC;

PRINT '6b) Pending com irmao ja Sent (mesmo X_Id)';
SELECT COUNT(*) AS Qtd_Pending_Com_Sent_Irmao
FROM dbo.Email_Comunicado ec WITH (NOLOCK)
WHERE ec.Status = 'Pending'
  AND ec.DateKey BETWEEN @DateFrom AND @DateTo
  AND EXISTS (
      SELECT 1
      FROM dbo.Email_Comunicado ec2 WITH (NOLOCK)
      WHERE ec2.X_Id_Message = ec.X_Id_Message
        AND ec2.Status = 'Sent'
        AND ec2.Id <> ec.Id
  );

PRINT '6c) Sent com Attempts > 1 (indicio retry/duplicata no worker)';
SELECT
    COUNT(*) AS Linhas_Sent_Com_Retry,
    SUM(Attempts - 1) AS POSTs_Extras_Estimados
FROM dbo.Email_Comunicado WITH (NOLOCK)
WHERE Status = 'Sent'
  AND ISNULL(Attempts, 0) > 1
  AND DateKey BETWEEN @DateFrom AND @DateTo;


PRINT '';
PRINT '=== 7) HISTORICO (se arquivado) ===';
IF OBJECT_ID('dbo.Email_Envio_Historico', 'U') IS NOT NULL
    SELECT 'Email_Envio_Historico' AS Tabela, Status, COUNT(*) AS Qtd
    FROM dbo.Email_Envio_Historico WITH (NOLOCK)
    GROUP BY Status;

IF OBJECT_ID('dbo.Email_Reenvio_Historico', 'U') IS NOT NULL
    SELECT 'Email_Reenvio_Historico' AS Tabela, Status, COUNT(*) AS Qtd
    FROM dbo.Email_Reenvio_Historico WITH (NOLOCK)
    GROUP BY Status;

PRINT '';
PRINT 'FIM. Logs de upload real (novosNoDB): SendDocUpload / HapvidaNotificacaoConsole service.out.log';
