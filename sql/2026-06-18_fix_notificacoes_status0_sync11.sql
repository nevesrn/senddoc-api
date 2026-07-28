-- ============================================================================
-- Notificacoes: corrigir diferenca (StatusEnvio=0 mas ja enviado)
--
-- CAUSA: SendGrid enviou (Email_Comunicado=Sent) mas webhook nao atualizou
--        StatusEnvio em dbo.Emails (ficou 0 = Aguardando).
--        A planilha conta Sucesso+Insucesso+Processado; Status 0 fica de fora.
--
-- NAO usar Pending em Email_Comunicado quando Status=Sent (reenviaria duplicado).
-- CORRECAO: marcar StatusEnvio=11 (processado) quando fila ja esta Sent.
-- ============================================================================

SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;

DECLARE @DryRun bit = 0;  -- 1 = preview | 0 = aplica

DECLARE @Arquivos TABLE (Arquivo_Id int NOT NULL PRIMARY KEY, Nome nvarchar(260) NOT NULL);
INSERT INTO @Arquivos (Arquivo_Id, Nome)
SELECT ea.Arquivo_Id, LTRIM(RTRIM(ea.Arquivo_Nome))
FROM dbo.Email_Arquivo ea WITH (NOLOCK)
WHERE LTRIM(RTRIM(ea.Arquivo_Nome)) IN (
    N'NT12062026104023.TXT_EMAIL.TXT',
    N'NT.CC.12062026104712.TXT_EMAIL.TXT',
    N'NT03062026130334.TXT_EMAIL.TXT',
    N'NT09062026151018.TXT_EMAIL.TXT'
);

PRINT '=== PREVIEW: StatusEnvio 0 -> 11 (fila Sent) ===';
SELECT
    a.Nome AS Arquivo_Nome,
    COUNT(*) AS QtdCorrigir
FROM dbo.Emails e WITH (NOLOCK)
JOIN @Arquivos a ON a.Arquivo_Id = e.Arquivo_id
JOIN dbo.Email_Comunicado ec WITH (NOLOCK) ON ec.X_Id_Message = e.X_Id_Message
WHERE e.StatusEnvio = 0
  AND ec.Status = 'Sent'
  AND (
        NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
     OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'
  )
GROUP BY a.Nome
ORDER BY a.Nome;

IF @DryRun = 0
BEGIN
    UPDATE e
       SET e.StatusEnvio = 11
    FROM dbo.Emails e
    JOIN @Arquivos a ON a.Arquivo_Id = e.Arquivo_id
    JOIN dbo.Email_Comunicado ec WITH (NOLOCK) ON ec.X_Id_Message = e.X_Id_Message
    WHERE e.StatusEnvio = 0
      AND ec.Status = 'Sent'
      AND (
            NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
         OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'
      );

    PRINT 'Emails atualizados para StatusEnvio=11: ' + CAST(@@ROWCOUNT AS varchar(20));
END
ELSE
    PRINT 'DRY RUN — altere @DryRun = 0 para aplicar.';

-- NT16062026151033: IN11 bloqueado (ver diagnostico)
PRINT '';
PRINT '=== NT16062026151033 — IN11 ===';
SELECT
    b.BatchId,
    b.Status,
    b.ResendCompletedAt,
    b.In11EligibleAt,
    CASE WHEN b.In11EligibleAt <= SYSUTCDATETIME() THEN 'SIM' ELSE 'AGUARDAR' END AS Prazo48h,
    i.ItemId,
    i.X_Id_Message,
    i.Status AS ItemStatus,
    i.StatusOriginal,
    i.FinalStatus,
    e.StatusEnvio
FROM dbo.Notificacao_Resend_Batch b WITH (NOLOCK)
JOIN dbo.Notificacao_Resend_Item i WITH (NOLOCK) ON i.BatchId = b.BatchId
JOIN dbo.Emails e WITH (NOLOCK) ON e.X_Id_Message = i.X_Id_Message AND e.dtVencimento = i.dtVencimento
WHERE b.Arquivo_Id = (SELECT Arquivo_Id FROM @Arquivos WHERE Nome = N'NT16062026151033.TXT_EMAIL.TXT')
   OR b.Arquivo_Id = (SELECT TOP 1 Arquivo_Id FROM dbo.Email_Arquivo WHERE Arquivo_Nome LIKE N'%NT16062026151033%')
ORDER BY i.ItemId;
