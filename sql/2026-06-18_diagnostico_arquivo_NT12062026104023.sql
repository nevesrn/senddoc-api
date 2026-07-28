-- ============================================================================
-- Diagnostico: arquivo de notificacao NT12062026104023.TXT_EMAIL.TXT
-- Banco: senddoc | Somente leitura
--
-- Uso:
--   USE senddoc;
--   -- Ajuste @ArquivoNome se necessario
--   Execute secoes abaixo ou o script inteiro
-- ============================================================================

USE senddoc;
GO

SET NOCOUNT ON;

DECLARE @ArquivoNome nvarchar(260) = N'NT12062026104023.TXT_EMAIL.TXT';
DECLARE @ArquivoId int;

SELECT TOP 1
    @ArquivoId = ea.Arquivo_Id
FROM dbo.Email_Arquivo ea WITH (NOLOCK)
WHERE ea.Arquivo_Nome LIKE N'%NT12062026104023%'
ORDER BY ea.Arquivo_Id DESC;

IF @ArquivoId IS NULL
BEGIN
    RAISERROR(N'Arquivo nao encontrado em Email_Arquivo. Verifique o nome.', 16, 1);
    RETURN;
END;

PRINT '================================================================';
PRINT 'Arquivo_Id = ' + CAST(@ArquivoId AS varchar(20));
PRINT 'Nome       = ' + @ArquivoNome;
PRINT '================================================================';

-- 1) Resumo geral (mesma logica da tela Notificacoes)
SELECT
    ea.Arquivo_Id,
    LTRIM(RTRIM(ea.Arquivo_Nome)) AS Arquivo_Nome,
    ea.Arquivo_Quant AS QtdEsperadaArquivo,
    COUNT(*) AS TotalEmails,
    SUM(CASE WHEN e.StatusEnvio IN (12, 13, 14) THEN 1 ELSE 0 END) AS Sucesso_EntregueAbertoClique,
    SUM(CASE WHEN e.StatusEnvio = 11 THEN 1 ELSE 0 END) AS Processado,
    SUM(CASE WHEN e.StatusEnvio BETWEEN 21 AND 29 THEN 1 ELSE 0 END) AS Insucesso,
    SUM(CASE WHEN e.StatusEnvio = 0 THEN 1 ELSE 0 END) AS Aguardando_Standby,
    SUM(CASE WHEN e.StatusEnvio = 31 THEN 1 ELSE 0 END) AS Reenvio,
    SUM(CASE WHEN e.StatusEnvio = 12 THEN 1 ELSE 0 END) AS Entregue,
    SUM(CASE WHEN e.StatusEnvio = 14 THEN 1 ELSE 0 END) AS Aberto,
    SUM(CASE WHEN e.StatusEnvio = 13 THEN 1 ELSE 0 END) AS Clique,
    SUM(CASE WHEN e.StatusEnvio = 21 THEN 1 ELSE 0 END) AS Bounce,
    SUM(CASE WHEN e.StatusEnvio = 22 THEN 1 ELSE 0 END) AS Adiado,
    SUM(CASE WHEN e.StatusEnvio = 23 THEN 1 ELSE 0 END) AS Descartado,
    MIN(e.dtEnvio) AS PrimeiroEnvio,
    MAX(e.dtEnvio) AS UltimoEnvio
FROM dbo.Emails e WITH (NOLOCK)
JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
WHERE e.Arquivo_id = @ArquivoId
  AND (
        NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
     OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'
  )
GROUP BY ea.Arquivo_Id, ea.Arquivo_Nome, ea.Arquivo_Quant;

-- 2) Detalhe por codigo de status
SELECT
    e.StatusEnvio,
    es.nome AS StatusNome,
    COUNT(*) AS Qtd
FROM dbo.Emails e WITH (NOLOCK)
LEFT JOIN dbo.Email_Status es WITH (NOLOCK) ON es.status = e.StatusEnvio
WHERE e.Arquivo_id = @ArquivoId
  AND (
        NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
     OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'
  )
GROUP BY e.StatusEnvio, es.nome
ORDER BY COUNT(*) DESC;

