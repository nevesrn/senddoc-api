-- operadora no PDF/e-mail passa a vir da coluna OPERADORA da planilha (IMOTIVADO / INADIMPLENCIA).
UPDATE v
   SET Source = 'column',
       ColumnName = 'OPERADORA',
       ConfigKey = NULL
  FROM dbo.ComunicadoEspecial_TemplateVariable v
 INNER JOIN dbo.ComunicadoEspecial_Template t ON t.TemplateId = v.TemplateId
 WHERE LOWER(LTRIM(RTRIM(v.Placeholder))) = 'operadora'
   AND LOWER(LTRIM(RTRIM(v.Source))) = 'config'
   AND UPPER(LTRIM(RTRIM(ISNULL(v.ConfigKey, '')))) = 'NOMEOPERADORA'
   AND t.Tipo IN ('INADIMPLENCIA', 'IMOTIVADO');
