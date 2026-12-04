# Executar NO SRV-101 como Administrador.
# Aponta Serpro:CertPath para C:\SendDocDeploy\resource e reinicia o servico.

$ErrorActionPreference = "Stop"

$DeployRoot = "C:\SendDocDeploy\ComunicadoStampWorker"
$ResourceDir = "C:\SendDocDeploy\resource"
$Target = Join-Path $DeployRoot "appsettings.local.json"
$ServiceName = "SendDocComunicadoStampWorker"
$DefaultCertName = "PRINTER SOLUCOES E SERVICOS DE ENTREGA E IMPRESSAO LTDA_32840085000102.pfx"

if (-not (Test-Path $Target)) {
    throw "Nao encontrado: $Target. Execute setup-appsettings-from-siblings.ps1 primeiro."
}

$certPath = Join-Path $ResourceDir $DefaultCertName
if (-not (Test-Path $certPath)) {
    $found = Get-ChildItem $ResourceDir -Filter "*.pfx" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($found) {
        $certPath = $found.FullName
    } else {
        throw "Nenhum .pfx em $ResourceDir. Copie o certificado para essa pasta."
    }
}

$j = Get-Content $Target -Raw | ConvertFrom-Json
if (-not $j.Serpro) {
    $j | Add-Member -NotePropertyName Serpro -NotePropertyValue ([pscustomobject]@{})
}

$j.Serpro | Add-Member -NotePropertyName CertPath -NotePropertyValue $certPath -Force

if (-not $j.Serpro.BasicAuth) {
    $basicAuth = [Environment]::GetEnvironmentVariable("SERPRO_BASIC_AUTH", "Machine")
    if ($basicAuth) {
        $j.Serpro | Add-Member -NotePropertyName BasicAuth -NotePropertyValue $basicAuth -Force
    }
}
if (-not $j.Serpro.CertPassword) {
    $certPassword = [Environment]::GetEnvironmentVariable("TIMESTAMP_CERT_PASSWORD", "Machine")
    if ($certPassword) {
        $j.Serpro | Add-Member -NotePropertyName CertPassword -NotePropertyValue $certPassword -Force
    }
}

$j | ConvertTo-Json -Depth 6 | Set-Content $Target -Encoding UTF8

Write-Host "Serpro:CertPath = $certPath"
Write-Host "Cert existe: $(Test-Path $certPath)"
Write-Host "BasicAuth preenchido: $([bool]$j.Serpro.BasicAuth)"
Write-Host "CertPassword preenchido: $([bool]$j.Serpro.CertPassword)"

$nssm = @(
    (Get-Command nssm -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source),
    "C:\Tools\nssm\nssm.exe",
    "C:\SendDocDeploy\Tools\nssm.exe"
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1

if ($nssm) {
    Write-Host "Reiniciando $ServiceName ..."
    & $nssm restart $ServiceName
    Start-Sleep -Seconds 3
    Get-Service $ServiceName | Format-Table Name, Status -AutoSize
} else {
    Write-Warning "NSSM nao encontrado. Reinicie: Restart-Service $ServiceName"
}

Write-Host "Log: $(Join-Path $DeployRoot 'service.out.log')"
