# Inicia o BoletoResendWorker manualmente (fora do NSSM).
#   powershell -ExecutionPolicy Bypass -File .\start-worker.ps1

$ErrorActionPreference = "Stop"
$AppDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$ExePath = Join-Path $AppDir "BoletoResendWorker.exe"
$OutLog = Join-Path $AppDir "service.out.log"
$ErrLog = Join-Path $AppDir "service.err.log"

if (-not (Test-Path $ExePath)) {
    throw "Executavel nao encontrado: $ExePath"
}

$existing = Get-Process -Name "BoletoResendWorker" -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "Processo ja em execucao:"
    $existing | Format-Table Id, StartTime, Path -AutoSize
    if (Test-Path $OutLog) {
        Write-Host "--- ultimas linhas ---"
        Get-Content $OutLog -Tail 5
    } else {
        Write-Host "Sem service.out.log (processo foi iniciado sem redirecionar a saida)."
        Write-Host "Pare e suba de novo com este script para gerar o log."
    }
    exit 0
}

Write-Host "Iniciando $ExePath ..."
Start-Process -FilePath $ExePath -WorkingDirectory $AppDir -WindowStyle Hidden `
    -RedirectStandardOutput $OutLog -RedirectStandardError $ErrLog
Start-Sleep -Seconds 3

$proc = Get-Process -Name "BoletoResendWorker" -ErrorAction SilentlyContinue
if ($proc) {
    Write-Host "OK - PID $($proc.Id)"
    if (Test-Path $OutLog) {
        Write-Host "--- ultimas linhas ---"
        Get-Content $OutLog -Tail 8
    }
} else {
    Write-Host "Falha ao iniciar. Verifique appsettings.local.json e service.err.log"
    if (Test-Path $ErrLog) { Get-Content $ErrLog -Tail 20 }
    exit 1
}
