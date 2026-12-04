# Executar NO SRV-101 como Administrador:
#   powershell -ExecutionPolicy Bypass -File C:\SendDocDeploy\ComunicadoStampWorker\install-service.ps1
#
# Requer NSSM no PATH ou em C:\Tools\nssm\nssm.exe

$ErrorActionPreference = "Stop"

$ServiceName = "SendDocComunicadoStampWorker"
$DisplayName = "SendDoc Comunicado Stamp Worker"
$AppDir = "C:\SendDocDeploy\ComunicadoStampWorker"
$ExePath = Join-Path $AppDir "ComunicadoStampWorker.exe"
$OutLog = Join-Path $AppDir "service.out.log"
$ErrLog = Join-Path $AppDir "service.err.log"

function Find-Nssm {
    $candidates = @(
        (Get-Command nssm -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source),
        "C:\Tools\nssm\nssm.exe",
        "C:\SendDocDeploy\Tools\nssm.exe",
        "C:\Program Files\nssm\nssm.exe",
        "C:\Program Files (x86)\nssm\nssm.exe"
    ) | Where-Object { $_ -and (Test-Path $_) }
    return $candidates | Select-Object -First 1
}

if (-not (Test-Path $ExePath)) {
    throw "Executavel nao encontrado: $ExePath"
}

if (-not (Test-Path (Join-Path $AppDir "appsettings.local.json"))) {
    Write-Warning "appsettings.local.json ausente. Copie appsettings.example.json e preencha ConnectionStrings, AzureStorage e Serpro."
}

$nssm = Find-Nssm
if (-not $nssm) {
    throw "NSSM nao encontrado. Instale NSSM ou ajuste Find-Nssm neste script."
}

Write-Host "NSSM: $nssm"
Write-Host "AppDir: $AppDir"

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "Parando servico existente..."
    & $nssm stop $ServiceName 2>$null | Out-Null
    Start-Sleep -Seconds 2
} else {
    Write-Host "Instalando servico $ServiceName ..."
    & $nssm install $ServiceName $ExePath | Out-Null
}

& $nssm set $ServiceName DisplayName $DisplayName | Out-Null
& $nssm set $ServiceName Description "Carimbo Serpro de comunicados especiais importados (fila PendingStamp)." | Out-Null
& $nssm set $ServiceName AppDirectory $AppDir | Out-Null
& $nssm set $ServiceName Start SERVICE_AUTO_START | Out-Null
& $nssm set $ServiceName AppStdout $OutLog | Out-Null
& $nssm set $ServiceName AppStderr $ErrLog | Out-Null
& $nssm set $ServiceName AppStdoutCreationDisposition 4 | Out-Null
& $nssm set $ServiceName AppStderrCreationDisposition 4 | Out-Null
& $nssm set $ServiceName AppRotateFiles 1 | Out-Null
& $nssm set $ServiceName AppRotateOnline 1 | Out-Null
& $nssm set $ServiceName AppRotateBytes 10485760 | Out-Null

Write-Host "Iniciando servico..."
& $nssm start $ServiceName

Start-Sleep -Seconds 3
Get-Service -Name $ServiceName | Format-Table Name, Status, DisplayName -AutoSize
Write-Host "Logs: $OutLog"
