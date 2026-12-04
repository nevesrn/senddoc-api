-- Snapshot do flag de carimbo no rascunho de import.
-- Default 1: rascunhos existentes continuam com timestamp.

IF COL_LENGTH('dbo.ComunicadoEspecial_ImportDraft', 'UsaTimestamp') IS NULL
BEGIN
    ALTER TABLE dbo.ComunicadoEspecial_ImportDraft
        ADD UsaTimestamp BIT NOT NULL
            CONSTRAINT DF_ComunicadoEspecial_ImportDraft_UsaTimestamp DEFAULT (1);
END;
GO
