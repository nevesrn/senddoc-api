-- Campanha somente e-mail (ignora WhatsApp da planilha na cadencia).
IF COL_LENGTH('dbo.ComunicadoEspecial_ImportDraft', 'ReleaseEmailOnly') IS NULL
    ALTER TABLE dbo.ComunicadoEspecial_ImportDraft ADD ReleaseEmailOnly BIT NULL;
GO
