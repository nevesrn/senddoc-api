# NotificacaoResendWorker

Worker para reenvio controlado de notificacoes tipo `N`.

## Fluxo

1. Cria lote em `Notificacao_Resend_Batch` para arquivos com notificacoes elegiveis depois de 24h do primeiro envio (`Email_Comunicado.SentAt` quando disponivel; senao `Emails.dtEnvio`).
2. Cria itens em `Notificacao_Resend_Item` para status `11, 21, 22, 23, 27, 28`, ou para `0` quando ja existe `Email_Comunicado` com `Status='Sent'` (cobre gap de webhook que nao gravou status 11). **Nao reenvia** `12`, `13` ou `14` (entregue/abriu/clicou).
3. Consulta supressoes do SendGrid por e-mail.
4. Remove apenas `block` quando `RemoveSendGridBlocks = true`.
5. Busca o detalhe do `bounce`; remove e reenvia somente quando parecer temporario.
6. Nao reenvia casos em hard bounce, `spam_report` ou `global unsubscribe`.
7. Insere pending em `Email_Comunicado`.
8. Atualiza `Emails.StatusEnvio = 31` (`Resend`).
9. Depois de 48h e com retorno final dos itens reenviados, marca o lote como `In11Ready`.
10. Quando um item fica `Skipped` por supressao SendGrid (bounce, spam, unsubscribe), grava o `StatusEnvio` correspondente em `dbo.Emails` (21/22/23) para o portal nao manter `Pendente` falso; re-sync a cada ciclo para casos antigos (`sql/2026-12-01_resend_skip_sync_email_status.sql`).

## Banco

Execute antes o script:

```sql
sql/2026-05-20_create_notificacao_resend_control.sql
```

## Configuracao

Copie `appsettings.example.json` para `appsettings.local.json` e preencha:

```json
{
  "ConnectionStrings": {
    "DefaultConnection": "..."
  },
  "SendGrid": {
    "ApiKey": "..."
  }
}
```

## Publicacao

```powershell
cd "C:\ENTRADA\PROGRAMAS\SendDoc\1 - WEB\1.1 API\SendDoc.Api"
dotnet publish .\Tools\NotificacaoResendWorker\NotificacaoResendWorker.csproj -c Release -o .\publish-resend
robocopy .\publish-resend \\192.168.18.101\SendDocDeploy\NotificacaoResendWorker /MIR /XF appsettings.local.json service.out.log service.err.log
```

**Antes do robocopy no 101:** pare o processo em execucao (DLL fica bloqueada):

```powershell
taskkill /IM NotificacaoResendWorker.exe /F
```

## SRV-101 — como sobe hoje

No 101 **nao existe** servico Windows `SendDocNotificacaoResendWorker` (NSSM). O processo e gerenciado pelo **SendDocMonitoringAgent** (`AutoRestartWhenDown: true` em `appsettings.srv101.json`).

Inicio manual (RDP no 101):

```powershell
powershell -ExecutionPolicy Bypass -File C:\SendDocDeploy\NotificacaoResendWorker\start-worker.ps1
```

Log: `C:\SendDocDeploy\NotificacaoResendWorker\service.out.log`

## NSSM (opcional)

Se preferir servico Windows em vez do monitoring agent:

```powershell
powershell -ExecutionPolicy Bypass -File C:\SendDocDeploy\NotificacaoResendWorker\install-service.ps1
```

## Local (dev)

```powershell
robocopy .\publish-resend C:\SendDocDeploy\NotificacaoResendWorker /MIR /XF appsettings.local.json
copy \\192.168.18.101\SendDocDeploy\NotificacaoResendWorker\appsettings.local.json C:\SendDocDeploy\NotificacaoResendWorker\
powershell -ExecutionPolicy Bypass -File C:\SendDocDeploy\NotificacaoResendWorker\start-worker.ps1
```
