/*
  PACOTE SQL — Comunicados Especiais (import web + cadencia + produto)

  Pasta:
  C:\ENTRADA\PROGRAMAS\SendDoc\1 - WEB\1.1 API\SendDoc.Api\sql\

  Rode NO SSMS (ou Azure Data Studio), um arquivo por vez, nesta ordem:

  1) 2026-06-17_create_comunicadoespecial_import_draft.sql
  2) 2026-06-17_add_comunicadoespecial_lote_importedat.sql
  3) 2026-06-17_add_comunicadoespecial_contact_sequence.sql   <-- corrigido (usa GO antes do indice)
  4) 2026-06-17_add_comunicadoespecial_tipoproduto.sql         <-- corrigido (usa GO)

  Se algum ja foi aplicado, pode pular. Scripts sao idempotentes (IF NOT EXISTS / COL_LENGTH).

  Erro "Invalid column name 'TipoProduto'" na linha 12:
  -> versao antiga do script sem GO. Use o arquivo atualizado acima.
*/
