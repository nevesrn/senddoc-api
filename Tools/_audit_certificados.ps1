# Audita lista CSV contra regras de certificado (delivered/open/click no JSON)
param(
    [string]$Csv = "$PSScriptRoot\_check_cert_json_result.csv",
    [string]$JsonDir = 'C:\ENTRADA\ENVIOS_HAPVIDA\GRAVALOGS\PROCESSADO\storage',
    [string]$Out = "$PSScriptRoot\_audit_certificados_planilha.csv",
    [string]$LogRoot = 'Z:\LogsSendgrid\2025'
)

$StatusNames = @{
    0  = 'standby'
    11 = 'processed'
    12 = 'delivered'
    13 = 'click'
    14 = 'open'
    23 = 'dropped'
}

function Get-CertEventsFromJson([string]$path) {
    if (-not (Test-Path $path)) { return $null, @(), @(), '' }
    try {
        $raw = Get-Content $path -Raw -Encoding UTF8
        $j = $raw | ConvertFrom-Json
        $carimbo = try { $j.timestamp.timestamp } catch { '' }
        $cert = @()
        $outros = @()
        foreach ($e in $j.eventos) {
            $ev = [string]$e.event
            if ($ev -match '^(?i)delivered|open|click$') { $cert += $ev.ToLowerInvariant() }
            elseif ($ev) { $outros += $ev.ToLowerInvariant() }
        }
        return $j, ($cert | Select-Object -Unique), ($outros | Select-Object -Unique), $carimbo
    }
    catch {
        return $null, @(), @(), ''
    }
}

function Get-MotivoNao {
    param(
        [bool]$jsonExists,
        [string[]]$certEv,
        [string[]]$outrosEv,
        [int?]$sqlStatus,
        [string]$logHint
    )
    if (-not $jsonExists) {
        return 'JSON local ausente (N{nu}.json); sem eventos para o CertificateService.'
    }
    if ($certEv.Count -gt 0) { return '' }
    $parts = @()
    if ($outrosEv -contains 'bounce') { $parts += 'SendGrid registrou bounce (e-mail nao entregue).' }
    if ($outrosEv -contains 'dropped') { $parts += 'SendGrid registrou dropped (mensagem descartada antes da entrega).' }
    if ($outrosEv -contains 'deferred') { $parts += 'Apenas deferred/processed, sem delivered/open/click.' }
    if ($outrosEv -contains 'processed' -and $parts.Count -eq 0) {
        $parts += 'Somente processed, sem prova de entrega (delivered/open/click).'
    }
    if ($outrosEv.Count -eq 0) {
        $parts += 'Array eventos vazio no JSON (JOIN desatualizado ou envio sem webhook).'
    }
    if ($sqlStatus -eq 12 -or $sqlStatus -eq 13 -or $sqlStatus -eq 14) {
        $parts += 'SQL indica entrega (StatusEnvio 12/13/14); corrigir JSON (--sync-blob) para certificar.'
    }
    elseif ($sqlStatus -eq 23) { $parts += 'SQL StatusEnvio=dropped (23), alinhado a nao certificavel.' }
    elseif ($sqlStatus -eq 11) { $parts += 'SQL StatusEnvio=processed (11), sem entrega confirmada.' }
    elseif ($sqlStatus -eq 0) { $parts += 'SQL StatusEnvio=standby (0), envio nao concluido ou sem eventos.' }
    if ($logHint) { $parts += "Log SendGrid: $logHint" }
    return ($parts -join ' ')
}

# Log hints conhecidos (analise previa)
$logHints = @{
    7335472 = '13/06/2025 bounce caixa cheia'
    7315052 = '05/06/2025 dropped'
    7315348 = '05/06/2025 dropped'
    7515605 = '13/08/2025 bounce caixa cheia Gmail'
    7521133 = '21/08/2025 bounce e-mail inexistente'
    7382918 = '01-02/07/2025 sem delivered nos backups consultados'
    7443153 = '31/07/2025 delivered no log; JSON pode precisar sync'
    7440960 = '31/07/2025 delivered no log; JSON pode precisar sync'
    7439919 = '31/07/2025 delivered no log; JSON pode precisar sync'
    7443000 = '31/07/2025 delivered no log; JSON pode precisar sync'
}

