# Executar NO SRV-101 como Administrador apos setup-appsettings-from-siblings.ps1
# Preenche Serpro a partir das variaveis de ambiente (mesmo padrao HapvidaNotificacaoConsole)
# e reinicia o servico.

$ErrorActionPreference = "Stop"

$DeployRoot = "C:\SendDocDeploy\ComunicadoStampWorker"
$Target = Join-Path $DeployRoot "appsettings.local.json"
$ServiceName = "SendDocComunicadoStampWorker"

if (-not (Test-Path $Target)) {
    throw "Execute primeiro: setup-appsettings-from-siblings.ps1"
}

$j = Get-Content $Target -Raw | ConvertFrom-Json
if (-not $j.Serpro) {
    $j | Add-Member -NotePropertyName Serpro -NotePropertyValue ([pscustomobject]@{})
}

function Get-MachineEnv([string]$name) {
    [Environment]::GetEnvironmentVariable($name, "Machine")
}

$ResourceDir = "C:\SendDocDeploy\resource"
$DefaultCertName = "PRINTER SOLUCOES E SERVICOS DE ENTREGA E IMPRESSAO LTDA_32840085000102.pfx"
$deployCert = Join-Path $ResourceDir $DefaultCertName

$changed = $false
$certPath = $j.Serpro.CertPath
if ($certPath -and (Test-Path $certPath)) {
    # mantem caminho valido existente
} elseif (Test-Path $deployCert) {
    $certPath = $deployCert
} elseif (Test-Path $ResourceDir) {
    $found = Get-ChildItem $ResourceDir -Filter "*.pfx" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($found) { $certPath = $found.FullName }
}
if (-not $certPath) {
    $certPath = Get-MachineEnv "TIMESTAMP_CERT_PATH"
}
$basicAuth = if ($j.Serpro.BasicAuth) { $j.Serpro.BasicAuth } else { Get-MachineEnv "SERPRO_BASIC_AUTH" }
$certPassword = if ($j.Serpro.CertPassword) { $j.Serpro.CertPassword } else { Get-MachineEnv "TIMESTAMP_CERT_PASSWORD" }

if ($certPath -and $j.Serpro.CertPath -ne $certPath) {
    $j.Serpro | Add-Member -NotePropertyName CertPath -NotePropertyValue $certPath -Force
    $changed = $true
}
if ($basicAuth -and -not $j.Serpro.BasicAuth) {
    $j.Serpro | Add-Member -NotePropertyName BasicAuth -NotePropertyValue $basicAuth -Force
    $changed = $true
}
if ($certPassword -and -not $j.Serpro.CertPassword) {
    $j.Serpro | Add-Member -NotePropertyName CertPassword -NotePropertyValue $certPassword -Force
    $changed = $true
}

if ($changed) {
    $j | ConvertTo-Json -Depth 6 | Set-Content $Target -Encoding UTF8
    Write-Host "appsettings.local.json atualizado (Serpro)."
} else {
    Write-Host "Serpro ja preenchido ou variaveis de ambiente ausentes."
}

Write-Host "CertPath: $($j.Serpro.CertPath)"
Write-Host "Cert existe: $(if ($j.Serpro.CertPath) { Test-Path $j.Serpro.CertPath } else { $false })"
Write-Host "SendGrid TemplateId: opcional para este worker (JSON ja vem pronto da API)."

$nssm = @(
    (Get-Command nssm -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source),
    "C:\Tools\nssm\nssm.exe",
    "C:\SendDocDeploy\Tools\nssm.exe"
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1

if (-not $nssm) {
    Write-Warning "NSSM nao encontrado. Reinicie manualmente: Restart-Service $ServiceName"
    exit 0
}

Write-Host "Reiniciando $ServiceName ..."
& $nssm restart $ServiceName
Start-Sleep -Seconds 3
Get-Service $ServiceName | Format-Table Name, Status -AutoSize
Write-Host "Log: $(Join-Path $DeployRoot 'service.out.log')"
