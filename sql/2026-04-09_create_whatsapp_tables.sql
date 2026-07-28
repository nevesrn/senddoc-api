IF OBJECT_ID('dbo.WhatsAppMessage', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.WhatsAppMessage
    (
        WhatsAppMessageId BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_WhatsAppMessage PRIMARY KEY,
        EmailXIdMessage NVARCHAR(255) NULL,
        ReferenceId NVARCHAR(255) NULL,
        ToPhoneNumber NVARCHAR(50) NULL,
        FromPhoneNumber NVARCHAR(50) NULL,
        Body NVARCHAR(MAX) NULL,
        Direction NVARCHAR(30) NOT NULL CONSTRAINT DF_WhatsAppMessage_Direction DEFAULT ('outbound'),
        ProviderMessageSid NVARCHAR(100) NULL,
        ProviderStatus NVARCHAR(50) NULL,
        ProfileName NVARCHAR(255) NULL,
        WaId NVARCHAR(100) NULL,
        MediaCount INT NOT NULL CONSTRAINT DF_WhatsAppMessage_MediaCount DEFAULT (0),
        ErrorCode NVARCHAR(100) NULL,
        ErrorMessage NVARCHAR(4000) NULL,
        RawResponse NVARCHAR(MAX) NULL,
        StatusCallbackRaw NVARCHAR(MAX) NULL,
        CreatedAtUtc DATETIME2(0) NOT NULL CONSTRAINT DF_WhatsAppMessage_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        UpdatedAtUtc DATETIME2(0) NOT NULL CONSTRAINT DF_WhatsAppMessage_UpdatedAtUtc DEFAULT (SYSUTCDATETIME()),
        SentAtUtc DATETIME2(0) NULL,
        DeliveredAtUtc DATETIME2(0) NULL,
        ReadAtUtc DATETIME2(0) NULL,
        FailedAtUtc DATETIME2(0) NULL
    );

    CREATE UNIQUE INDEX UX_WhatsAppMessage_ProviderMessageSid
        ON dbo.WhatsAppMessage(ProviderMessageSid)
        WHERE ProviderMessageSid IS NOT NULL;

    CREATE INDEX IX_WhatsAppMessage_EmailXIdMessage
        ON dbo.WhatsAppMessage(EmailXIdMessage);

    CREATE INDEX IX_WhatsAppMessage_ReferenceId
        ON dbo.WhatsAppMessage(ReferenceId);
END;
GO

IF OBJECT_ID('dbo.WhatsAppWebhookEvent', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.WhatsAppWebhookEvent
    (
        WhatsAppWebhookEventId BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_WhatsAppWebhookEvent PRIMARY KEY,
        EventType NVARCHAR(50) NOT NULL,
        ProviderMessageSid NVARCHAR(100) NULL,
        SignatureValid BIT NOT NULL,
        Payload NVARCHAR(MAX) NOT NULL,
        CreatedAtUtc DATETIME2(0) NOT NULL CONSTRAINT DF_WhatsAppWebhookEvent_CreatedAtUtc DEFAULT (SYSUTCDATETIME())
    );

    CREATE INDEX IX_WhatsAppWebhookEvent_ProviderMessageSid
        ON dbo.WhatsAppWebhookEvent(ProviderMessageSid, CreatedAtUtc DESC);
END;
GO
