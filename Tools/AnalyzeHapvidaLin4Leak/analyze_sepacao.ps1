# SEPACAO-accurate analysis: record integrity + line 4 buffer simulation
param(
    [string]$Path = "c:\ENTRADA\PRODUCAO\06 2026\TESTES HAPVIDA\H.FI.BI.CO.5838874_COP_V10.07_EMAIL.TXT",
    [int]$MaxReport = 40
)

function Mid([string]$s, [int]$start1, [int]$len) {
    $i = $start1 - 1
    if ($i -ge $s.Length) { return "" }
    $take = [Math]::Min($len, $s.Length - $i)
    return $s.Substring($i, $take)
}

$enc = [System.Text.Encoding]::GetEncoding(1252)
$reader = [System.IO.StreamReader]::new($Path, $enc)

$totalLines = 0
$totalRec = 0
$structErrors = [System.Collections.Generic.List[object]]::new()
$noLin4 = [System.Collections.Generic.List[object]]::new()
$multiLin4Cod = [System.Collections.Generic.List[object]]::new()

# record state
$inRec = $false
$r2 = 0; $rName = ""; $rObrig = ""; $rEmail = ""
$phase = ""  # after 2: need 1, A, then body
$lin4Lines = [System.Collections.Generic.List[int]]::new()
$lin4Cods = [System.Collections.Generic.HashSet[string]]::new()
$linJCount = 0
$hasA = $false

# SEPACAO buffer simulation
$buf4 = [System.Collections.Generic.List[object]]::new()
$bufJ = [System.Collections.Generic.List[object]]::new()
$prevR = $null
$flushLog = [System.Collections.Generic.List[object]]::new()

function New-RecSnapshot($line2, $name, $obrig, $email, $l4, $jCount) {
    return [pscustomobject]@{ Line2 = $line2; Name = $name; Obrig = $obrig; Email = $email; L4Count = $l4.Count; JCount = $jCount; L4Lines = ($l4 -join ',') }
}

while ($null -ne ($line = $reader.ReadLine())) {
    $totalLines++
    if ([string]::IsNullOrEmpty($line)) { continue }
    $t = $line[0]

    if ($t -eq '2') {
        # flush previous buffer (SEPACAO)
        if ($null -ne $prevR -and ($buf4.Count -gt 0 -or $bufJ.Count -gt 0)) {
            $orphanJ = @()
            foreach ($j in $bufJ) {
                $match = $buf4 | Where-Object { $_.Cod -eq $j.Cod }
                if (-not $match) { $orphanJ += $j }
            }
            if ($orphanJ.Count -gt 0) {
                $flushLog.Add([pscustomobject]@{
                    FlushLine = $totalLines
                    PrevName  = $prevR.Name
                    PrevObrig = $prevR.Obrig
                    PrevLine2 = $prevR.Line2
                    L4Count   = $buf4.Count
                    JCount    = $bufJ.Count
                    OrphanJ   = $orphanJ.Count
                    L4LineNos = ($buf4 | ForEach-Object { $_.Line }) -join ','
                }) | Out-Null
            }
        }

        if ($inRec) {
            if ($lin4Lines.Count -eq 0) {
                $noLin4.Add([pscustomobject]@{ Line2 = $r2; Name = $rName; Obrig = $rObrig; Email = $rEmail; EndLine = $totalLines - 1 }) | Out-Null
            }
            if ($lin4Cods.Count -gt 1) {
                $multiLin4Cod.Add([pscustomobject]@{ Line2 = $r2; Name = $rName; Obrig = $rObrig; CodCount = $lin4Cods.Count }) | Out-Null
            }
            if (-not $hasA) {
                $structErrors.Add([pscustomobject]@{ Line = $r2; Type = 'SEM_LINHA_A'; Name = $rName; Obrig = $rObrig }) | Out-Null
            }
        }

        $prevR = New-RecSnapshot $r2 $rName $rObrig $rEmail $lin4Lines $linJCount
        $buf4 = [System.Collections.Generic.List[object]]::new()
        $bufJ = [System.Collections.Generic.List[object]]::new()

        $totalRec++
        $inRec = $true
        $r2 = $totalLines
        $rName = (Mid $line 69 36).Trim()
        $rObrig = ""
        $rEmail = ""
        $phase = "need1"
        $lin4Lines = [System.Collections.Generic.List[int]]::new()
        $lin4Cods = [System.Collections.Generic.HashSet[string]]::new()
        $linJCount = 0
        $hasA = $false
    }
    elseif ($inRec) {
        switch ($t) {
            '1' {
                if ($phase -eq 'need1') { $phase = 'needA' }
                else { $structErrors.Add([pscustomobject]@{ Line = $totalLines; Type = 'LINHA1_FORA_ORDEM'; Name = $rName; Phase = $phase }) | Out-Null }
                $rObrig = (Mid $line 63 15).Trim()
                $rEmail = (Mid $line 3 60).Trim()
            }
            'A' {
                if ($phase -ne 'needA' -and $phase -ne 'body') {
                    $structErrors.Add([pscustomobject]@{ Line = $totalLines; Type = 'LINHA_A_FORA_ORDEM'; Name = $rName; Phase = $phase }) | Out-Null
                }
                $phase = 'body'
                $hasA = $true
            }
            '4' {
                if ($phase -eq 'need1' -or $phase -eq 'needA') {
                    $structErrors.Add([pscustomobject]@{ Line = $totalLines; Type = 'LINHA4_ANTES_A'; Name = $rName; Obrig = $rObrig; Phase = $phase }) | Out-Null
                }
                $cod = Mid $line 2 14
                $skip = $false
                if ((Mid $line 155 2) -eq '03' -and (Mid $line 235 8) -eq '00001000' -and (Mid $line 125 10) -eq '0000000000') { $skip = $true }
                if (-not $skip) {
                    $lin4Lines.Add($totalLines) | Out-Null
                    [void]$lin4Cods.Add($cod)
                    $buf4.Add([pscustomobject]@{ Line = $totalLines; Cod = $cod; Preview = (Mid $line 115 49).Trim() }) | Out-Null
                }
            }
            'J' {
                $cod = Mid $line 2 14
                $bufJ.Add([pscustomobject]@{ Line = $totalLines; Cod = $cod; Text = (Mid $line 46 70).Trim() }) | Out-Null
                $linJCount++
            }
            default { if ($phase -eq 'need1' -or $phase -eq 'needA') { $phase = 'body' } }
        }
    }

    if ($totalLines % 300000 -eq 0) { Write-Output "... $totalLines" }
}
$reader.Close()

