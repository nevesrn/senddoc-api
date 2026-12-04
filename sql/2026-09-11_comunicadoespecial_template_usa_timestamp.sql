-- Flag de carimbo Serpro por template de comunicado.
-- Default 1: templates existentes e novos continuam com timestamp.
-- So processa sem Serpro quando o admin desmarcar no editor.

IF COL_LENGTH('dbo.ComunicadoEspecial_Template', 'UsaTimestamp') IS NULL
BEGIN
    ALTER TABLE dbo.ComunicadoEspecial_Template
        ADD UsaTimestamp BIT NOT NULL
            CONSTRAINT DF_ComunicadoEspecial_Template_UsaTimestamp DEFAULT (1);
END;
GO
