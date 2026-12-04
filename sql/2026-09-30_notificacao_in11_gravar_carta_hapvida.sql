/*
    Gravar na API Hapvida (incluiNotificacao) para IN11 — agosto/2026 em diante.
    NAO reenvia e-mail.

    Quem ja esta Status = Sent na fila JA foi postado na Hapvida (cd_evento 6 ou 5).
    Nao reenfileirar Sent — so faltantes na fila e Failed.

    CdEvento novos: alinhar com NotificacaoIn11Hapvida:CdEvento na API (default codigo 5).

    Passos: SELECTs -> INSERT faltantes -> UPDATE Failed -> conferir Pending.
*/

DECLARE @desde DATETIME2(0) = '2026-08-01T00:00:00';
DECLARE @cdEvento INT = 5;

-- 1) Panorama da fila (Sent = ja gravado na Hapvida; nao tratar como erro)
SELECT Status, CdEvento, Source, COUNT(*) AS qtd
  FROM dbo.Notificacao_In11_Hapvida_Evento
 WHERE CreatedAt >= @desde
 GROUP BY Status, CdEvento, Source
 ORDER BY Status, CdEvento, Source;

SELECT COUNT(*) AS so_reprocessar_failed
  FROM dbo.Notificacao_In11_Hapvida_Evento
 WHERE CreatedAt >= @desde
   AND Status = N'Failed';

/*
UPDATE dbo.Notificacao_In11_Hapvida_Evento
   SET CdEvento = @cdEvento,
       Status = N'Pending',
       Attempts = 0,
       HttpStatus = NULL,
       ResponseText = N'Retentar incluiNotificacao IN11 (backfill ago/2026+)',
       SentAt = NULL
 WHERE CreatedAt >= @desde
   AND Status = N'Failed';
*/

-- 2) IN11 gerado (In11Generated) sem nenhuma linha na fila Hapvida
;WITH BatchesIn11 AS (
    SELECT b.BatchId, b.Arquivo_Id
      FROM dbo.Notificacao_Resend_Batch b WITH (NOLOCK)
     WHERE b.Status = N'In11Generated'
       AND b.UpdatedAt >= @desde
),
Eligible AS (
    SELECT DISTINCT bt.BatchId, bt.Arquivo_Id, src.X_Id_Message
      FROM BatchesIn11 bt
      CROSS APPLY (
            SELECT e.X_Id_Message
              FROM dbo.Emails e WITH (NOLOCK)
             WHERE e.Arquivo_id = bt.Arquivo_Id
               AND (
                     NULLIF(LTRIM(RTRIM(e.Produto)), N'') = N'Notificacao'
                  OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = N'N'
                   )
               AND (e.StatusEnvio = 11 OR e.StatusEnvio BETWEEN 21 AND 29)
            UNION
            SELECT i.X_Id_Message
              FROM dbo.Notificacao_Resend_Item i WITH (NOLOCK)
              LEFT JOIN dbo.Emails e WITH (NOLOCK)
                     ON e.X_Id_Message = i.X_Id_Message AND e.dtVencimento = i.dtVencimento
             WHERE i.BatchId = bt.BatchId
               AND (
                     (i.Status = N'Queued' AND (COALESCE(i.FinalStatus, e.StatusEnvio, i.StatusCurrent) = 11
                        OR COALESCE(i.FinalStatus, e.StatusEnvio, i.StatusCurrent) BETWEEN 21 AND 29))
                  OR (i.Status = N'Skipped' AND (i.StatusOriginal = 11 OR i.StatusOriginal BETWEEN 21 AND 29))
                  OR (i.Status NOT IN (N'Queued', N'Skipped')
                      AND (COALESCE(i.FinalStatus, e.StatusEnvio, i.StatusCurrent, i.StatusOriginal) = 11
                        OR COALESCE(i.FinalStatus, e.StatusEnvio, i.StatusCurrent, i.StatusOriginal) BETWEEN 21 AND 29))
                   )
      ) src
     WHERE NULLIF(LTRIM(RTRIM(src.X_Id_Message)), N'') IS NOT NULL
),
ComNu AS (
    SELECT el.BatchId, el.Arquivo_Id,
           Nu = TRY_CONVERT(INT,
               CASE WHEN LEFT(LTRIM(RTRIM(el.X_Id_Message)), 1) IN (N'N', N'n')
                    THEN SUBSTRING(LTRIM(RTRIM(el.X_Id_Message)), 2, 20)
                    ELSE LTRIM(RTRIM(el.X_Id_Message)) END)
      FROM Eligible el
)
SELECT COUNT(*) AS faltam_na_fila
  FROM ComNu c
 WHERE c.Nu IS NOT NULL AND c.Nu > 0
   AND NOT EXISTS (
         SELECT 1 FROM dbo.Notificacao_In11_Hapvida_Evento e WHERE e.NuNotificacao = c.Nu);

/*
INSERT INTO dbo.Notificacao_In11_Hapvida_Evento (NuNotificacao, CdEvento, Arquivo_Id, BatchId, Source, Status)
SELECT DISTINCT c.Nu, @cdEvento, c.Arquivo_Id, c.BatchId, N'BackfillSqlIn11Ago2026', N'Pending'
  FROM ComNu c
 WHERE c.Nu IS NOT NULL AND c.Nu > 0
   AND NOT EXISTS (
         SELECT 1 FROM dbo.Notificacao_In11_Hapvida_Evento e WHERE e.NuNotificacao = c.Nu);
*/

SELECT COUNT(*) AS pending_inclui
  FROM dbo.Notificacao_In11_Hapvida_Evento
 WHERE Status = N'Pending';

GO
