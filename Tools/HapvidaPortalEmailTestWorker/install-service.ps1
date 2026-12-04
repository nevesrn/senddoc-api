# Instala o servico NSSM. Executar como Administrador no servidor:
#   powershell -ExecutionPolicy Bypass -File .\install-service.ps1
# Producao no 101 (start automatico + ligar agora):
#   powershell -ExecutionPolicy Bypass -File C:\SendDocDeploy\install-email-test-101.ps1
# Ou, nesta pasta:
#   powershell -ExecutionPolicy Bypass -File .\install-service.ps1 -Auto -Start
#
# Preservar appsettings.local.json (SQL + HapvidaGrafica). Nao commitar esse arquivo.
# Nao passar --once: o servico fica em loop (PollMinutes).

param(
    [switch]$Auto,
    [switch]$Start
)

$ErrorActionPreference = "Stop"

$ServiceName = "SendDocHapvidaPortalEmailTest"
$DisplayName = "SendDoc Hapvida Portal Email Test"
$AppDir = "C:\SendDocDeploy\HapvidaPortalEmailTestWorker"
$ExePath = Join-Path $AppDir "HapvidaPortalEmailTestWorker.exe"
$OutLog = Join-Path $AppDir "service.out.log"
$ErrLog = Join-Path $AppDir "service.err.log"

function Find-Nssm {
    $candidates = @(
        (Get-Command nssm -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source),
        "C:\Tools\nssm\nssm.exe",
        "C:\SendDocDeploy\Tools\nssm.exe",
        "C:\Program Files\nssm\nssm.exe",
        "C:\Program Files (x86)\nssm\nssm.exe",
        "C:\ENTRADA\PROGRAMAS\nssm-2.24\win64\nssm.exe"
    ) | Where-Object { $_ -and (Test-Path $_) }
    return $candidates | Select-Object -First 1
}

if (-not (Test-Path $ExePath)) {
    throw "Executavel nao encontrado: $ExePath"
}

$nssm = Find-Nssm
if (-not $nssm) {
    throw "NSSM nao encontrado. Instale NSSM ou ajuste Find-Nssm neste script."
}

Write-Host "NSSM: $nssm"
Write-Host "AppDir: $AppDir"

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "Servico ja existe. Atualizando parametros sem iniciar."
} else {
    Write-Host "Instalando servico $ServiceName (sem start)..."
    & $nssm install $ServiceName $ExePath | Out-Null
}

& $nssm set $ServiceName DisplayName $DisplayName | Out-Null
& $nssm set $ServiceName Description "Envia teste EMAIL (portal grafica) so de arquivos ja processados pelo Recupera. Nao gera PDF de producao." | Out-Null
& $nssm set $ServiceName AppDirectory $AppDir | Out-Null
$startType = if ($Auto) { "SERVICE_AUTO_START" } else { "SERVICE_DEMAND_START" }
& $nssm set $ServiceName Start $startType | Out-Null
& $nssm set $ServiceName AppExit Default Restart | Out-Null
& $nssm set $ServiceName AppRestartDelay 10000 | Out-Null
& $nssm set $ServiceName AppStdout $OutLog | Out-Null
& $nssm set $ServiceName AppStderr $ErrLog | Out-Null
& $nssm set $ServiceName AppStdoutCreationDisposition 4 | Out-Null
& $nssm set $ServiceName AppStderrCreationDisposition 4 | Out-Null
& $nssm set $ServiceName AppRotateFiles 1 | Out-Null
& $nssm set $ServiceName AppRotateOnline 1 | Out-Null
& $nssm set $ServiceName AppRotateBytes 10485760 | Out-Null

if ($Start) {
    $running = Get-Process HapvidaPortalEmailTestWorker, BoletosGerarPdf -ErrorAction SilentlyContinue
    if ($running) {
        Write-Host "Encerrando console/gerador ainda aberto..."
        $running | Stop-Process -Force
        Start-Sleep -Seconds 2
    }
    Write-Host "Iniciando servico..."
    & $nssm start $ServiceName
}

Write-Host "Servico configurado. Status atual:"
Get-Service -Name $ServiceName | Format-Table Name, Status, StartType, DisplayName -AutoSize
if (-not $Start) {
    Write-Host "Para ligar: nssm start $ServiceName"
}
Write-Host "Logs: $OutLog"
