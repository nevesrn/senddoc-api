-- Pipeline do arquivo de notificacao (visibilidade desde ENTRADA_NOTIFICACAO).
-- Complementa Notificacao_Arquivo_Status (envio por destinatario).

IF OBJECT_ID(N'dbo.Notificacao_Arquivo_Pipeline', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Notificacao_Arquivo_Pipeline (
        Arquivo_Nome     NVARCHAR(260)  NOT NULL,
        Arquivo_Id       INT            NULL,
        PipelineStatus   NVARCHAR(32)   NOT NULL,
        PipelineDetail   NVARCHAR(500)  NULL,
        QtdPrevista      INT            NULL,
        ReceivedAt       DATETIME2(3)   NOT NULL CONSTRAINT DF_NotifPipeline_Received DEFAULT (SYSUTCDATETIME()),
        UpdatedAt        DATETIME2(3)   NOT NULL CONSTRAINT DF_NotifPipeline_Updated DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_Notificacao_Arquivo_Pipeline PRIMARY KEY CLUSTERED (Arquivo_Nome)
    );

    CREATE NONCLUSTERED INDEX IX_Notificacao_Arquivo_Pipeline_Status
        ON dbo.Notificacao_Arquivo_Pipeline (PipelineStatus, UpdatedAt DESC);

    CREATE NONCLUSTERED INDEX IX_Notificacao_Arquivo_Pipeline_ArquivoId
        ON dbo.Notificacao_Arquivo_Pipeline (Arquivo_Id)
        WHERE Arquivo_Id IS NOT NULL;
END
GO

CREATE OR ALTER PROCEDURE dbo.UpsertNotificacao_Arquivo_Pipeline
    @Arquivo_Nome   NVARCHAR(260),
    @PipelineStatus NVARCHAR(32),
    @PipelineDetail NVARCHAR(500) = NULL,
    @QtdPrevista    INT = NULL,
    @Arquivo_Id     INT = NULL
AS
BEGIN
    SET NOCOUNT ON;

    IF @Arquivo_Id IS NULL
    BEGIN
        SELECT TOP 1 @Arquivo_Id = ea.Arquivo_Id
        FROM dbo.Email_Arquivo ea WITH (NOLOCK)
        WHERE ea.Arquivo_Nome = @Arquivo_Nome;
    END

    MERGE dbo.Notificacao_Arquivo_Pipeline AS tgt
    USING (SELECT @Arquivo_Nome AS Arquivo_Nome) AS src
       ON tgt.Arquivo_Nome = src.Arquivo_Nome
    WHEN MATCHED THEN
        UPDATE SET
            PipelineStatus = @PipelineStatus,
            PipelineDetail = CASE
                WHEN @PipelineDetail IS NOT NULL THEN @PipelineDetail
                ELSE tgt.PipelineDetail
            END,
            QtdPrevista    = COALESCE(@QtdPrevista, tgt.QtdPrevista),
            Arquivo_Id     = COALESCE(@Arquivo_Id, tgt.Arquivo_Id),
            UpdatedAt      = SYSUTCDATETIME()
    WHEN NOT MATCHED THEN
        INSERT (Arquivo_Nome, Arquivo_Id, PipelineStatus, PipelineDetail, QtdPrevista, ReceivedAt, UpdatedAt)
        VALUES (@Arquivo_Nome, @Arquivo_Id, @PipelineStatus, @PipelineDetail, @QtdPrevista, SYSUTCDATETIME(), SYSUTCDATETIME());
END
GO
