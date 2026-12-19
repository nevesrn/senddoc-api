param(
    [Parameter(Mandatory)] [string]$SqlFile,
    [string]$ConfigPath = "\\192.168.18.101\SendDocDeploy\NotificacaoResendWorker\appsettings.local.json"
)
$cfg = Get-Content $ConfigPath -Raw | ConvertFrom-Json
$cs = $cfg.ConnectionStrings.DefaultConnection
if ([string]::IsNullOrWhiteSpace($cs)) { throw "Sem connection string." }
$sql = Get-Content $SqlFile -Raw
Add-Type -AssemblyName System.Data
$conn = New-Object System.Data.SqlClient.SqlConnection $cs
$conn.Open()
try {
    $parts = [regex]::Split($sql, '^\s*GO\s*$', [System.Text.RegularExpressions.RegexOptions]::Multiline -bor [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
    foreach ($batch in $parts) {
        $t = $batch.Trim()
        if ($t.Length -eq 0) { continue }
        $cmd = $conn.CreateCommand()
        $cmd.CommandText = $t
        $cmd.CommandTimeout = 600
        $reader = $cmd.ExecuteReader()
        do {
            $table = New-Object System.Data.DataTable
            $table.Load($reader)
            if ($table.Rows.Count -gt 0) { $table | Format-Table -AutoSize | Out-String | Write-Host }
        } while (-not $reader.IsClosed -and $reader.NextResult())
        if (-not $reader.IsClosed) { $reader.Close() }
    }
}
finally { $conn.Close() }