# SQL opcional
$sqlMap = @{}
$appsettings = Join-Path $PSScriptRoot '..\appsettings.json' | Resolve-Path -ErrorAction SilentlyContinue
if ($appsettings) {
    try {
        $cfg = Get-Content $appsettings.Path -Raw | ConvertFrom-Json
        $conn = $cfg.ConnectionStrings.DefaultConnection
        if ($conn) {
            Add-Type -AssemblyName 'Microsoft.Data.SqlClient' -ErrorAction SilentlyContinue
            if (-not ('Microsoft.Data.SqlClient.SqlConnection' -as [type])) {
                $dll = Get-ChildItem -Path (Join-Path $PSScriptRoot '..\bin') -Recurse -Filter 'Microsoft.Data.SqlClient.dll' -ErrorAction SilentlyContinue | Select-Object -First 1
                if ($dll) { Add-Type -Path $dll.FullName }
            }
        }
    }
    catch { }
}

$rows = Import-Csv -Path $Csv -Encoding UTF8
$outRows = @()

foreach ($r in $rows) {
    $nu = $r.Nu.Trim()
    $jp = Join-Path $JsonDir "N$nu.json"
    $exists = Test-Path $jp
    $j, $certEv, $outrosEv, $carimbo = Get-CertEventsFromJson $jp

    $pode = ($certEv.Count -gt 0)
    $acao = if ($pode) { 'Gerar certificado (CertificateService / batch --csv)' } else { 'Nao gerar' }

    $sqlStatus = $null
    $sqlLabel = ''
    if ($sqlMap.ContainsKey($nu)) {
        $sqlStatus = $sqlMap[$nu]
        $sqlLabel = if ($StatusNames.ContainsKey($sqlStatus)) { $StatusNames[$sqlStatus] } else { "status_$sqlStatus" }
    }

    $hint = if ($logHints.ContainsKey([int]$nu)) { $logHints[[int]$nu] } else { '' }
    $motivo = if ($pode) { '' } else { Get-MotivoNao -jsonExists $exists -certEv $certEv -outrosEv $outrosEv -sqlStatus $sqlStatus -logHint $hint }

    # Acao corretiva
    $correcao = ''
    if (-not $pode -and $exists -and ($sqlStatus -in 12, 13, 14)) {
        $correcao = 'Rodar NotificacaoCertificadoBatch com --sync-blob para injetar evento do SQL'
    }
    elseif (-not $pode -and -not $exists) {
        $correcao = 'Localizar JSON no blob NOTIFICACAO ou validar numero/remessa'
    }
    elseif (-not $pode -and ($outrosEv -contains 'bounce' -or $outrosEv -contains 'dropped')) {
        $correcao = 'Sem remedio para certificado de entrega; usar outro canal (ex. carta IN11) se aplicavel'
    }
    elseif (-not $pode -and $certEv.Count -eq 0 -and $hint -match 'delivered no log') {
        $correcao = 'Sync blob/SQL + revalidar JSON local'
    }

    $outRows += [PSCustomObject]@{
        Nu                 = $nu
        PodeCertificado    = if ($pode) { 'Sim' } else { 'Nao' }
        EventosCertificaveis = ($certEv -join ', ')
        OutrosEventosJson  = ($outrosEv -join ', ')
        JsonLocal          = if ($exists) { 'ok' } else { 'ausente' }
        CarimboJson        = $carimbo
        SqlStatusEnvio     = $sqlLabel
        MotivoSeNao        = $motivo
        AcaoSugerida       = $acao
        Correcao           = $correcao
    }
}

$outRows | Export-Csv -Path $Out -NoTypeInformation -Encoding UTF8
$sim = @($outRows | Where-Object PodeCertificado -eq 'Sim').Count
$nao = @($outRows | Where-Object PodeCertificado -eq 'Nao').Count
Write-Host "Planilha: $Out"
Write-Host "Total: $($outRows.Count) | Pode certificar: $sim | Nao pode: $nao"
