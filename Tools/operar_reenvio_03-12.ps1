param(
    [ValidateSet('Status', 'Reabrir', 'FecharQueued', 'Rebuild', 'CicloCompleto')]
    [string]$Acao = 'Status',
    [string]$ConfigPath = "\\192.168.18.101\SendDocDeploy\NotificacaoResendWorker\appsettings.local.json",
    [string]$SqlRoot = (Join-Path $PSScriptRoot "..\sql")
)

$runSql = Join-Path $PSScriptRoot "_run_sql_file.ps1"
if (-not (Test-Path $runSql)) { throw "Falta _run_sql_file.ps1" }

function Invoke-Status {
    $q = @"
SET NOCOUNT ON;
DECLARE @D date = '2026-12-03';
SELECT SUM(s.Insucesso) InsPortal, SUM(s.Sucesso) Sucesso FROM dbo.Notificacao_Arquivo_Status s
WHERE CONVERT(date, s.PrimeiroEnvio) = @D;
SELECT i.Status, COUNT(*) Qtd FROM dbo.Notificacao_Resend_Item i
JOIN dbo.Notificacao_Resend_Batch b ON b.BatchId = i.BatchId
JOIN dbo.Notificacao_Arquivo_Status s ON s.Arquivo_Id = b.Arquivo_Id
WHERE CONVERT(date, s.PrimeiroEnvio) = @D GROUP BY i.Status ORDER BY Qtd DESC;
SELECT b.Status, COUNT(*) Lotes FROM dbo.Notificacao_Resend_Batch b
JOIN dbo.Notificacao_Arquivo_Status s ON s.Arquivo_Id = b.Arquivo_Id
WHERE CONVERT(date, s.PrimeiroEnvio) = @D GROUP BY b.Status;
"@
    $tmp = Join-Path $env:TEMP "status_03-12_$(Get-Date -Format 'HHmmss').sql"
    $q | Set-Content $tmp -Encoding UTF8
    & $runSql -SqlFile $tmp -ConfigPath $ConfigPath
    Remove-Item $tmp -Force -ErrorAction SilentlyContinue
}

Write-Host "=== Operacao 03/12: $Acao ===" -ForegroundColor Cyan

switch ($Acao) {
    'Status' { Invoke-Status }
    'Reabrir' {
        & $runSql -SqlFile (Join-Path $SqlRoot "2026-12-10_reabrir_reenvio_03-12_pos_remove.sql") -ConfigPath $ConfigPath
        Invoke-Status
    }
    'FecharQueued' {
        & $runSql -SqlFile (Join-Path $SqlRoot "2026-12-11_fechar_queued_sent_03-12.sql") -ConfigPath $ConfigPath
        Invoke-Status
    }
    'Rebuild' {
        & $runSql -SqlFile (Join-Path $SqlRoot "2026-12-09_lista_envios_2026-12-03.sql") -ConfigPath $ConfigPath
        $rb = "SET NOCOUNT ON; EXEC dbo.RebuildNotificacao_Arquivo_Status @DtInicio = '2026-12-01', @FullRefresh = 0;"
        $tmp = Join-Path $env:TEMP "rebuild_03-12.sql"
        $rb | Set-Content $tmp -Encoding UTF8
        & $runSql -SqlFile $tmp -ConfigPath $ConfigPath
        Remove-Item $tmp -Force -ErrorAction SilentlyContinue
        Invoke-Status
    }
    'CicloCompleto' {
        & $runSql -SqlFile (Join-Path $SqlRoot "2026-12-11_fechar_queued_sent_03-12.sql") -ConfigPath $ConfigPath
        & $runSql -SqlFile (Join-Path $SqlRoot "2026-12-10_reabrir_reenvio_03-12_pos_remove.sql") -ConfigPath $ConfigPath
        & $runSql -SqlFile (Join-Path $SqlRoot "2026-12-09_fix_queued_preso_03-12.sql") -ConfigPath $ConfigPath
        Invoke-Status
        Write-Host "Confirme no 101: RemoveSpamReports e RemoveHardBounces = true. Publique worker com fix Queued antes de ResendCompleted." -ForegroundColor Yellow
    }
}