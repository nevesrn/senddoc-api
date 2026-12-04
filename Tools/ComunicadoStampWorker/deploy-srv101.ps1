# Publica ComunicadoStampWorker em \\192.168.18.101\SendDocDeploy\ComunicadoStampWorker
# Uso (maquina de build com acesso ao share):
#   powershell -ExecutionPolicy Bypass -File deploy-srv101.ps1
#   powershell -ExecutionPolicy Bypass -File deploy-srv101.ps1 -InstallService
#
# No SRV-101 (primeira vez): copie appsettings.example.json -> appsettings.local.json
# e preencha segredos (mesmo padrao do HapvidaNotificacaoConsole / SequenceWorker).

param(
    [switch]$InstallService
)

$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Project = Join-Path $Root "ComunicadoStampWorker.csproj"
$PublishDir = "C:\ENTRADA\PROGRAMAS\_publish\ComunicadoStampWorker"
$Remote = "\\192.168.18.101\SendDocDeploy\ComunicadoStampWorker"

if (Test-Path $PublishDir) {
    Remove-Item $PublishDir -Recurse -Force -ErrorAction SilentlyContinue
}
New-Item -ItemType Directory -Path $PublishDir -Force | Out-Null

Write-Host "Publicando Release..."
dotnet publish $Project -c Release -o $PublishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish falhou" }

Write-Host "Destino: $Remote"
if (-not (Test-Path $Remote)) {
    New-Item -ItemType Directory -Path $Remote -Force | Out-Null
}

Write-Host "Copiando binarios (preserva appsettings.local.json e logs)..."
robocopy $PublishDir $Remote /MIR /XF appsettings.local.json appsettings.local.json.bak service.out.log service.err.log /XD publish /NFL /NDL /NJH /NJS /nc /ns /np
if ($LASTEXITCODE -ge 8) { throw "robocopy falhou com codigo $LASTEXITCODE" }

Get-ChildItem $Root -Filter "*.ps1" | ForEach-Object {
    Copy-Item $_.FullName (Join-Path $Remote $_.Name) -Force
}

$localConfig = Join-Path $Remote "appsettings.local.json"
if (-not (Test-Path $localConfig)) {
    Write-Warning "appsettings.local.json nao existe no servidor. Crie a partir de appsettings.example.json antes de iniciar o servico."
}

Write-Host ""
Write-Host "OK - arquivos copiados para $Remote"
Write-Host ""
Write-Host "Proximos passos no SRV-101:"
Write-Host '  1) Se primeira vez: appsettings.local.json com ConnectionStrings, AzureStorage, Serpro e SendGrid TemplateId'
Write-Host '  2) Certificado .pfx acessivel no caminho Serpro:CertPath'
Write-Host '  3) Instalar/iniciar servico:'
Write-Host '     powershell -ExecutionPolicy Bypass -File C:\SendDocDeploy\ComunicadoStampWorker\install-service.ps1'

if ($InstallService) {
    Write-Host ""
    Write-Host 'Instalacao remota: execute install-service.ps1 no SRV-101 como Administrador.'
}
