-- Snapshot de status por arquivo de notificacao (portal /notificacoes).
-- Atualizado em background pela API (NotificacaoStatusScheduler).
-- Nao altera o pipeline HapvidaNotificacaoConsole — apenas leitura/agregacao.

IF OBJECT_ID(N'dbo.Notificacao_Arquivo_Status', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Notificacao_Arquivo_Status (
        Arquivo_Id           INT            NOT NULL,
        Arquivo_Nome         NVARCHAR(260)  NOT NULL,
        Total                INT            NOT NULL,
        Sucesso              INT            NOT NULL,
        Insucesso            INT            NOT NULL,
        Processado           INT            NOT NULL,
        Entregue             INT            NOT NULL,
        Clique               INT            NOT NULL,
        Aberto               INT            NOT NULL,
        Bounce               INT            NOT NULL,
        Adiado               INT            NOT NULL,
        Descartado           INT            NOT NULL,
        Resend               INT            NOT NULL,
        Pendente             INT            NOT NULL,
        ContagemOk           BIT            NOT NULL,
        PrimeiroEnvio        DATETIME2(3)   NULL,
        UltimoEnvio          DATETIME2(3)   NULL,
        BatchId              BIGINT         NULL,
        ResendStatus         NVARCHAR(32)   NULL,
        ResendCompletedAt    DATETIME2(3)   NULL,
        In11ReadyAt          DATETIME2(3)   NULL,
        In11FilePath         NVARCHAR(500)  NULL,
        ResendQueued         INT            NOT NULL CONSTRAINT DF_Notificacao_Arquivo_Status_ResendQueued DEFAULT (0),
        ResendSkipped        INT            NOT NULL CONSTRAINT DF_Notificacao_Arquivo_Status_ResendSkipped DEFAULT (0),
        IsProcessed          BIT            NOT NULL CONSTRAINT DF_Notificacao_Arquivo_Status_IsProcessed DEFAULT (0),
        UpdatedAt            DATETIME2(3)   NOT NULL CONSTRAINT DF_Notificacao_Arquivo_Status_UpdatedAt DEFAULT (sysutcdatetime()),
        FrozenAt             DATETIME2(3)   NULL,
        CONSTRAINT PK_Notificacao_Arquivo_Status PRIMARY KEY CLUSTERED (Arquivo_Id)
    );

    CREATE NONCLUSTERED INDEX IX_Notificacao_Arquivo_Status_Section
        ON dbo.Notificacao_Arquivo_Status (IsProcessed, Arquivo_Id DESC)
        INCLUDE (UltimoEnvio, Arquivo_Nome);
END
GO

IF OBJECT_ID(N'dbo.Notificacao_Arquivo_Status_RunLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Notificacao_Arquivo_Status_RunLog (
        RunId        BIGINT         IDENTITY(1,1) NOT NULL,
        Kind         NVARCHAR(20)   NOT NULL,
        StartedAt    DATETIME2(3)   NOT NULL CONSTRAINT DF_Notificacao_Status_RunLog_Started DEFAULT (sysutcdatetime()),
        FinishedAt   DATETIME2(3)   NULL,
        RowsUpserted INT            NULL,
        Status       NVARCHAR(20)   NOT NULL,
        ErrorText    NVARCHAR(4000) NULL,
        CONSTRAINT PK_Notificacao_Arquivo_Status_RunLog PRIMARY KEY CLUSTERED (RunId)
    );
END
GO

CREATE OR ALTER PROCEDURE dbo.RebuildNotificacao_Arquivo_Status
    @DtInicio     DATE = '2026-04-29',
    @FullRefresh  BIT  = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @RunId BIGINT;
    INSERT INTO dbo.Notificacao_Arquivo_Status_RunLog (Kind, Status)
    VALUES (CASE WHEN @FullRefresh = 1 THEN N'full' ELSE N'incremental' END, N'running');
    SET @RunId = SCOPE_IDENTITY();

    BEGIN TRY
        ;WITH Candidates AS (
            SELECT s.Arquivo_Id
            FROM dbo.Notificacao_Arquivo_Status s WITH (NOLOCK)
            WHERE @FullRefresh = 0
              AND s.IsProcessed = 0

            UNION

            SELECT DISTINCT e.Arquivo_id
            FROM dbo.Emails e WITH (NOLOCK)
            WHERE e.Arquivo_id IS NOT NULL
              AND e.dtEnvio > @DtInicio
              AND (
                    NULLIF(LTRIM(RTRIM(e.Produto)), N'') = N'Notificacao'
                 OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = N'N'
              )
              AND (
                    @FullRefresh = 1
                 OR NOT EXISTS (
                        SELECT 1
                        FROM dbo.Notificacao_Arquivo_Status s2 WITH (NOLOCK)
                        WHERE s2.Arquivo_Id = e.Arquivo_id
                    )
              )
        ),
        EmailAgg AS (
            SELECT
                e.Arquivo_id,
                COUNT(*) AS Total,
                SUM(CASE WHEN e.StatusEnvio IN (12, 13, 14) THEN 1 ELSE 0 END) AS Sucesso,
                SUM(CASE WHEN e.StatusEnvio BETWEEN 21 AND 29 THEN 1 ELSE 0 END) AS Insucesso,
                SUM(CASE WHEN e.StatusEnvio = 11 THEN 1 ELSE 0 END) AS Processado,
                SUM(CASE WHEN e.StatusEnvio = 12 THEN 1 ELSE 0 END) AS Entregue,
                SUM(CASE WHEN e.StatusEnvio = 13 THEN 1 ELSE 0 END) AS Clique,
                SUM(CASE WHEN e.StatusEnvio = 14 THEN 1 ELSE 0 END) AS Aberto,
                SUM(CASE WHEN e.StatusEnvio = 21 THEN 1 ELSE 0 END) AS Bounce,
                SUM(CASE WHEN e.StatusEnvio = 22 THEN 1 ELSE 0 END) AS Adiado,
                SUM(CASE WHEN e.StatusEnvio = 23 THEN 1 ELSE 0 END) AS Descartado,
                SUM(CASE WHEN e.StatusEnvio = 31 THEN 1 ELSE 0 END) AS Resend,
                MIN(e.dtEnvio) AS PrimeiroEnvio,
                MAX(e.dtEnvio) AS UltimoEnvio
            FROM dbo.Emails e WITH (NOLOCK)
            INNER JOIN Candidates c ON c.Arquivo_Id = e.Arquivo_id
            WHERE e.dtEnvio > @DtInicio
              AND (
                    NULLIF(LTRIM(RTRIM(e.Produto)), N'') = N'Notificacao'
                 OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = N'N'
              )
            GROUP BY e.Arquivo_id
        ),
        ResendAgg AS (
            SELECT
                ri.BatchId,
                SUM(CASE WHEN ri.Status = N'Queued' THEN 1 ELSE 0 END) AS ResendQueued,
                SUM(CASE WHEN ri.Status = N'Skipped' THEN 1 ELSE 0 END) AS ResendSkipped
            FROM dbo.Notificacao_Resend_Item ri WITH (NOLOCK)
            GROUP BY ri.BatchId
        ),
        FileRows AS (
            SELECT
                ea.Arquivo_Id,
                LTRIM(RTRIM(ea.Arquivo_Nome)) AS Arquivo_Nome,
                a.Total,
                a.Sucesso,
                a.Insucesso,
                a.Processado,
                a.Entregue,
                a.Clique,
                a.Aberto,
                a.Bounce,
                a.Adiado,
                a.Descartado,
                a.Resend,
                a.Total - a.Sucesso - a.Insucesso - a.Processado AS Pendente,
                CASE WHEN a.Total = a.Sucesso + a.Insucesso + a.Processado THEN 1 ELSE 0 END AS ContagemOk,
                a.PrimeiroEnvio,
                a.UltimoEnvio,
                b.BatchId,
                b.Status AS ResendStatus,
                b.ResendCompletedAt,
                b.In11ReadyAt,
                b.In11FilePath,
                COALESCE(r.ResendQueued, 0) AS ResendQueued,
                COALESCE(r.ResendSkipped, 0) AS ResendSkipped,
                CASE
                    WHEN b.Status = N'In11Generated' THEN 1
                    WHEN LTRIM(RTRIM(ea.Arquivo_Nome)) LIKE N'%\_EMAIL.TXT' ESCAPE N'\'
                     AND a.Total > 0
                     AND a.Total = a.Sucesso + a.Insucesso + a.Processado
                     AND a.Insucesso = 0
                     AND a.Resend = 0
                     AND a.Sucesso >= a.Total
                    THEN 1
                    WHEN b.BatchId IS NULL
                     AND ISNULL(b.Status, N'') = N''
                     AND a.Total > 0
                     AND a.Sucesso >= a.Total
                     AND a.Insucesso = 0
                     AND a.Resend = 0
                    THEN 1
                    ELSE 0
                END AS IsProcessed
            FROM EmailAgg a
            JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = a.Arquivo_id
            OUTER APPLY (
                SELECT TOP 1
                    bb.BatchId,
                    bb.Status,
                    bb.ResendCompletedAt,
                    bb.In11ReadyAt,
                    bb.In11FilePath
                FROM dbo.Notificacao_Resend_Batch bb WITH (NOLOCK)
                WHERE bb.Arquivo_Id = ea.Arquivo_Id
                ORDER BY bb.BatchId DESC
            ) b
            LEFT JOIN ResendAgg r ON r.BatchId = b.BatchId
        )
        MERGE dbo.Notificacao_Arquivo_Status AS tgt
        USING FileRows AS src
           ON tgt.Arquivo_Id = src.Arquivo_Id
        WHEN MATCHED AND (tgt.IsProcessed = 0 OR @FullRefresh = 1) THEN
            UPDATE SET
                Arquivo_Nome      = src.Arquivo_Nome,
                Total             = src.Total,
                Sucesso           = src.Sucesso,
                Insucesso         = src.Insucesso,
                Processado        = src.Processado,
                Entregue          = src.Entregue,
                Clique            = src.Clique,
                Aberto            = src.Aberto,
                Bounce            = src.Bounce,
                Adiado            = src.Adiado,
                Descartado        = src.Descartado,
                Resend            = src.Resend,
                Pendente          = src.Pendente,
                ContagemOk        = src.ContagemOk,
                PrimeiroEnvio     = src.PrimeiroEnvio,
                UltimoEnvio       = src.UltimoEnvio,
                BatchId           = src.BatchId,
                ResendStatus      = src.ResendStatus,
                ResendCompletedAt = src.ResendCompletedAt,
                In11ReadyAt       = src.In11ReadyAt,
                In11FilePath      = src.In11FilePath,
                ResendQueued      = src.ResendQueued,
                ResendSkipped     = src.ResendSkipped,
                IsProcessed       = src.IsProcessed,
                UpdatedAt         = sysutcdatetime(),
                FrozenAt          = CASE
                                        WHEN src.IsProcessed = 1 AND tgt.FrozenAt IS NULL THEN sysutcdatetime()
                                        WHEN src.IsProcessed = 0 THEN NULL
                                        ELSE tgt.FrozenAt
                                    END
        WHEN NOT MATCHED BY TARGET THEN
            INSERT (
                Arquivo_Id, Arquivo_Nome, Total, Sucesso, Insucesso, Processado,
                Entregue, Clique, Aberto, Bounce, Adiado, Descartado, Resend,
                Pendente, ContagemOk, PrimeiroEnvio, UltimoEnvio,
                BatchId, ResendStatus, ResendCompletedAt, In11ReadyAt, In11FilePath,
                ResendQueued, ResendSkipped, IsProcessed, UpdatedAt, FrozenAt
            )
            VALUES (
                src.Arquivo_Id, src.Arquivo_Nome, src.Total, src.Sucesso, src.Insucesso, src.Processado,
                src.Entregue, src.Clique, src.Aberto, src.Bounce, src.Adiado, src.Descartado, src.Resend,
                src.Pendente, src.ContagemOk, src.PrimeiroEnvio, src.UltimoEnvio,
                src.BatchId, src.ResendStatus, src.ResendCompletedAt, src.In11ReadyAt, src.In11FilePath,
                src.ResendQueued, src.ResendSkipped, src.IsProcessed, sysutcdatetime(),
                CASE WHEN src.IsProcessed = 1 THEN sysutcdatetime() ELSE NULL END
            );

        DECLARE @Rows INT = @@ROWCOUNT;

        UPDATE dbo.Notificacao_Arquivo_Status_RunLog
           SET FinishedAt   = sysutcdatetime(),
               RowsUpserted = @Rows,
               Status       = N'ok'
         WHERE RunId = @RunId;

        SELECT @Rows AS RowsUpserted;
    END TRY
    BEGIN CATCH
        UPDATE dbo.Notificacao_Arquivo_Status_RunLog
           SET FinishedAt = sysutcdatetime(),
               Status     = N'error',
               ErrorText  = LEFT(ERROR_MESSAGE(), 4000)
         WHERE RunId = @RunId;

        THROW;
    END CATCH
END
GO
