IF OBJECT_ID('dbo.ComunicadoEspecial_WhatsAppFluxo', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ComunicadoEspecial_WhatsAppFluxo
    (
        RegistroId BIGINT NOT NULL CONSTRAINT PK_CE_WhatsAppFluxo PRIMARY KEY,
        TelefoneWhatsapp NVARCHAR(20) NOT NULL,
        ConsentStatus VARCHAR(30) NOT NULL CONSTRAINT DF_CE_WAFluxo_ConsentStatus DEFAULT ('Pending'),
        Step VARCHAR(40) NOT NULL CONSTRAINT DF_CE_WAFluxo_Step DEFAULT ('created'),
        LastInboundText NVARCHAR(1000) NULL,
        LastProviderId NVARCHAR(120) NULL,
        AcceptedAt DATETIME2(0) NULL,
        RejectedAt DATETIME2(0) NULL,
        CreatedAt DATETIME2(0) NOT NULL CONSTRAINT DF_CE_WAFluxo_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedAt DATETIME2(0) NOT NULL CONSTRAINT DF_CE_WAFluxo_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT FK_CE_WAFluxo_Registro FOREIGN KEY (RegistroId)
            REFERENCES dbo.ComunicadoEspecial_Registro (RegistroId)
    );

    CREATE INDEX IX_CE_WAFluxo_Telefone_Status
        ON dbo.ComunicadoEspecial_WhatsAppFluxo (TelefoneWhatsapp, ConsentStatus, UpdatedAt DESC);
END;
GO
