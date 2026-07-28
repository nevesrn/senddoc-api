# Inicia o NotificacaoResendWorker manualmente (fora do NSSM).
# Uso local ou no SRV-101:
#   powershell -ExecutionPolicy Bypass -File .\start-worker.ps1

$ErrorActionPreference = "Stop"
$AppDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$ExePath = Join-Path $AppDir "NotificacaoResendWorker.exe"

if (-not (Test-Path $ExePath)) {
    throw "Executavel nao encontrado: $ExePath"
}

$existing = Get-Process -Name "NotificacaoResendWorker" -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "Processo ja em execucao:"
    $existing | Format-Table Id, StartTime, Path -AutoSize
    exit 0
}

Write-Host "Iniciando $ExePath ..."
Start-Process -FilePath $ExePath -WorkingDirectory $AppDir -WindowStyle Hidden
Start-Sleep -Seconds 3

$proc = Get-Process -Name "NotificacaoResendWorker" -ErrorAction SilentlyContinue
if ($proc) {
    Write-Host "OK - PID $($proc.Id)"
    $log = Join-Path $AppDir "service.out.log"
    if (Test-Path $log) {
        Write-Host "--- ultimas linhas ---"
        Get-Content $log -Tail 5
    }
} else {
    Write-Host "Falha ao iniciar. Verifique appsettings.local.json e service.err.log"
    exit 1
}
