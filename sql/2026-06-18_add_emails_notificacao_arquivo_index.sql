-- ============================================================================
-- MIGRACAO Fase 1 — indice para GET /api/notificacoes/arquivos-status
--
-- Pre-requisito: pre-flight OK (RESULTADO: PRONTO)
-- Este script NAO altera colunas — apenas cria o indice se ainda nao existir.
-- ============================================================================

USE [senddoc];
GO

SET NOCOUNT ON;

IF DB_NAME() <> N'senddoc'
BEGIN
    THROW 50000, N'Abortando: banco atual nao e senddoc.', 1;
END;

IF OBJECT_ID(N'dbo.Emails', N'U') IS NULL
BEGIN
    THROW 50000, N'Abortando: dbo.Emails nao encontrada.', 1;
END;

PRINT N'Migracao iniciada em [' + DB_NAME() + N'] as ' + CONVERT(nvarchar(30), SYSDATETIME(), 120);

IF EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE name = N'IX_Emails_Notificacao_Arquivo'
      AND object_id = OBJECT_ID(N'dbo.Emails')
)
BEGIN
    PRINT N'Indice IX_Emails_Notificacao_Arquivo ja existe — nada a fazer.';
END
ELSE
BEGIN
    PRINT N'Criando indice IX_Emails_Notificacao_Arquivo (pode demorar; ~176k linhas de notificacao)...';
    CREATE NONCLUSTERED INDEX IX_Emails_Notificacao_Arquivo
        ON dbo.Emails (dtEnvio DESC, Arquivo_id)
        INCLUDE (StatusEnvio, X_Id_Message, dtVencimento);
    PRINT N'Indice IX_Emails_Notificacao_Arquivo criado com sucesso.';
END;

PRINT N'Migracao concluida.';
