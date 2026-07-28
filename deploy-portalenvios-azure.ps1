# Prepara wwwroot + valida tamanho do pacote antes do Publish Azure (MSDeploy).
# Uso:
#   .\deploy-portalenvios-azure.ps1
#   Depois: Visual Studio > Publish > perfil "portalenvios - Web Deploy"
#
# Ou publicar direto (requer credencial Azure no perfil .pubxml.user):
#   .\deploy-portalenvios-azure.ps1 -MsDeploy

param(
    [switch]$SkipFrontendBuild,
    [switch]$MsDeploy
)

$ErrorActionPreference = "Stop"
$ApiRoot = $PSScriptRoot
$FrontendRoot = "C:\ENTRADA\PROGRAMAS\senddocfrontend-starter\senddocfrontend"
$WwwRoot = Join-Path $ApiRoot "wwwroot"
$Dist = Join-Path $FrontendRoot "dist"
$AssetsDir = Join-Path $WwwRoot "assets"
$PublishOut = Join-Path $ApiRoot "publish-out"
$Profile = "portalenvios - Web Deploy"

Write-Host "=== PortalEnvios - prepare Azure deploy ===" -ForegroundColor Cyan

if (-not $SkipFrontendBuild) {
    Write-Host "Building frontend..." -ForegroundColor Yellow
    Push-Location $FrontendRoot
    npm run build
    if ($LASTEXITCODE -ne 0) { Pop-Location; throw "npm run build failed" }
    Pop-Location
}

if (-not (Test-Path (Join-Path $Dist "index.html"))) {
    throw "dist/index.html not found. Run npm run build in senddocfrontend first."
}

# Remove bundles Vite antigos (acumulam a cada deploy e inflam o MSDeploy ~200MB+)
if (Test-Path $AssetsDir) {
    $before = (Get-ChildItem $AssetsDir -Recurse -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum
    $beforeMb = [math]::Round($before / 1MB, 1)
    Remove-Item $AssetsDir -Recurse -Force
    Write-Host ('Removed wwwroot/assets ({0} MB old bundles)' -f $beforeMb) -ForegroundColor DarkGray
}

Write-Host "Copying dist -> wwwroot (preserving wwwroot/resources)..." -ForegroundColor Yellow
Copy-Item -Path (Join-Path $Dist "*") -Destination $WwwRoot -Recurse -Force

Write-Host "Publishing API to $PublishOut ..." -ForegroundColor Yellow
if (Test-Path $PublishOut) { Remove-Item $PublishOut -Recurse -Force }
dotnet publish (Join-Path $ApiRoot "SendDoc.Api.csproj") -c Release -o $PublishOut
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

$total = (Get-ChildItem $PublishOut -Recurse -File | Measure-Object Length -Sum).Sum
$www = (Get-ChildItem (Join-Path $PublishOut "wwwroot") -Recurse -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum
$totalMb = [math]::Round($total / 1MB, 1)
$wwwMb = [math]::Round($www / 1MB, 1)
Write-Host ('Publish size: {0} MB (wwwroot: {1} MB)' -f $totalMb, $wwwMb) -ForegroundColor Green

if ($total -gt 180MB) {
    Write-Warning "Pacote > 180 MB - MSDeploy pode dar timeout. Verifique wwwroot/assets (deve ter so 1 JS + 1 CSS)."
}

if ($MsDeploy) {
    Write-Host "MSDeploy via dotnet publish profile..." -ForegroundColor Yellow
    dotnet publish (Join-Path $ApiRoot "SendDoc.Api.csproj") -c Release /p:PublishProfile="$Profile"
    if ($LASTEXITCODE -ne 0) { throw "Azure MSDeploy publish failed" }
    Write-Host "Deploy concluido." -ForegroundColor Green
} else {
    Write-Host ""
    Write-Host "Proximo passo: Visual Studio > Publish > '$Profile'" -ForegroundColor Cyan
    Write-Host "Se falhar de novo, veja DEPLOYMENT.md secao 'MSDeploy falhou'." -ForegroundColor Cyan
}
