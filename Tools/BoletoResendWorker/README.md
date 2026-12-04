# BoletoResendWorker

Worker **novo** para reenvio controlado de **boletos** (nao altera `NotificacaoResendWorker` nem `SendGridEnvios`).

Fila de disparo: `Email_Reenvio` `Pending`. O Container App `sendgrid-envios` em `MODE=reenvio` consome essa fila como ja faz hoje.

## Diferenca em relacao ao worker de notificacao

| | NotificacaoResendWorker | BoletoResendWorker |
| --- | --- | --- |
| Produto | Notificacao `N` | Boleto (`XId_Prefix` vazio) |
| Fila | `Email_Comunicado` | `Email_Reenvio` |
| Sem supressao SendGrid | Reenvia (`Allowed`) | **Nao reenvia** (`NotOnSuppression`) |
| Status `Emails` | Grava `31` | **Nao altera** (webhook continua a fonte) |
| Auditoria | `Notificacao_Resend_*` | `Boleto_Resend_*` |

Reenvia **somente** se o e-mail estiver em **block** (remove e enfileira) ou **bounce temporario** (4.x / quota / mailbox full, etc.). Hard bounce, invalid, spam e unsubscribe global ficam `Skipped`.

## Fluxo

1. Cria um lote por dia de vencimento (`DateKey`) a partir de **amanha** (`hoje + 1`). O dia atual e o passado sao estacionados (`Parked`) e nao entram no ciclo. A trava acompanha a data em que o worker esta rodando. Processa **so o vencimento mais proximo** ate esgotar o Pending; nao avanca para datas a frente no meio do lote.
2. Inclui itens com `StatusEnvio` `11`, `21`, `22` ou `23`. Nunca `12`/`13`/`14`.
3. Unique `X_Id_Message` — nao reprocessa o mesmo boleto.
4. Consulta SendGrid por e-mail (cache no ciclo).
5. DryRun: marca `DryRun` sem DELETE no SendGrid e sem insert na fila.
6. Run real: remove block/bounce temp, `INSERT Email_Reenvio` (`DateKey` = vencimento `yyyyMMdd`, `Wave` configuravel). `SendGridEnvios` processa `ORDER BY DateKey ASC`. Fatia `BatchSize` (default 1000) e conferencia SendGrid em paralelo (`MaxConcurrency`, default 8).
7. Pula a fila se **ja existe** `Email_Reenvio` para o mesmo `FilePath` (M5, D0 ou qualquer wave em Pending/Processing/Sent/Skip). Unique `X_Id_Message`: **uma decisao por boleto**, nao fica reenviando.

Lote legado (BatchId=1, faixa de datas, itens ja `Pending`) e consumido; nao duplica por causa do unique `X_Id_Message`.

## Banco

O worker cria/atualiza as tabelas na subida. Script equivalente:

```
sql/2026-09-01_create_boleto_resend_control.sql
```

Auditoria:

```sql
SELECT Status, SendGridAction, COUNT(*) AS Qtd
FROM dbo.Boleto_Resend_Item WITH (NOLOCK)
GROUP BY Status, SendGridAction
ORDER BY 3 DESC;

SELECT DateKey, Status, COUNT(*)
FROM dbo.Email_Reenvio WITH (NOLOCK)
WHERE Wave = 'SG0901'
GROUP BY DateKey, Status
ORDER BY DateKey;
```

## Configuracao

Copie `appsettings.example.json` para `appsettings.local.json` e preencha conexao e API key **no servidor**. Nao commitar esse arquivo.

Default: `DryRun = true`. Primeiro ciclo so audita. Depois `DryRun: false` — itens `DryRun` voltam a `Pending` e entram na fila.

## Publicacao

Pasta **nova** no 101 (nao misturar com o worker de notificacao):

```powershell
cd "C:\ENTRADA\PROGRAMAS\SendDoc\1 - WEB\1.1 API\SendDoc.Api"
dotnet publish .\Tools\BoletoResendWorker\BoletoResendWorker.csproj -c Release -o .\publish-boleto-resend
robocopy .\publish-boleto-resend \\192.168.18.101\SendDocDeploy\BoletoResendWorker /MIR /XF appsettings.local.json service.out.log service.err.log
```

Copiar `appsettings.local.json` a partir do NotificacaoResendWorker (mesma conexao/API) **sem** sobrescrever o outro worker.

Inicio:

```powershell
powershell -ExecutionPolicy Bypass -File C:\SendDocDeploy\BoletoResendWorker\start-worker.ps1
```

NSSM opcional: `install-service.ps1` (`SendDocBoletoResendWorker`).

Log: `C:\SendDocDeploy\BoletoResendWorker\service.out.log`
