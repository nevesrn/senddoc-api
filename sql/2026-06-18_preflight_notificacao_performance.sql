-- ============================================================================
-- PRE-FLIGHT (somente leitura) — Fase 1 performance Notificacoes
-- Execute ESTE script primeiro. Nao altera nada no banco.
--
-- Catalogo da API (appsettings.json): senddoc
-- Servidor: senddoc.database.windows.net
-- ============================================================================

SET NOCOUNT ON;

DECLARE @CatalogoEsperado sysname = N'senddoc';
DECLARE @BancoAtual sysname = DB_NAME();
DECLARE @Ok bit = 1;

PRINT '================================================================';
PRINT 'PRE-FLIGHT Notificacoes — Fase 1';
PRINT 'Horario: ' + CONVERT(varchar(30), SYSDATETIME(), 120);
PRINT '================================================================';
PRINT '';

PRINT '--- 1) Conexao ---';
PRINT 'Banco atual (antes do USE): ' + @BancoAtual;
PRINT 'Banco esperado pela API:    ' + @CatalogoEsperado;

IF @BancoAtual <> @CatalogoEsperado
BEGIN
    PRINT '';
    PRINT 'AVISO: voce esta em [' + @BancoAtual + '], nao em [' + @CatalogoEsperado + '].';
    PRINT 'O script de migracao usa USE [senddoc] automaticamente.';
    PRINT 'Se o passo 2 abaixo falhar, selecione o banco senddoc no dropdown do SSMS.';
END
PRINT '';

-- Troca para o catalogo correto (mesmo comportamento do script de migracao)
IF DB_ID(@CatalogoEsperado) IS NULL
BEGIN
    SET @Ok = 0;
    PRINT '--- ERRO ---';
    PRINT 'Catalogo [' + @CatalogoEsperado + '] NAO existe neste servidor.';
    PRINT 'Verifique se esta conectado em senddoc.database.windows.net';
    PRINT 'RESULTADO: NAO EXECUTAR migracao.';
    RETURN;
END;

DECLARE @sql nvarchar(100) = N'USE ' + QUOTENAME(@CatalogoEsperado) + N';';
EXEC sys.sp_executesql @sql;

SET @BancoAtual = DB_NAME();
PRINT '--- 2) Catalogo apos USE ---';
PRINT 'Banco atual: ' + @BancoAtual;

IF @BancoAtual <> @CatalogoEsperado
BEGIN
    SET @Ok = 0;
    PRINT 'FALHA: nao foi possivel mudar para [' + @CatalogoEsperado + '].';
    PRINT 'RESULTADO: NAO EXECUTAR migracao.';
    RETURN;
END
PRINT 'OK: catalogo correto.';
PRINT '';

PRINT '--- 3) Tabelas necessarias ---';

IF OBJECT_ID('dbo.Emails', 'U') IS NULL
BEGIN
    SET @Ok = 0;
    PRINT 'FALHA: dbo.Emails NAO existe.';
END
ELSE
    PRINT 'OK: dbo.Emails existe.';

IF OBJECT_ID('dbo.Email_Arquivo', 'U') IS NULL
BEGIN
    SET @Ok = 0;
    PRINT 'FALHA: dbo.Email_Arquivo NAO existe.';
END
ELSE
    PRINT 'OK: dbo.Email_Arquivo existe.';

IF OBJECT_ID('dbo.Notificacao_Resend_Batch', 'U') IS NULL
    PRINT 'AVISO: dbo.Notificacao_Resend_Batch nao existe (reenvio IN11 pode nao funcionar).';
ELSE
    PRINT 'OK: dbo.Notificacao_Resend_Batch existe.';

PRINT '';

PRINT '--- 4) Colunas em dbo.Emails ---';

