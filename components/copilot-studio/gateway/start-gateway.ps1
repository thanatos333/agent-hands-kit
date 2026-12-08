# start-gateway.ps1 - start the PC Bridge gateway in this folder (hidden, logs to logs\gateway.log) and check /health
#   powershell -NoProfile -ExecutionPolicy Bypass -File start-gateway.ps1 [-Port 8765] [-Restart]
# Last line: GATEWAY_OK pid=<n> port=<n>  |  GATEWAY_FAILED <reason> next: <hint>
param([int]$Port = 0, [switch]$Restart)
$ErrorActionPreference = 'Stop'
$dir = $PSScriptRoot
$gw = Join-Path $dir 'gateway.py'
if (-not $Port) {
  $Port = 8765
  $cfgPath = Join-Path $dir 'pc-bridge.config.json'
  if (Test-Path $cfgPath) { $c = Get-Content $cfgPath -Raw | ConvertFrom-Json; if ($c.port) { $Port = [int]$c.port } }
}

function Find-Python {
  foreach ($p in @("$env:LOCALAPPDATA\Programs\Python\Python312\pythonw.exe", "$env:LOCALAPPDATA\Programs\Python\Python313\pythonw.exe")) {
    if (Test-Path $p) { return $p }
  }
  $c = Get-Command pythonw -ErrorAction SilentlyContinue; if ($c) { return $c.Source }
  $c = Get-Command python -ErrorAction SilentlyContinue; if ($c) { return $c.Source }
  return $null
}

# processes running THIS gateway.py (full path in the command line)
$mine = @(Get-CimInstance Win32_Process -Filter "Name='python.exe' OR Name='pythonw.exe'" |
  Where-Object { $_.CommandLine -and $_.CommandLine.Contains($gw) })
if ($mine.Count -and -not $Restart) {
  Write-Output "already running pid=$($mine[0].ProcessId)"
} else {
  foreach ($m in $mine) { Stop-Process -Id $m.ProcessId -Force -ErrorAction SilentlyContinue }
  if ($mine.Count) { Start-Sleep 2 }
  $py = Find-Python
  if (-not $py) { Write-Output 'GATEWAY_FAILED python not found next: install Python 3.12 (setup.ps1 does it)'; exit 1 }
  $env:PCB_PORT = "$Port"
  $p = Start-Process -FilePath $py -ArgumentList "`"$gw`"", '--log' -WorkingDirectory $dir -WindowStyle Hidden -PassThru
  Write-Output "started pid=$($p.Id) ($py)"
}

$ok = $false
for ($i = 0; $i -lt 15 -and -not $ok; $i++) {
  Start-Sleep 2
  try { $ok = (Invoke-WebRequest "http://127.0.0.1:$Port/health" -UseBasicParsing -TimeoutSec 3).StatusCode -eq 200 } catch {}
}
if ($ok) {
  $pidNow = (Get-CimInstance Win32_Process -Filter "Name='python.exe' OR Name='pythonw.exe'" | Where-Object { $_.CommandLine -and $_.CommandLine.Contains($gw) } | Select-Object -First 1).ProcessId
  Write-Output "GATEWAY_OK pid=$pidNow port=$Port"
} else {
  Write-Output "GATEWAY_FAILED no /health on port $Port next: read $dir\logs\gateway.log (or run: python `"$gw`")"
  exit 1
}