-- 3) Fila Email_Comunicado (envio SendGrid) para notificacoes deste arquivo
SELECT
    ec.Status AS FilaStatus,
    COUNT(*) AS Qtd
FROM dbo.Emails e WITH (NOLOCK)
JOIN dbo.Email_Comunicado ec WITH (NOLOCK)
  ON ec.X_Id_Message = e.X_Id_Message
WHERE e.Arquivo_id = @ArquivoId
  AND (
        NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
     OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'
  )
GROUP BY ec.Status
ORDER BY COUNT(*) DESC;

-- 4) Emails SEM registro na fila (nunca indexados para envio)
SELECT COUNT(*) AS EmailsSemFila
FROM dbo.Emails e WITH (NOLOCK)
WHERE e.Arquivo_id = @ArquivoId
  AND (
        NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
     OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'
  )
  AND NOT EXISTS (
      SELECT 1
      FROM dbo.Email_Comunicado ec WITH (NOLOCK)
      WHERE ec.X_Id_Message = e.X_Id_Message
  );

-- 5) Lote de reenvio / IN11
SELECT TOP 5
    b.BatchId,
    b.Status AS ResendStatus,
    b.FirstSentAt,
    b.EligibleAt,
    b.ResendCompletedAt,
    b.In11ReadyAt,
    b.LastError
FROM dbo.Notificacao_Resend_Batch b WITH (NOLOCK)
WHERE b.Arquivo_Id = @ArquivoId
ORDER BY b.BatchId DESC;

-- 6) Amostra: ainda aguardando (StatusEnvio = 0)
SELECT TOP 20
    e.X_Id_Message,
    e.StatusEnvio,
    ec.Status AS FilaStatus,
    ec.LastError AS FilaErro,
    ec.Attempts AS FilaTentativas,
    ec.SentAt AS FilaSentAt
FROM dbo.Emails e WITH (NOLOCK)
LEFT JOIN dbo.Email_Comunicado ec WITH (NOLOCK) ON ec.X_Id_Message = e.X_Id_Message
WHERE e.Arquivo_id = @ArquivoId
  AND e.StatusEnvio = 0
ORDER BY e.X_Id_Message;

-- 7) Amostra: insucesso (bounce, adiado, descartado...)
SELECT TOP 20
    e.X_Id_Message,
    e.StatusEnvio,
    es.nome AS StatusNome,
    ec.Status AS FilaStatus,
    ec.LastError AS FilaErro
FROM dbo.Emails e WITH (NOLOCK)
LEFT JOIN dbo.Email_Status es WITH (NOLOCK) ON es.status = e.StatusEnvio
LEFT JOIN dbo.Email_Comunicado ec WITH (NOLOCK) ON ec.X_Id_Message = e.X_Id_Message
WHERE e.Arquivo_id = @ArquivoId
  AND e.StatusEnvio BETWEEN 21 AND 29
ORDER BY e.StatusEnvio, e.X_Id_Message;

-- 8) Fila Pending/Error (candidatos a completar envio)
SELECT TOP 20
    ec.Id,
    ec.Status,
    ec.X_Id_Message,
    ec.FilePath,
    ec.Attempts,
    ec.LastError,
    ec.SentAt
FROM dbo.Email_Comunicado ec WITH (NOLOCK)
WHERE ec.X_Id_Message IN (
    SELECT e.X_Id_Message
    FROM dbo.Emails e WITH (NOLOCK)
    WHERE e.Arquivo_id = @ArquivoId
)
  AND ec.Status IN ('Pending', 'Error')
ORDER BY ec.Id;

PRINT '';
PRINT 'Interpretacao rapida:';
PRINT '  Sucesso (portal) = StatusEnvio 12, 13 ou 14';
PRINT '  Aguardando (0)     = ainda nao teve evento / nao enviado';
PRINT '  Processado (11)    = SendGrid processou, aguardando entrega';
PRINT '  Insucesso (21-29)  = bounce, adiado, descartado, spam, etc.';
PRINT '  Fila Pending       = JSON no blob mas SendGridEnvios ainda nao enviou';
PRINT '  Fila Error         = falha no disparo SendGrid — ver LastError';
PRINT '  Reenvio            = NotificacaoResendWorker apos 24h (insucessos elegiveis)';
