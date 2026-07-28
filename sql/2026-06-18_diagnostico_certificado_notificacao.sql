-- Diagnostico: certificado de notificacao (ex.: N8327855)
-- Executar no banco senddoc (nao master).

USE senddoc;
GO

DECLARE @notif varchar(20) = 'N8327855';  -- altere aqui
DECLARE @codigo varchar(20) = STUFF(@notif, 1, 1, '');  -- remove N
DECLARE @num bigint = TRY_CAST(@codigo AS bigint);

PRINT '--- 1) Via XId_Prefix / XId_Num (consulta rapida da API) ---';
IF COL_LENGTH('dbo.Emails', 'XId_Prefix') IS NULL OR COL_LENGTH('dbo.Emails', 'XId_Num') IS NULL
    PRINT 'AVISO: colunas XId_Prefix/XId_Num ausentes — API usa fallback mais lento.';
ELSE
    SELECT TOP 5
        e.X_Id_Message,
        e.XId_Prefix,
        e.XId_Num,
        e.Arquivo_id,
        ea.Arquivo_Nome,
        e.StatusEnvio,
        e.dtEnvio
    FROM dbo.Emails e WITH (NOLOCK)
    LEFT JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
    WHERE e.XId_Prefix = 'N' AND e.XId_Num = @num
    ORDER BY e.dtEnvio DESC;

PRINT '--- 2) Via Email_Cliente.codigo ---';
SELECT TOP 5
    e.X_Id_Message,
    RTRIM(ec.codigo) AS codigo,
    e.Arquivo_id,
    ea.Arquivo_Nome,
    e.StatusEnvio,
    e.dtEnvio
FROM dbo.Emails e WITH (NOLOCK)
JOIN dbo.Email_Cliente ec WITH (NOLOCK) ON e.Email_Cliente_Id = ec.Id
LEFT JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
WHERE RTRIM(ec.codigo) IN (@codigo, @notif)
ORDER BY e.dtEnvio DESC;

PRINT '--- 3) Via X_Id_Message direto (pode ser lento) ---';
SELECT TOP 5
    e.X_Id_Message,
    e.Arquivo_id,
    ea.Arquivo_Nome,
    e.StatusEnvio,
    e.dtEnvio
FROM dbo.Emails e WITH (NOLOCK)
LEFT JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
WHERE RTRIM(e.X_Id_Message) = @notif
ORDER BY e.dtEnvio DESC;

PRINT '--- 4) Pasta JOIN esperada ---';
SELECT TOP 1
    ea.Arquivo_Nome,
    PastaJoin = CASE
        WHEN ea.Arquivo_Nome LIKE '%.TXT' THEN LEFT(ea.Arquivo_Nome, LEN(ea.Arquivo_Nome) - 4)
        ELSE ea.Arquivo_Nome
    END
FROM dbo.Emails e WITH (NOLOCK)
JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
WHERE e.XId_Prefix = 'N' AND e.XId_Num = @num
ORDER BY e.dtEnvio DESC;

GO
