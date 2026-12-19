# Monitor onda reenvio pos-supressao (sem segredos no output).
param(
    [int]$ArquivoMin = 114651,
    [int]$ArquivoMax = 114665,
    [int]$IntervalSec = 90,
    [int]$MaxRounds = 40
)

$workerCfg = "\\192.168.18.101\SendDocDeploy\NotificacaoResendWorker\appsettings.local.json"
$logPath = "\\192.168.18.101\SendDocDeploy\NotificacaoResendWorker\service.out.log"
$whLogDir = "\\192.168.18.101\SendDocDeploy\SendGridWebhookProcessor\logs"

if (-not (Test-Path $workerCfg)) { throw "Config worker nao encontrado." }
$cfg = Get-Content $workerCfg -Raw | ConvertFrom-Json
$cs = $cfg.ConnectionStrings.DefaultConnection
if ([string]::IsNullOrWhiteSpace($cs)) { throw "DefaultConnection ausente no worker." }

Add-Type -AssemblyName System.Data
$conn = New-Object System.Data.SqlClient.SqlConnection $cs

function Invoke-MonitorQuery {
    param([string]$Sql)
    $conn.Open()
    try {
        $cmd = $conn.CreateCommand()
        $cmd.CommandText = $Sql
        $cmd.CommandTimeout = 120
        $r = $cmd.ExecuteReader()
        $table = New-Object System.Data.DataTable
        $table.Load($r)
        return $table
    }
    finally { $conn.Close() }
}

function Tail-WorkerLog {
    if (-not (Test-Path $logPath)) { return @() }
    $lines = Get-Content $logPath -Tail 12 -ErrorAction SilentlyContinue
    return $lines | Where-Object {
        $_ -match 'SpamReportRemoved|HardBounceRemoved|Skipped|Queued|Ciclo|supressao|Sync|Pending|ERRO|gap webhook'
    }
}

$batchSql = @"
SELECT b.Status, COUNT(*) Qtd
FROM dbo.Notificacao_Resend_Batch b
WHERE b.Arquivo_Id BETWEEN $ArquivoMin AND $ArquivoMax
GROUP BY b.Status;
"@

$itemSql = @"
SELECT i.Status, ISNULL(i.SendGridAction, N'') Action, COUNT(*) Qtd
FROM dbo.Notificacao_Resend_Item i
JOIN dbo.Notificacao_Resend_Batch b ON b.BatchId = i.BatchId
WHERE b.Arquivo_Id BETWEEN $ArquivoMin AND $ArquivoMax
GROUP BY i.Status, ISNULL(i.SendGridAction, N'')
ORDER BY COUNT(*) DESC;
"@

$snapSql = @"
SELECT SUM(s.Total) T, SUM(s.Sucesso) S, SUM(s.Insucesso) I, SUM(s.Processado) P, SUM(s.Pendente) Pen,
       MAX(s.UpdatedAt) SnapUpdated
FROM dbo.Notificacao_Arquivo_Status s
WHERE s.Arquivo_Id BETWEEN $ArquivoMin AND $ArquivoMax;
"@

$gapSql = @"
SELECT COUNT(*) GapSentStatus0
FROM dbo.Emails e
JOIN dbo.Email_Comunicado ec ON ec.X_Id_Message = e.X_Id_Message
WHERE e.Arquivo_id BETWEEN $ArquivoMin AND $ArquivoMax
  AND ec.Status = 'Sent' AND e.StatusEnvio = 0;
"@

for ($r = 1; $r -le $MaxRounds; $r++) {
    Write-Host "`n========== Monitor round $r / $MaxRounds $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') =========="
    Invoke-MonitorQuery $snapSql | Format-Table -AutoSize
    Invoke-MonitorQuery $batchSql | Format-Table -AutoSize
    $top = Invoke-MonitorQuery $itemSql | Select-Object -First 8
    $top | Format-Table -AutoSize
    $gap = Invoke-MonitorQuery $gapSql
    Write-Host "Gap Sent+StatusEnvio=0: $($gap.GapSentStatus0)"
    $wh = Get-ChildItem $whLogDir -Filter "*.log" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($wh) { Write-Host "Webhook log: $($wh.Name) updated $($wh.LastWriteTime)" }
    Write-Host "--- Worker log (filtro) ---"
    Tail-WorkerLog | ForEach-Object { Write-Host $_ }
    if ($r -lt $MaxRounds) { Start-Sleep -Seconds $IntervalSec }
}