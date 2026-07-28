# Analyze Hapvida bulk TXT for line-4 record boundary issues (SEPACAO simulation)
param(
    [string]$Path = "c:\ENTRADA\PRODUCAO\06 2026\TESTES HAPVIDA\H.FI.BI.CO.5838874_COP_V10.07_EMAIL.TXT",
    [int]$MaxReport = 30
)

function Mid([string]$s, [int]$start1, [int]$len) {
    $i = $start1 - 1
    if ($i -ge $s.Length) { return "" }
    $take = [Math]::Min($len, $s.Length - $i)
    return $s.Substring($i, $take)
}

function Test-Email([string]$e) {
    $e = $e.Trim()
    return ($e -match '^[^@\s]+@[^@\s]+\.[^@\s]+$')
}

if (-not (Test-Path $Path)) { Write-Error "Not found: $Path"; exit 1 }
$fi = Get-Item $Path
Write-Output "File: $Path"
Write-Output "Size: $($fi.Length) bytes ($([math]::Round($fi.Length/1MB, 2)) MB)"
Write-Output ""

$enc = [System.Text.Encoding]::GetEncoding(1252)
$reader = [System.IO.StreamReader]::new($Path, $enc)

$totalLines = 0
$totalRec = 0
$recWith4 = 0
$recWithout4 = 0
$priImp = $false

# current record
$recLine2 = 0
$recName = ""
$recObrig = ""
$recLin4 = [System.Collections.Generic.List[object]]::new()

# previous (for flush)
$prevObrig = ""
$prevName = ""
$prevLine2 = 0
$prevLin4 = [System.Collections.Generic.List[object]]::new()
$prevSaida = $false

$mismatch = [System.Collections.Generic.List[object]]::new()
$orphanFlush = [System.Collections.Generic.List[object]]::new()
$filteredEmpty = 0
$lin4Counts = [System.Collections.Generic.List[int]]::new()

while ($null -ne ($line = $reader.ReadLine())) {
    $totalLines++
    if ([string]::IsNullOrEmpty($line)) { continue }
    $teste = $line[0]

    if ($teste -eq '2') {
        if ($priImp) {
            if ($recLin4.Count -gt 0) { $recWith4++ } else { $recWithout4++ }
            $lin4Counts.Add($recLin4.Count) | Out-Null
        }

        if ($priImp -and $prevLin4.Count -gt 0) {
            foreach ($l4 in $prevLin4) {
                $cod = $l4.Cod.Trim()
                $ob = $prevObrig.Trim()
                if ($cod -and $ob -and $cod -ne $ob) {
                    $orphanFlush.Add([pscustomobject]@{
                        Line4      = $l4.Line
                        FlushAt    = $totalLines
                        PrevLine2  = $prevLine2
                        PrevName   = $prevName
                        ExpectedOb = $ob
                        CodLin4    = $cod
                    }) | Out-Null
                }
            }
        }

        $prevObrig = $recObrig
        $prevName = $recName
        $prevLine2 = $recLine2
        $prevLin4 = $recLin4
        $prevSaida = $recSaida

        $totalRec++
        $recLine2 = $totalLines
        $recName = (Mid $line 69 36).Trim()
        $recObrig = ""
        $recEmail = ""
        $recSaida = $false
        $recLin4 = [System.Collections.Generic.List[object]]::new()
        $priImp = $true
    }
    elseif ($teste -eq '1' -and $priImp) {
        $email = (Mid $line 3 60).Trim() -replace '\s',''
        $recObrig = (Mid $line 63 15).Trim()
        $recEmail = $email
        $recSaida = (Test-Email $email)
    }
    elseif ($teste -eq '4' -and $priImp) {
        $cod = Mid $line 2 14
        $skip = $false
        if ((Mid $line 155 2) -eq '03') {
            if ((Mid $line 235 8) -eq '00001000' -and (Mid $line 125 10) -eq '0000000000') {
                $filteredEmpty++
                $skip = $true
            }
        }
        if (-not $skip) {
            $recLin4.Add([pscustomobject]@{ Line = $totalLines; Cod = $cod }) | Out-Null
            $c = $cod.Trim()
            $o = $recObrig.Trim()
            if ($c -and $o -and $c -ne $o) {
                $mismatch.Add([pscustomobject]@{
                    Line     = $totalLines
                    RecLine2 = $recLine2
                    Name     = $recName
                    Obrig    = $o
                    CodLin4  = $c
                }) | Out-Null
            }
        }
    }

    if ($totalLines % 2000000 -eq 0) {
        Write-Output "... $totalLines lines, $totalRec records"
    }
}

