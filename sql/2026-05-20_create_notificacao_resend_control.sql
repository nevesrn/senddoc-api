CREATE TABLE [dbo].[Notificacao_Resend_Batch](
    [BatchId] [bigint] IDENTITY(1,1) NOT NULL,
    [Arquivo_Id] [int] NOT NULL,
    [Arquivo_Nome] [nvarchar](260) NOT NULL,
    [FirstSentAt] [datetime2](3) NOT NULL,
    [EligibleAt] [datetime2](3) NOT NULL,
    [In11EligibleAt] [datetime2](3) NOT NULL,
    [Status] [varchar](30) NOT NULL,
    [CreatedAt] [datetime2](3) NOT NULL CONSTRAINT [DF_Notificacao_Resend_Batch_CreatedAt] DEFAULT (sysutcdatetime()),
    [UpdatedAt] [datetime2](3) NOT NULL CONSTRAINT [DF_Notificacao_Resend_Batch_UpdatedAt] DEFAULT (sysutcdatetime()),
    [ResendCompletedAt] [datetime2](3) NULL,
    [In11ReadyAt] [datetime2](3) NULL,
    [In11FilePath] [nvarchar](512) NULL,
    [LastError] [nvarchar](4000) NULL,
    CONSTRAINT [PK_Notificacao_Resend_Batch] PRIMARY KEY CLUSTERED ([BatchId] ASC),
    CONSTRAINT [UQ_Notificacao_Resend_Batch_Arquivo] UNIQUE ([Arquivo_Id])
);
GO

CREATE TABLE [dbo].[Notificacao_Resend_Item](
    [ItemId] [bigint] IDENTITY(1,1) NOT NULL,
    [BatchId] [bigint] NOT NULL,
    [X_Id_Message] [varchar](30) NOT NULL,
    [dtVencimento] [datetime] NOT NULL,
    [Email] [nvarchar](320) NULL,
    [StatusOriginal] [int] NOT NULL,
    [StatusCurrent] [int] NULL,
    [SendGridAction] [varchar](40) NULL,
    [SendGridReason] [nvarchar](4000) NULL,
    [FilePath] [nvarchar](512) NULL,
    [EmailComunicadoId] [bigint] NULL,
    [Status] [varchar](30) NOT NULL,
    [CreatedAt] [datetime2](3) NOT NULL CONSTRAINT [DF_Notificacao_Resend_Item_CreatedAt] DEFAULT (sysutcdatetime()),
    [UpdatedAt] [datetime2](3) NOT NULL CONSTRAINT [DF_Notificacao_Resend_Item_UpdatedAt] DEFAULT (sysutcdatetime()),
    [FinalStatus] [int] NULL,
    [In11Included] [bit] NOT NULL CONSTRAINT [DF_Notificacao_Resend_Item_In11Included] DEFAULT ((0)),
    CONSTRAINT [PK_Notificacao_Resend_Item] PRIMARY KEY CLUSTERED ([ItemId] ASC),
    CONSTRAINT [FK_Notificacao_Resend_Item_Batch] FOREIGN KEY ([BatchId]) REFERENCES [dbo].[Notificacao_Resend_Batch]([BatchId]),
    CONSTRAINT [UQ_Notificacao_Resend_Item_Message] UNIQUE ([BatchId], [X_Id_Message], [dtVencimento])
);
GO

CREATE INDEX [IX_Notificacao_Resend_Batch_Status] ON [dbo].[Notificacao_Resend_Batch]([Status], [EligibleAt]);
GO

CREATE INDEX [IX_Notificacao_Resend_Item_Status] ON [dbo].[Notificacao_Resend_Item]([Status], [BatchId]);
GO
