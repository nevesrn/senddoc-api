$ErrorActionPreference = 'SilentlyContinue'
$root = 'Z:\LogsSendgrid\2025'
$storage = 'C:\ENTRADA\ENVIOS_HAPVIDA\GRAVALOGS\PROCESSADO\storage'
$ids = @(7335472,7443153,7382918,7315348,7315052,6958522,6964958,6903611,6903026,6988955,6981221,7515605,7440960,7439919,7521133,6927365,6950666,6939426,7443000)

function FmtUnix($ts) {
  try {
    $n = [long]$ts
    return ([DateTimeOffset]::FromUnixTimeSeconds($n).ToOffset([TimeSpan]::FromHours(-3))).ToString('yyyy-MM-dd HH:mm:ss')
  } catch { return '' }
}

function Get-RefDate($id) {
  $p = Join-Path $storage "N$id.json"
  if (-not (Test-Path $p)) { return $null }
  $j = Get-Content $p -Raw | ConvertFrom-Json
  $s = [string]$j.timestamp.timestamp
  if ($s -match '(\d{2})-(\w{3})-(\d{4})') {
    $months = @{ Jan=1;Feb=2;Mar=3;Apr=4;May=5;Jun=6;Jul=7;Aug=8;Sep=9;Oct=10;Nov=11;Dec=12 }
    $m = $months[$Matches[2]]
    if ($m) { return Get-Date -Year ([int]$Matches[3]) -Month $m -Day ([int]$Matches[1]) }
  }
  return $null
}

function Get-MonthFolder($dt) {
  if (-not $dt) { return @() }
  $mm = '{0:D2}{1}' -f $dt.Month, $dt.Year
  return @($mm)
}

# nu -> log do dia (analise previa; evita varrer mes inteiro)
$logByDay = @{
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

function Parse-EventsFromLine($line, $needle) {
  $events = @()
  if ($line -notlike "*$needle*") { return $events }
  # line may contain multiple JSON objects separated by comma newline
  $parts = $line -split '(?<=\})\s*,\s*(?=\{)'
  foreach ($part in $parts) {
    if ($part -notlike "*$needle*") { continue }
    try {
      $o = $part.Trim().TrimStart(',').TrimEnd(',') | ConvertFrom-Json
      if ($o.X_Id_Message -like "*$needle*" -or $part -like "*N$needle*") {
        $events += [pscustomobject]@{
          Event = $o.event
          Ts = FmtUnix $o.timestamp
          Email = $o.email
        }
      }
    } catch {}
  }
  return $events
}

Write-Output '=== Cruzamento JSON x LogsSendgrid 2025 ==='
Write-Output ''

foreach ($id in $ids) {
  $needle = "N$id"
  $ref = Get-RefDate $id
  $refStr = if ($ref) { $ref.ToString('yyyy-MM-dd') } else { '?' }
  Write-Output "--- $needle (ref carimbo ~ $refStr) ---"

  $jsonEv = @()
  $jp = Join-Path $storage "$needle.json"
  if (Test-Path $jp) {
    $j = Get-Content $jp -Raw | ConvertFrom-Json
    foreach ($e in $j.eventos) {
      $jsonEv += "{0}@{1}" -f $e.event, (FmtUnix $e.timestamp)
    }
    Write-Output ("JSON eventos: [{0}]" -f (($jsonEv) -join '; '))
  } else {
    Write-Output 'JSON: ausente em storage'
  }

  $logHits = @{}
  $filesScanned = 0
  $explicit = $logByDay[$id]
  if ($explicit) {
    foreach ($rel in $explicit) {
      $f = Join-Path $root $rel
      if (-not (Test-Path $f)) { continue }
      $filesScanned++
      $sr = [System.IO.File]::OpenText($f)
      try {
        while ($null -ne ($line = $sr.ReadLine())) {
          if ($line.IndexOf($needle, [StringComparison]::OrdinalIgnoreCase) -lt 0) { continue }
          foreach ($ev in (Parse-EventsFromLine $line $id)) {
            $key = "$($ev.Event)|$($ev.Ts)"
            if (-not $logHits.ContainsKey($key)) { $logHits[$key] = $ev }
          }
        }
      } finally { $sr.Close() }
    }
  }
  $folders = Get-MonthFolder $ref
  if (-not $explicit) {
    if ($folders.Count -eq 0) {
      Write-Output 'Logs: omitido (sem JSON/carimbo — busca em 5 meses levaria horas; validar remessa ou SQL)'
      Write-Output ''
      continue
    }
  }
  if (-not $explicit) { foreach ($mf in $folders) {
    $dir = Join-Path $root $mf
    if (-not (Test-Path $dir)) { continue }
    $files = Get-ChildItem $dir -Filter 'logSendGrid*.txt' -File -ErrorAction SilentlyContinue
    if ($ref) {
      $from = $ref.AddDays(-2)
      $to = $ref.AddDays(2)
      $files = $files | Where-Object {
        if ($_.Name -match 'logSendGrid(\d{2})(\d{2})(\d{4})\.txt') {
          $fd = Get-Date -Year ([int]$Matches[3]) -Month ([int]$Matches[2]) -Day ([int]$Matches[1])
          $fd -ge $from -and $fd -le $to
        } else { $true }
      }
    }
    foreach ($f in $files) {
      $filesScanned++
      Select-String -Path $f.FullName -Pattern $needle -SimpleMatch -ErrorAction SilentlyContinue | ForEach-Object {
        foreach ($ev in (Parse-EventsFromLine $_.Line $id)) {
          $key = "$($ev.Event)|$($ev.Ts)"
          if (-not $logHits.ContainsKey($key)) {
            $logHits[$key] = $ev
          }
        }
      }
    }
  } }

  if ($logHits.Count -eq 0) {
    Write-Output ("Logs: nenhum hit em {0} arquivo(s) (pastas: {1})" -f $filesScanned, ($folders -join ','))
  } else {
    $sorted = $logHits.Values | Sort-Object Ts
    $logStr = ($sorted | ForEach-Object { "{0}@{1}" -f $_.Event, $_.Ts }) -join '; '
    Write-Output ("Logs SendGrid ({0} arqs): [{1}]" -f $filesScanned, $logStr)
    $cert = @('delivered','open','click')
    $logCert = @($sorted | Where-Object { $cert -contains $_.Event.ToLower() })
    $jsonCert = @($jsonEv | Where-Object { $_ -match 'delivered|open|click' })
    if ($logCert.Count -gt 0 -and $jsonCert.Count -eq 0) {
      Write-Output '>>> DIVERGENCIA: log tem evento certificavel, JSON nao (JOIN desatualizado?)'
    } elseif ($logCert.Count -eq 0 -and $jsonCert.Count -eq 0) {
      Write-Output '>>> Sem delivered/open/click nem no log do periodo'
    } elseif ($logCert.Count -gt 0 -and $jsonCert.Count -gt 0) {
      Write-Output '>>> OK: certificavel no log e no JSON'
    }
  }
  Write-Output ''
}