IF OBJECT_ID('dbo.Emails', 'U') IS NOT NULL
BEGIN
    SELECT
        Coluna = c.name,
        Tipo = t.name
            + CASE
                WHEN t.name IN ('varchar', 'char', 'nvarchar', 'nchar')
                    THEN '(' + CASE WHEN c.max_length = -1 THEN 'max' ELSE CAST(
                        CASE WHEN t.name LIKE 'n%' THEN c.max_length / 2 ELSE c.max_length END AS varchar(10)) END + ')'
                ELSE ''
              END,
        Nullable = CASE WHEN c.is_nullable = 1 THEN 'SIM' ELSE 'NAO' END,
        Computada = CASE WHEN c.is_computed = 1 THEN 'SIM' ELSE 'NAO' END
    FROM sys.columns c
    JOIN sys.types t ON t.user_type_id = c.user_type_id
    WHERE c.object_id = OBJECT_ID('dbo.Emails')
      AND c.name IN (
          'X_Id_Message', 'Arquivo_id', 'dtEnvio', 'dtVencimento', 'StatusEnvio',
          'Produto', 'XId_Prefix', 'XId_Num'
      )
    ORDER BY c.name;

    IF COL_LENGTH('dbo.Emails', 'Produto') IS NULL
        PRINT 'AVISO: coluna Produto ausente (API usa fallback LEFT(X_Id_Message,1)=N).';
    ELSE
        PRINT 'OK: coluna Produto existe.';

    IF COL_LENGTH('dbo.Emails', 'XId_Prefix') IS NULL
        PRINT 'INFO: coluna XId_Prefix sera CRIADA pela migracao.';
    ELSE IF EXISTS (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID('dbo.Emails') AND name = 'XId_Prefix' AND is_computed = 1
    )
        PRINT 'OK: coluna XId_Prefix ja existe (COMPUTADA — migracao nao altera).';
    ELSE
        PRINT 'OK: coluna XId_Prefix ja existe (nao computada).';

    IF COL_LENGTH('dbo.Emails', 'XId_Num') IS NULL
        PRINT 'INFO: coluna XId_Num sera CRIADA pela migracao.';
    ELSE IF EXISTS (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID('dbo.Emails') AND name = 'XId_Num' AND is_computed = 1
    )
        PRINT 'OK: coluna XId_Num ja existe (COMPUTADA — migracao nao altera).';
    ELSE
        PRINT 'OK: coluna XId_Num ja existe (nao computada).';
END

PRINT '';

PRINT '--- 5) Indice alvo ---';

IF EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_Emails_Notificacao_Arquivo'
      AND object_id = OBJECT_ID('dbo.Emails')
)
BEGIN
    PRINT 'OK: IX_Emails_Notificacao_Arquivo JA EXISTE — migracao nao precisa criar indice.';
    SELECT
        i.name AS Indice,
        i.type_desc AS Tipo,
        i.filter_definition AS Filtro
    FROM sys.indexes i
    WHERE i.object_id = OBJECT_ID('dbo.Emails')
      AND i.name = 'IX_Emails_Notificacao_Arquivo';
END
ELSE
    PRINT 'INFO: indice IX_Emails_Notificacao_Arquivo ainda NAO existe — migracao vai criar.';

PRINT '';

PRINT '--- 6) Volume (notificacoes desde 2026-04-29) ---';

IF OBJECT_ID('dbo.Emails', 'U') IS NOT NULL
BEGIN
    DECLARE @dtInicio date = '2026-04-29';

    SELECT
        LinhasNotificacao = COUNT(*),
        ArquivosDistintos = COUNT(DISTINCT e.Arquivo_id),
        PrimeiroEnvio = MIN(e.dtEnvio),
        UltimoEnvio = MAX(e.dtEnvio)
    FROM dbo.Emails e WITH (NOLOCK)
    WHERE e.dtEnvio > @dtInicio
      AND (
            NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
         OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'
      );

    PRINT 'Filtro igual ao da API otimizada (Produto=Notificacao OR prefixo N).';
END

PRINT '';

PRINT '--- 7) Amostra (5 arquivos mais recentes) ---';

IF OBJECT_ID('dbo.Emails', 'U') IS NOT NULL
BEGIN
    ;WITH EmailAgg AS (
        SELECT
            e.Arquivo_id,
            COUNT(*) AS Total,
            MAX(e.dtEnvio) AS UltimoEnvio
        FROM dbo.Emails e WITH (NOLOCK)
        WHERE e.dtEnvio > '2026-04-29'
          AND (
                NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
             OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'
          )
        GROUP BY e.Arquivo_id
    )
    SELECT TOP 5
        a.Arquivo_Id,
        a.Arquivo_Nome,
        agg.Total,
        agg.UltimoEnvio
    FROM EmailAgg agg
    JOIN dbo.Email_Arquivo a WITH (NOLOCK) ON a.Arquivo_Id = agg.Arquivo_id
    ORDER BY agg.UltimoEnvio DESC;
END

PRINT '';
PRINT '================================================================';

IF @Ok = 1 AND OBJECT_ID('dbo.Emails', 'U') IS NOT NULL
BEGIN
    PRINT 'RESULTADO: PRONTO — pode executar o script de migracao:';
    PRINT '  2026-06-18_add_emails_notificacao_arquivo_index.sql';
    PRINT '';
    PRINT 'Esse script ja comeca com USE [senddoc] — nao precisa selecionar banco manualmente.';
END
ELSE
BEGIN
    PRINT 'RESULTADO: NAO EXECUTAR migracao — corrija os itens FALHA acima.';
END

PRINT '================================================================';
