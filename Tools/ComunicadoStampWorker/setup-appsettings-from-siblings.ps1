# Executar NO SRV-101 (ou via share) para gerar appsettings.local.json inicial.
# Reutiliza ConnectionStrings/AzureStorage do SequenceWorker e Serpro do HapvidaNotificacaoConsole.

$ErrorActionPreference = "Stop"

$DeployRoot = "C:\SendDocDeploy"
$DefaultCertName = "PRINTER SOLUCOES E SERVICOS DE ENTREGA E IMPRESSAO LTDA_32840085000102.pfx"
$Target = Join-Path $DeployRoot "ComunicadoStampWorker\appsettings.local.json"
$SeqConfig = Join-Path $DeployRoot "ComunicadoEspecialSequenceWorker\appsettings.local.json"
$HapConfig = Join-Path $DeployRoot "HapvidaNotificacaoConsole\appsettings.local.json"

if (Test-Path $Target) {
    Write-Host "Ja existe: $Target (nao sobrescreve)"
    exit 0
}

if (-not (Test-Path $SeqConfig)) {
    throw "Nao encontrado: $SeqConfig"
}

$seq = Get-Content $SeqConfig -Raw | ConvertFrom-Json
$hap = $null
if (Test-Path $HapConfig) {
    $hap = Get-Content $HapConfig -Raw | ConvertFrom-Json
}

$out = [ordered]@{
    ConnectionStrings = $seq.ConnectionStrings
    AzureStorage = $seq.AzureStorage
    SendGrid = @{ TemplateId = "" }
    Serpro = @{
            BasicAuth = [Environment]::GetEnvironmentVariable("SERPRO_BASIC_AUTH", "Machine")
            CertPath = $(if (Test-Path "C:\SendDocDeploy\resource\$DefaultCertName") {
                "C:\SendDocDeploy\resource\$DefaultCertName"
            } else {
                [Environment]::GetEnvironmentVariable("TIMESTAMP_CERT_PATH", "Machine")
            })
            CertPassword = [Environment]::GetEnvironmentVariable("TIMESTAMP_CERT_PASSWORD", "Machine")
            TimeoutSeconds = 180
            Retries = 3
        }
    ComunicadosEspeciaisImport = @{
        JoinBlobPrefix = "COMUNICADOS"
        StampBlobPrefix = "COMUNICADOS/IMPORT/STAMP"
        QueueDestPrefix = "FILA/"
        QueueSqlTable = "Email_Comunicado"
    }
    ComunicadosEspeciaisStamp = @{
        PollSeconds = 30
        BatchSize = 10
        DelayBetweenRowsMs = 500
        DryRun = $false
    }
}

# TemplateId: tentar appsettings.json do stamp worker ou sequence appsettings.local SendGrid
$stampBase = Join-Path $DeployRoot "ComunicadoStampWorker\appsettings.example.json"
if (Test-Path $stampBase) {
    $ex = Get-Content $stampBase -Raw | ConvertFrom-Json
    if ($ex.SendGrid -and $ex.SendGrid.TemplateId) {
        $out.SendGrid.TemplateId = $ex.SendGrid.TemplateId
    }
}
if (-not $out.SendGrid.TemplateId -and $seq.SendGrid -and $seq.SendGrid.TemplateId) {
    $out.SendGrid.TemplateId = $seq.SendGrid.TemplateId
}

$json = $out | ConvertTo-Json -Depth 6
Set-Content -Path $Target -Value $json -Encoding UTF8
Write-Host "Criado: $Target"
Write-Host "SendGrid:TemplateId e opcional neste worker."
Write-Host "Proximo passo: finish-setup.ps1 (preenche Serpro via env e reinicia servico)"
