/*
    Canal S/N da linha 11 (coluna 78) por arquivo da remessa.
    NULL = ainda nao lido; 0 = lido e nao ha esse canal.
*/

IF COL_LENGTH('dbo.Hapvida_Remessa_Arquivo', 'QtdEnvioS') IS NULL
    ALTER TABLE dbo.Hapvida_Remessa_Arquivo ADD QtdEnvioS INT NULL;
GO

IF COL_LENGTH('dbo.Hapvida_Remessa_Arquivo', 'QtdEnvioN') IS NULL
    ALTER TABLE dbo.Hapvida_Remessa_Arquivo ADD QtdEnvioN INT NULL;
GO
