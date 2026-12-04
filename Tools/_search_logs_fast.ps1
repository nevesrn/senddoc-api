$root = 'Z:\LogsSendgrid\2025'
$storage = 'C:\ENTRADA\ENVIOS_HAPVIDA\GRAVALOGS\PROCESSADO\storage'

# nu -> arquivos log provaveis (MMYYYY folder + dias)
$map = @{
  7335472 = @('062025\logSendGrid13062025.txt')
  7315348 = @('062025\logSendGrid05062025.txt')
  7315052 = @('062025\logSendGrid05062025.txt')
  7382918 = @('072025\logSendGrid01072025.txt','072025\logSendGrid02072025.txt')
  7443153 = @('072025\logSendGrid31072025.txt')
  7440960 = @('072025\logSendGrid31072025.txt')
  7439919 = @('072025\logSendGrid31072025.txt')
  7443000 = @('072025\logSendGrid31072025.txt')
  7515605 = @('082025\logSendGrid13082025.txt')
  7521133 = @('082025\logSendGrid21082025.txt')
}
$missing = @(6958522,6964958,6903611,6903026,6988955,6981221,6927365,6950666,6939426)

function FmtUnix($ts) {
  try { return ([DateTimeOffset]::FromUnixTimeSeconds([long]$ts).ToOffset([TimeSpan]::FromHours(-3))).ToString('yyyy-MM-dd HH:mm:ss') } catch { return '' }
}

function Extract-Events($path, $id) {
  $needle = "N$id"
  $hits = @{}
  if (-not (Test-Path $path)) { return $hits, 'arquivo_ausente' }
  $sr = [System.IO.File]::OpenText($path)
  try {
    while ($null -ne ($line = $sr.ReadLine())) {
      if ($line.IndexOf($needle, [StringComparison]::OrdinalIgnoreCase) -lt 0) { continue }
      $chunks = $line -split '(?<=\})\s*,\s*(?=\{)'
      foreach ($c in $chunks) {
        if ($c.IndexOf($needle, [StringComparison]::OrdinalIgnoreCase) -lt 0) { continue }
        if ($c -notmatch '"event"\s*:\s*"([^"]+)"') { continue }
        $ev = $Matches[1].ToLowerInvariant()
        $ts = if ($c -match '"timestamp"\s*:\s*(\d+)') { FmtUnix $Matches[1] } else { '' }
        $hits["$ev@$ts"] = 1
      }
    }
  } finally { $sr.Close() }
  return $hits, (Split-Path $path -Leaf)
}

Write-Output '=== Analise JSON x backup Z:\LogsSendgrid\2025 ==='
Write-Output ''

foreach ($id in ($map.Keys | Sort-Object)) {
  $jp = Join-Path $storage "N$id.json"
  $jsonEv = @()
  $carimbo = $doc = ''
  if (Test-Path $jp) {
    $j = Get-Content $jp -Raw | ConvertFrom-Json
    $carimbo = $j.timestamp.timestamp
    try { $doc = $j.notificacao.personalizations[0].dynamic_template_data.CAMPO06 } catch {}
    foreach ($e in $j.eventos) { $jsonEv += "{0}@{1}" -f $e.event, (FmtUnix $e.timestamp) }
  }
  $allLog = @{}
  $files = @()
  foreach ($rel in $map[$id]) {
    $p = Join-Path $root $rel
    $h, $fn = Extract-Events $p $id
    $files += $fn
    foreach ($k in $h.Keys) { $allLog[$k] = 1 }
  }
  $logList = ($allLog.Keys | Sort-Object) -join '; '
  $jsonList = ($jsonEv -join '; ')
  Write-Output "N$id"
  Write-Output "  Doc: $doc | Carimbo: $carimbo"
  Write-Output "  JSON: [$jsonList]"
  Write-Output "  Log ($($files -join ', ')): [$logList]"
  $cert = 'delivered','open','click'
  $jOk = @($jsonEv | Where-Object { $_ -match 'delivered|open|click' }).Count -gt 0
  $lOk = @($allLog.Keys | Where-Object { $_ -match 'delivered|open|click' }).Count -gt 0
  if ($lOk -and -not $jOk) { Write-Output '  >> JOIN desatualizado: log tem certificavel, JSON nao' }
  elseif (-not $lOk -and -not $jOk) { Write-Output '  >> Sem entrega comprovada (log + JSON)' }
  elseif ($lOk -and $jOk) { Write-Output '  >> Alinhado (certificavel)' }
  Write-Output ''
}

Write-Output '=== Sem JSON local — busca em todos meses 2025 (pode demorar) ==='
$months = Get-ChildItem $root -Directory | Select-Object -ExpandProperty Name
foreach ($id in $missing) {
  $needle = "N$id"
  $found = @{}
  foreach ($m in $months) {
    $dir = Join-Path $root $m
    Get-ChildItem $dir -Filter 'logSendGrid*.txt' -File | ForEach-Object {
      Select-String -Path $_.FullName -Pattern $needle -SimpleMatch -ErrorAction SilentlyContinue | Select-Object -First 1 | ForEach-Object {
        $found[$_.Filename] = $m
      }
    }
    if ($found.Count -gt 0) { break }
  }
  if ($found.Count -eq 0) { Write-Output "N$id : nao encontrado em logSendGrid 2025" }
  else {
    $f = ($found.Keys | Select-Object -First 1)
    $p = Join-Path $root (Join-Path $found[$f] $f)
    $h, $null = Extract-Events $p $id
    Write-Output "N$id : $($found[$f])\$f => [$($h.Keys -join '; ')]"
  }
}