Write-Output "=== ARQUIVO ==="
Write-Output "Linhas: $totalLines | Registros (tipo 2): $totalRec"
Write-Output ""

Write-Output "=== Registros SEM linha 4 ($($noLin4.Count)) ==="
$noLin4 | Format-Table -AutoSize | Out-String | Write-Output

Write-Output "=== Erros estrutura (linha 4 antes de A, etc) ($($structErrors.Count)) ==="
$structErrors | Select-Object -First $MaxReport | Format-Table -AutoSize | Out-String | Write-Output

Write-Output "=== Flush SEPACAO: linha J sem linha 4 correspondente (codLin4) ($($flushLog.Count)) ==="
$flushLog | Select-Object -First $MaxReport | Format-Table -AutoSize | Out-String | Write-Output

Write-Output "=== Registros com multiplos codLin4 (planos) - normal familia ($($multiLin4Cod.Count)) ==="

# Find line 4 lines that appear OUTSIDE their record window (after next tipo 2)
Write-Output "=== Scan: linha 4 FISICAMENTE depois do proximo tipo 2 (vazamento no TXT) ==="
$reader2 = [System.IO.StreamReader]::new($Path, $enc)
$cur2 = 0; $next2 = 0; $leaks = [System.Collections.Generic.List[object]]::new()
$lineNos2 = [System.Collections.Generic.List[int]]::new()
$ln = 0
while ($null -ne ($line = $reader2.ReadLine())) {
    $ln++
    if ($line.Length -gt 0 -and $line[0] -eq '2') { $lineNos2.Add($ln) | Out-Null }
}
$reader2.Close()
for ($i = 0; $i -lt $lineNos2.Count - 1; $i++) {
    $start = $lineNos2[$i]
    $end = $lineNos2[$i + 1]
    # any tipo 4 between end and next content? actually record is [start, end)
}
# simpler: read and track if we see 4 when phase is need1 on NEW record
$reader3 = [System.IO.StreamReader]::new($Path, $enc)
$ln = 0; $phase3 = ""; $name3 = ""; $obrig3 = ""
while ($null -ne ($line = $reader3.ReadLine())) {
    $ln++
    if ([string]::IsNullOrEmpty($line)) { continue }
    $t = $line[0]
    if ($t -eq '2') { $phase3 = 'need1'; $name3 = (Mid $line 69 36).Trim(); $obrig3 = "" }
    elseif ($t -eq '1' -and $phase3 -eq 'need1') { $phase3 = 'needA'; $obrig3 = (Mid $line 63 15).Trim() }
    elseif ($t -eq 'A') { $phase3 = 'body' }
    elseif ($t -eq '4' -and ($phase3 -eq 'need1' -or $phase3 -eq 'needA')) {
        $leaks.Add([pscustomobject]@{ Line = $ln; Name = $name3; Obrig = $obrig3; Phase = $phase3; Cod = (Mid $line 2 14) }) | Out-Null
    }
}
$reader3.Close()
Write-Output "Linha 4 antes linha A no MESMO registro (SEPACAO inclui no buffer errado): $($leaks.Count)"
$leaks | Select-Object -First $MaxReport | Format-Table -AutoSize | Out-String | Write-Output

# Sample first record in detail
Write-Output "=== Primeiro registro (linhas 1-20) ==="
$head = Get-Content $Path -Encoding Default -TotalCount 20
$n = 0
foreach ($h in $head) { $n++; $p = if ($h.Length -gt 0) { $h[0] } else { '?' }; Write-Output ("{0,4} tipo={1} len={2} {3}" -f $n, $p, $h.Length, $h.Substring(0, [Math]::Min(90, $h.Length))) }