$reader.Close()

if ($priImp) {
    if ($recLin4.Count -gt 0) { $recWith4++ } else { $recWithout4++ }
    $lin4Counts.Add($recLin4.Count) | Out-Null
}

Write-Output "=== RESUMO ==="
Write-Output "Total linhas: $totalLines"
Write-Output "Total registros (tipo 2): $totalRec"
Write-Output "Com linha 4: $recWith4 | Sem linha 4: $recWithout4"
if ($lin4Counts.Count -gt 0) {
    $min = ($lin4Counts | Measure-Object -Minimum).Minimum
    $max = ($lin4Counts | Measure-Object -Maximum).Maximum
    $avg = ($lin4Counts | Measure-Object -Average).Average
    Write-Output "Linhas 4/registro: min=$min max=$max avg=$([math]::Round($avg,2))"
}
Write-Output "Linha 4 filtrada VB (vazia): $filteredEmpty"
Write-Output "codLin4 != obrig (mesmo registro): $($mismatch.Count)"
Write-Output "codLin4 != obrig anterior (no flush): $($orphanFlush.Count)"
Write-Output ""

Write-Output "=== codLin4 != obrigacao MESMO registro (top $MaxReport) ==="
$mismatch | Select-Object -First $MaxReport | Format-Table -AutoSize | Out-String | Write-Output

Write-Output "=== codLin4 no flush != obrig registro anterior (top $MaxReport) ==="
$orphanFlush | Select-Object -First $MaxReport | Format-Table -AutoSize | Out-String | Write-Output

# Second pass: registro sem linha4 cujo PROXIMO registro tem linha4 com cod = obrig do anterior
Write-Output "=== Candidatos: registro A sem lin4, registro B com lin4 cod=obrig A ==="
$candidates = [System.Collections.Generic.List[object]]::new()
$r2 = 0; $rName = ""; $rObrig = ""; $rHad4 = $false; $r1Seen = $false
$reader2 = [System.IO.StreamReader]::new($Path, $enc)
$ln = 0
while ($null -ne ($line = $reader2.ReadLine())) {
    $ln++
    if ([string]::IsNullOrEmpty($line)) { continue }
    $t = $line[0]
    if ($t -eq '2') {
        if ($r2 -gt 0 -and -not $rHad4 -and $r1Seen) {
            # will check next record's first line 4 after this point - store state
        }
        $r2 = $ln
        $rName = (Mid $line 69 36).Trim()
        $rObrig = ""
        $rHad4 = $false
        $r1Seen = $false
        $pendingPrevObrig = $script:LastObrig
        $pendingPrevName = $script:LastName
        $pendingPrevLine2 = $script:LastLine2
        $pendingPrevHad4 = $script:LastHad4
    }
    elseif ($t -eq '1') {
        $rObrig = (Mid $line 63 15).Trim()
        $r1Seen = $true
        $script:LastObrig = $rObrig
        $script:LastName = $rName
        $script:LastLine2 = $r2
        $script:LastHad4 = $rHad4
    }
    elseif ($t -eq '4') {
        if (-not $rHad4) {
            $cod = (Mid $line 2 14).Trim()
            if ($pendingPrevHad4 -eq $false -and $pendingPrevObrig -and $cod -eq $pendingPrevObrig.Trim()) {
                $candidates.Add([pscustomobject]@{
                    PrevLine2 = $pendingPrevLine2
                    PrevName  = $pendingPrevName
                    PrevObrig = $pendingPrevObrig
                    Line4     = $ln
                    CurLine2  = $r2
                    CurName   = $rName
                }) | Out-Null
            }
        }
        $rHad4 = $true
    }
}
$reader2.Close()
$candidates | Select-Object -First $MaxReport | Format-Table -AutoSize | Out-String | Write-Output
Write-Output "Total candidatos vazamento ordem: $($candidates.Count)"
