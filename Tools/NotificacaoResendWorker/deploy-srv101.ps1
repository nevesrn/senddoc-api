# Publica NotificacaoResendWorker em \\192.168.18.101\SendDocDeploy\NotificacaoResendWorker
# Uso (maquina de build com acesso ao share):
#   powershell -ExecutionPolicy Bypass -File deploy-srv101.ps1
#   powershell -ExecutionPolicy Bypass -File deploy-srv101.ps1 -SwapInPlace

param(
    [switch]$SwapInPlace,
    [string]$Server = "192.168.18.101"
)

$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Project = Join-Path $Root "NotificacaoResendWorker.csproj"
$PublishDir = "C:\ENTRADA\PROGRAMAS\_publish\NotificacaoResendWorker"
$RemoteLive = "\\$Server\SendDocDeploy\NotificacaoResendWorker"
$RemoteNew = "\\$Server\SendDocDeploy\NotificacaoResendWorker.new"

if (Test-Path $PublishDir) {
    Remove-Item $PublishDir -Recurse -Force -ErrorAction SilentlyContinue
}
New-Item -ItemType Directory -Path $PublishDir -Force | Out-Null

Write-Host "Publicando Release..."
dotnet publish $Project -c Release -o $PublishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish falhou" }

$dest = if ($SwapInPlace) { $RemoteLive } else { $RemoteNew }
Write-Host "Destino: $dest"
if (-not (Test-Path $dest)) {
    New-Item -ItemType Directory -Path $dest -Force | Out-Null
}

if ($SwapInPlace) {
    Write-Host "Parando NotificacaoResendWorker no $Server..."
    $null = & taskkill.exe /S $Server /IM NotificacaoResendWorker.exe /F 2>&1
    Start-Sleep -Seconds 2
}

Write-Host "Copiando binarios (preserva appsettings.local.json e logs)..."
$xf = @("appsettings.local.json", "service.out.log", "service.err.log")
$args = @($PublishDir, $dest, "/MIR") + ($xf | ForEach-Object { "/XF"; $_ }) + @("/NFL", "/NDL", "/NJH", "/NJS", "/nc", "/ns", "/np")
& robocopy @args
if ($LASTEXITCODE -ge 8) { throw "robocopy falhou com codigo $LASTEXITCODE" }

Get-ChildItem $Root -Filter "*.ps1" | ForEach-Object {
    Copy-Item $_.FullName (Join-Path $dest $_.Name) -Force
}

if (-not $SwapInPlace) {
    $applySrc = "C:\ENTRADA\PROGRAMAS\GLOBAL\_publish-staging-101\NotificacaoResendWorker\apply-update.ps1"
    if (Test-Path $applySrc) {
        Copy-Item $applySrc (Join-Path $dest "apply-update.ps1") -Force
    }
    Write-Host ""
    Write-Host "OK - build em $RemoteNew"
    Write-Host "No SRV-101 (Admin):"
    Write-Host '  taskkill /IM NotificacaoResendWorker.exe /F'
    Write-Host '  powershell -ExecutionPolicy Bypass -File C:\SendDocDeploy\NotificacaoResendWorker.new\apply-update.ps1'
    exit 0
}

Write-Host "OK - publicado em $RemoteLive"
Write-Host "O SendDocMonitoringAgent sobe o exe de novo em ate ~1 min, ou rode no 101:"
Write-Host '  powershell -ExecutionPolicy Bypass -File C:\SendDocDeploy\NotificacaoResendWorker\start-worker.ps1'