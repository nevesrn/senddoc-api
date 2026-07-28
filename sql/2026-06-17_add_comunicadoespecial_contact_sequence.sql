-- Cadencia sequencial de contato (Email1 -> Email2 -> Email3) para import web.

-- Registros legados permanecem com ContactSequenceStatus NULL.

-- IMPORTANTE: GO separa batches no SQL Server (indice so no batch apos as colunas existirem).



IF COL_LENGTH('dbo.ComunicadoEspecial_Registro', 'Email2') IS NULL

BEGIN

    ALTER TABLE dbo.ComunicadoEspecial_Registro ADD Email2 NVARCHAR(320) NULL;

END;



IF COL_LENGTH('dbo.ComunicadoEspecial_Registro', 'Email3') IS NULL

BEGIN

    ALTER TABLE dbo.ComunicadoEspecial_Registro ADD Email3 NVARCHAR(320) NULL;

END;



IF COL_LENGTH('dbo.ComunicadoEspecial_Registro', 'Whatsapp1') IS NULL

BEGIN

    ALTER TABLE dbo.ComunicadoEspecial_Registro ADD Whatsapp1 NVARCHAR(20) NULL;

END;



IF COL_LENGTH('dbo.ComunicadoEspecial_Registro', 'Whatsapp2') IS NULL

BEGIN

    ALTER TABLE dbo.ComunicadoEspecial_Registro ADD Whatsapp2 NVARCHAR(20) NULL;

END;



IF COL_LENGTH('dbo.ComunicadoEspecial_Registro', 'Logradouro') IS NULL

BEGIN

    ALTER TABLE dbo.ComunicadoEspecial_Registro ADD Logradouro NVARCHAR(200) NULL;

END;



IF COL_LENGTH('dbo.ComunicadoEspecial_Registro', 'Numero') IS NULL

BEGIN

    ALTER TABLE dbo.ComunicadoEspecial_Registro ADD Numero NVARCHAR(20) NULL;

END;



IF COL_LENGTH('dbo.ComunicadoEspecial_Registro', 'Bairro') IS NULL

BEGIN

    ALTER TABLE dbo.ComunicadoEspecial_Registro ADD Bairro NVARCHAR(100) NULL;

END;



IF COL_LENGTH('dbo.ComunicadoEspecial_Registro', 'Cidade') IS NULL

BEGIN

    ALTER TABLE dbo.ComunicadoEspecial_Registro ADD Cidade NVARCHAR(100) NULL;

END;



IF COL_LENGTH('dbo.ComunicadoEspecial_Registro', 'Uf') IS NULL

BEGIN

    ALTER TABLE dbo.ComunicadoEspecial_Registro ADD Uf CHAR(2) NULL;

END;



IF COL_LENGTH('dbo.ComunicadoEspecial_Registro', 'Cep') IS NULL

BEGIN

    ALTER TABLE dbo.ComunicadoEspecial_Registro ADD Cep NVARCHAR(10) NULL;

END;



IF COL_LENGTH('dbo.ComunicadoEspecial_Registro', 'CurrentContactStep') IS NULL

BEGIN

    ALTER TABLE dbo.ComunicadoEspecial_Registro ADD CurrentContactStep TINYINT NOT NULL CONSTRAINT DF_ComunicadoEspecial_Registro_CurrentContactStep DEFAULT (1);

END;



IF COL_LENGTH('dbo.ComunicadoEspecial_Registro', 'ContactSequenceStatus') IS NULL

BEGIN

    ALTER TABLE dbo.ComunicadoEspecial_Registro ADD ContactSequenceStatus VARCHAR(20) NULL;

END;

GO



IF NOT EXISTS (

    SELECT 1

    FROM sys.indexes

    WHERE name = 'IX_ComunicadoEspecial_Registro_ContactSequenceStatus'

      AND object_id = OBJECT_ID('dbo.ComunicadoEspecial_Registro')

)

BEGIN

    CREATE INDEX IX_ComunicadoEspecial_Registro_ContactSequenceStatus

        ON dbo.ComunicadoEspecial_Registro (ContactSequenceStatus, Status, LastEventAt)

        WHERE ContactSequenceStatus = 'Active';

END;

GO


