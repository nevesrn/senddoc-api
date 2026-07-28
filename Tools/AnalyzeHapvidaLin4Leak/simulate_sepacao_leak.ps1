# Full SEPACAO simulation: detect cross-record line-4 contamination in output
param(
    [string]$Path = "c:\ENTRADA\PRODUCAO\06 2026\TESTES HAPVIDA\H.FI.BI.CO.5838874_COP_V10.07_EMAIL.TXT"
)

function Mid([string]$s, [int]$start1, [int]$len) {
    $i = $start1 - 1
    if ($i -ge $s.Length) { return "" }
    return $s.Substring($i, [Math]::Min($len, $s.Length - $i))
}

function Should-SkipLin4([string]$line) {
    return (Mid $line 155 2) -eq '03' -and (Mid $line 235 8) -eq '00001000' -and (Mid $line 125 10) -eq '0000000000'
}

function Flush-Lin4([string]$monta, [System.Collections.Generic.List[object]]$buf4, [System.Collections.Generic.List[object]]$bufJ) {
    foreach ($item in $buf4) {
        $lin4 = $item.Text
        $cod = $item.Cod
        $matchedJ = $bufJ | Where-Object { $_.Cod -eq $cod }
        if ($matchedJ.Count -eq 0) {
            $monta += $lin4 + "`r`n"
        } else {
            # simplified: append merged first J only (enough for leak detection)
            $monta += (Mid $lin4 1 164) + (Mid $matchedJ[0].Text 46 70).PadRight(111).Substring(0,111) + (Mid $lin4 235 22) + "`r`n"
        }
    }
    return $monta
}

function Count-Lin4InMonta([string]$monta) {
    $n = 0
    foreach ($l in ($monta -split "`r`n")) {
        if ($l.Length -gt 0 -and $l[0] -eq '4') { $n++ }
    }
    return $n
}

$enc = [System.Text.Encoding]::GetEncoding(1252)
$reader = [System.IO.StreamReader]::new($Path, $enc)

$priImp = $false
$existe4 = $false
$monta = ""
$buf4 = [System.Collections.Generic.List[object]]::new()
$bufJ = [System.Collections.Generic.List[object]]::new()

$rawL4 = 0
$curName = ""; $curObrig = ""; $curLine2 = 0
$records = [System.Collections.Generic.List[object]]::new()
$leaks = [System.Collections.Generic.List[object]]::new()
$line1Bad = [System.Collections.Generic.List[object]]::new()

$totalLines = 0
while ($null -ne ($txt = $reader.ReadLine())) {
    $totalLines++
    if ([string]::IsNullOrEmpty($txt)) { continue }
    $t = $txt[0]

    if ($t -eq '2') {
        if ($priImp) {
            if ($existe4) {
                $monta = Flush-Lin4 $monta $buf4 $bufJ
                $existe4 = $false
            }
            $buf4.Clear(); $bufJ.Clear()

            $outL4 = Count-Lin4InMonta $monta
            $records.Add([pscustomobject]@{
                Line2   = $curLine2
                Name    = $curName
                Obrig   = $curObrig
                RawL4   = $rawL4
                OutL4   = $outL4
                Delta   = $outL4 - $rawL4
            }) | Out-Null

            if ($outL4 -gt $rawL4) {
                $leaks.Add([pscustomobject]@{
                    Line2 = $curLine2; Name = $curName; Obrig = $curObrig
                    RawL4 = $rawL4; OutL4 = $outL4; Extra = ($outL4 - $rawL4)
                }) | Out-Null
            }
        }

        $curLine2 = $totalLines
        $curName = (Mid $txt 69 36).Trim()
        $curObrig = ""
        $rawL4 = 0
        $priImp = $true
        $monta = $txt + "`r`n"
    }
    elseif ($priImp) {
        switch ($t) {
            '1' {
                $curObrig = (Mid $txt 63 15).Trim()
                if ($txt.Length -ne 77 -and $txt.Length -lt 78) {
                    $line1Bad.Add([pscustomobject]@{ Line = $totalLines; Len = $txt.Length; Name = $curName; Obrig = $curObrig }) | Out-Null
                }
                $monta += $txt + "`r`n"
            }
            '4' {
                if (-not (Should-SkipLin4 $txt)) {
                    $rawL4++
                    $buf4.Add([pscustomobject]@{ Cod = (Mid $txt 2 14); Text = $txt }) | Out-Null
                    $existe4 = $true
                }
            }
            'J' {
                $bufJ.Add([pscustomobject]@{ Cod = (Mid $txt 2 14); Text = $txt }) | Out-Null
            }
            default { $monta += $txt + "`r`n" }
        }
    }
}
$reader.Close()

# EOF flush
if ($priImp) {
    if ($existe4) { $monta = Flush-Lin4 $monta $buf4 $bufJ }
    $outL4 = Count-Lin4InMonta $monta
    $records.Add([pscustomobject]@{
        Line2 = $curLine2; Name = $curName; Obrig = $curObrig
        RawL4 = $rawL4; OutL4 = $outL4; Delta = ($outL4 - $rawL4)
    }) | Out-Null
    if ($outL4 -gt $rawL4) {
        $leaks.Add([pscustomobject]@{
            Line2 = $curLine2; Name = $curName; Obrig = $curObrig
            RawL4 = $rawL4; OutL4 = $outL4; Extra = ($outL4 - $rawL4)
        }) | Out-Null
    }
}

Write-Output "=== SIMULACAO SEPACAO (5838874) ==="
Write-Output "Linhas: $totalLines | Registros: $($records.Count)"
Write-Output ""
Write-Output "=== Vazamento simulado (OutL4 > RawL4): $($leaks.Count) ==="
$leaks | Select-Object -First 30 | Format-Table -AutoSize | Out-String | Write-Output

Write-Output "=== Registros RawL4=0 mas OutL4>0 ==="
$records | Where-Object { $_.RawL4 -eq 0 -and $_.OutL4 -gt 0 } | Format-Table -AutoSize | Out-String | Write-Output

Write-Output "=== Registros RawL4>0 mas OutL4=0 (linha 4 perdida) ==="
$records | Where-Object { $_.RawL4 -gt 0 -and $_.OutL4 -eq 0 } | Select-Object -First 20 | Format-Table -AutoSize | Out-String | Write-Output

Write-Output "=== Linha 1 com tamanho != 77 (risco alinhamento): $($line1Bad.Count) ==="
$line1Bad | Select-Object -First 20 | Format-Table -AutoSize | Out-String | Write-Output

# Neighbors of no-lin4 records
$noL4 = $records | Where-Object { $_.RawL4 -eq 0 }
Write-Output "=== Vizinhos dos $($noL4.Count) registros sem linha 4 no bruto ==="
foreach ($r in $noL4) {
    $idx = [array]::IndexOf($records.ToArray(), $r)
    $prev = if ($idx -gt 0) { $records[$idx-1] } else { $null }
    $next = if ($idx -lt ($records.Count-1)) { $records[$idx+1] } else { $null }
    Write-Output "--- $($r.Name) | obr=$($r.Obrig) | L2@$($r.Line2) | raw=$($r.RawL4) out=$($r.OutL4) ---"
    if ($prev) { Write-Output ("  ANTERIOR: {0} | obr={1} | raw={2} out={3}" -f $prev.Name, $prev.Obrig, $prev.RawL4, $prev.OutL4) }
    if ($next) { Write-Output ("  PROXIMO:  {0} | obr={1} | raw={2} out={3}" -f $next.Name, $next.Obrig, $next.RawL4, $next.OutL4) }
}
