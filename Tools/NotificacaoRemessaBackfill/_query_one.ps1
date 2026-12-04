param([string]$NuRemessa = '318582', [string]$NuArquivo = '1497')
$apiRoot = 'C:\ENTRADA\PROGRAMAS\SendDoc\1 - WEB\1.1 API\SendDoc.Api'
$cfg = Get-Content (Join-Path $apiRoot 'appsettings.json') -Raw | ConvertFrom-Json
$cs = $env:SENDDOC_CONNECTION_STRING
if (-not $cs) { $cs = $cfg.ConnectionStrings.DefaultConnection }
Add-Type -AssemblyName 'System.Data'
$cn = New-Object System.Data.SqlClient.SqlConnection $cs
$cn.Open()
$cmd = $cn.CreateCommand()
$cmd.CommandText = @"
SELECT r.StatusPortal, r.DtAprovacao, r.DtLiberacaoEnvio, r.CaminhoPipelineBase,
       r.CaminhoEntrada101, r.HashEntrada101, r.MensagemStatus, r.QtdEmail
FROM dbo.Notificacao_Remessa_Aprovacao r WITH (NOLOCK)
WHERE r.NuRemessa = @r AND r.NuArquivo = @a
"@
$cmd.Parameters.AddWithValue('@r', $NuRemessa) | Out-Null
$cmd.Parameters.AddWithValue('@a', $NuArquivo) | Out-Null
$rd = $cmd.ExecuteReader()
if ($rd.Read()) {
  Write-Output "StatusPortal: $($rd[0])"
  Write-Output "DtAprovacao: $($rd[1])"
  Write-Output "DtLiberacaoEnvio: $($rd[2])"
  Write-Output "CaminhoPipelineBase: $($rd[3])"
  Write-Output "CaminhoEntrada101: $($rd[4])"
  Write-Output "HashEntrada101: $($rd[5])"
  Write-Output "MensagemStatus: $($rd[6])"
  Write-Output "QtdEmail: $($rd[7])"
} else { Write-Output 'Remessa nao encontrada' }
$rd.Close()
$cmd.CommandText = "SELECT TipoSaida, NomeArquivo, CaminhoArquivo FROM dbo.Notificacao_Remessa_Arquivo WHERE RemessaId = (SELECT Id FROM dbo.Notificacao_Remessa_Aprovacao WHERE NuRemessa=@r AND NuArquivo=@a)"
$cmd.Parameters.Clear()
$cmd.Parameters.AddWithValue('@r', $NuRemessa) | Out-Null
$cmd.Parameters.AddWithValue('@a', $NuArquivo) | Out-Null
$rd2 = $cmd.ExecuteReader()
while ($rd2.Read()) { Write-Output ("Arquivo {0}: {1} => {2}" -f $rd2[0], $rd2[1], $rd2[2]) }
$cn.Close()

$emailPath = 'E:\ENTRADA\ENVIOS_HAPVIDA\Downloads\Notificacao\20261106\Email\NT_10_1497_318582_PJ_EMAIL.TXT'
Write-Output "Disco E Email existe: $(Test-Path $emailPath)"
