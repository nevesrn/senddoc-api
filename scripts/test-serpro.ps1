<#
.SYNOPSIS
    Testa conexao com a API Serpro (token OAuth + carimbo do tempo).

.DESCRIPTION
    1. Obtem token em https://gateway.apiserpro.serpro.gov.br/token
    2. Valida certificado .pfx (validade)
    3. Envia hash de teste para /apitimestamp/v1/decoded-stamps

    Credenciais OAuth: appsettings.json (secao Serpro) ou SERPRO_BASIC_AUTH.
    Certificado padrao: C:\ENTRADA\PROJETOS\PRINTER SOLCOES.pfx (senha Prin@123).
    Sobrescreva com -CertPath / -CertPassword ou TIMESTAMP_CERT_PATH / TIMESTAMP_CERT_PASSWORD.

.EXAMPLE
    .\test-serpro.ps1

.EXAMPLE
    .\test-serpro.ps1 -CertPath "C:\outro\caminho\certificado.pfx" -CertPassword "senha"

.EXAMPLE
    .\test-serpro.ps1 -AppsettingsPath "C:\caminho\appsettings.json"
#>
[CmdletBinding()]
param(
    [string]$AppsettingsPath = (Join-Path (Split-Path $PSScriptRoot -Parent) "appsettings.json"),
    [string]$CertPath = 'C:\ENTRADA\PROJETOS\PRINTER SOLCOES.pfx',
    [string]$CertPassword = 'Prin@123',
    [string]$BasicAuth
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Write-Step([string]$Message) {
    Write-Host ""
    Write-Host $Message -ForegroundColor Cyan
}

function Read-SerproConfig {
    param(
        [string]$Path,
        [string]$BasicAuthOverride,
        [string]$CertPathOverride,
        [string]$CertPasswordOverride
    )

    $cfgBasic = $BasicAuthOverride
    $cfgCertPath = $CertPathOverride
    $cfgCertPassword = $CertPasswordOverride

    if (-not $cfgBasic) {
        if (-not (Test-Path $Path)) {
            throw "Arquivo nao encontrado: $Path. Passe -AppsettingsPath, -BasicAuth ou defina SERPRO_BASIC_AUTH."
        }
        $json = Get-Content $Path -Raw | ConvertFrom-Json
        $cfgBasic = $json.Serpro.BasicAuth
    }

    if ($env:SERPRO_BASIC_AUTH -and -not $BasicAuthOverride) {
        $cfgBasic = $env:SERPRO_BASIC_AUTH
    }
    if ($env:TIMESTAMP_CERT_PATH) {
        $cfgCertPath = $env:TIMESTAMP_CERT_PATH
    }
    if ($env:TIMESTAMP_CERT_PASSWORD) {
        $cfgCertPassword = $env:TIMESTAMP_CERT_PASSWORD
    }

    if ($cfgBasic -match '^Basic\s+(.+)$') {
        $cfgBasic = $Matches[1]
    }

    if (-not [IO.Path]::IsPathRooted($cfgCertPath)) {
        $root = if (Test-Path $Path) { Split-Path $Path -Parent } else { $PSScriptRoot }
        $cfgCertPath = Join-Path $root $cfgCertPath.Replace('/', [IO.Path]::DirectorySeparatorChar)
    }

    if (-not (Test-Path -LiteralPath $cfgCertPath)) {
        throw "Certificado nao encontrado: $cfgCertPath"
    }

    $cfgCertPath = (Resolve-Path -LiteralPath $cfgCertPath).Path

    if ([string]::IsNullOrWhiteSpace($cfgBasic) -or [string]::IsNullOrWhiteSpace($cfgCertPassword)) {
        throw "Configure Serpro:BasicAuth e senha do certificado (ou variaveis de ambiente)."
    }

    return [PSCustomObject]@{
        BasicAuth    = $cfgBasic
        CertPath     = $cfgCertPath
        CertPassword = $cfgCertPassword
    }
}

Add-Type -AssemblyName System.Net.Http

$config = Read-SerproConfig -Path $AppsettingsPath -BasicAuthOverride $BasicAuth -CertPathOverride $CertPath -CertPasswordOverride $CertPassword

Write-Host "=== TESTE SERPRO ===" -ForegroundColor Yellow
Write-Host "Appsettings: $AppsettingsPath"
Write-Host "Certificado: $($config.CertPath)"

# 1) Token
Write-Step "[1/3] Obtendo token OAuth..."
try {
    $tokenJson = Invoke-RestMethod `
        -Uri 'https://gateway.apiserpro.serpro.gov.br/token' `
        -Method Post `
        -Headers @{ Authorization = "Basic $($config.BasicAuth)" } `
        -Body @{ grant_type = 'client_credentials' } `
        -ContentType 'application/x-www-form-urlencoded'

    Write-Host "Token OK. expires_in=$($tokenJson.expires_in)s type=$($tokenJson.token_type)" -ForegroundColor Green
    $accessToken = $tokenJson.access_token
}
catch {
    $resp = $_.Exception.Response
    if ($resp) {
        $reader = New-Object System.IO.StreamReader($resp.GetResponseStream())
        $errBody = $reader.ReadToEnd()
        Write-Host "Token FALHOU HTTP: $([int]$resp.StatusCode)" -ForegroundColor Red
        Write-Host "Body: $errBody"
    }
    else {
        Write-Host "Token FALHOU: $($_.Exception.Message)" -ForegroundColor Red
    }
    exit 1
}

# 2) Certificado
Write-Step "[2/3] Validando certificado..."
$cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(
    $config.CertPath,
    $config.CertPassword,
    [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet
)

Write-Host "Subject: $($cert.Subject)"
Write-Host "NotBefore: $($cert.NotBefore)"
Write-Host "NotAfter: $($cert.NotAfter)"

$now = Get-Date
if ($now -lt $cert.NotBefore) {
    Write-Host "AVISO: certificado ainda nao entrou em vigor." -ForegroundColor Yellow
}
elseif ($now -gt $cert.NotAfter) {
    Write-Host "AVISO: certificado VENCIDO!" -ForegroundColor Red
}
else {
    Write-Host "Certificado dentro da validade." -ForegroundColor Green
}

# 3) Carimbo
Write-Step "[3/3] Testando carimbo (decoded-stamps)..."
$html = '<html><body>teste serpro conexao</body></html>'
$sha = [System.Security.Cryptography.SHA256]::Create()
$hashBase64 = [Convert]::ToBase64String($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($html)))

$handler = New-Object System.Net.Http.HttpClientHandler
[void]$handler.ClientCertificates.Add($cert)
$stampClient = New-Object System.Net.Http.HttpClient($handler)
$stampClient.BaseAddress = [Uri]'https://gateway.apiserpro.serpro.gov.br'
$stampClient.Timeout = [TimeSpan]::FromSeconds(120)

$stampReq = New-Object System.Net.Http.HttpRequestMessage(
    [System.Net.Http.HttpMethod]::Post,
    '/apitimestamp/v1/decoded-stamps'
)
$stampReq.Headers.Authorization = New-Object System.Net.Http.Headers.AuthenticationHeaderValue('Bearer', $accessToken)
$stampReq.Content = New-Object System.Net.Http.StringContent(
    "{`"hash`":`"$hashBase64`"}",
    [Text.Encoding]::UTF8,
    'application/json'
)

$stampResp = $stampClient.SendAsync($stampReq).GetAwaiter().GetResult()
$stampBody = $stampResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()

Write-Host "Stamp HTTP: $([int]$stampResp.StatusCode) $($stampResp.ReasonPhrase)"
Write-Host "Stamp body: $stampBody"

if ($stampResp.IsSuccessStatusCode) {
    Write-Host ""
    Write-Host "RESULTADO: SERPRO OK - conexao e carimbo funcionando" -ForegroundColor Green
    exit 0
}

Write-Host ""
Write-Host "RESULTADO: SERPRO FALHOU no carimbo" -ForegroundColor Red
if ($stampBody -match '900908') {
    Write-Host "Dica: erro 900908 = assinatura da API Carimbo do Tempo inativa/inadimplente no portal Serpro." -ForegroundColor Yellow
}
exit 2
