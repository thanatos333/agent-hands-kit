# PC Bridge setup - Agent Hands Kit "Copilot Studio" component
# Installs / updates the PC Bridge on this Windows PC so a Copilot Studio agent can operate it:
#   desktop-agent (resident server, task AronaDesktopAgent) -> desktop-mcp + precision tools + PC tools
#   -> gateway.py (127.0.0.1, Bearer key, task CopilotPCBridge) -> Tailscale Funnel (public HTTPS URL)
#
#   setup.cmd   (double-click)   or
#   powershell -NoProfile -ExecutionPolicy Bypass -File setup.ps1 [-Dest <folder>] [-Port 8765]
#              [-SkipTailscale] [-SkipWinget] [-UpdateDesktopAgent] [-ShowKey]
#
# Re-running is safe: an existing install is backed up first (backup-bridge-state.ps1) and its
# api-key.txt, pc-bridge.config.json and desktop-mcp.config.json are kept (the key Copilot Studio uses stays valid).
# Last line: SETUP_OK <url>  |  SETUP_FAILED <step> <reason>
param(
  [string]$Dest = (Join-Path $env:USERPROFILE 'tools\copilot-bridge'),
  [int]$Port = 8765,
  [switch]$SkipTailscale,
  [switch]$SkipWinget,
  [switch]$UpdateDesktopAgent,
  [switch]$ShowKey,
  [string]$TaskName = 'CopilotPCBridge'
)
$ErrorActionPreference = 'Stop'
$pkg = $PSScriptRoot
$src = Join-Path $pkg 'bridge'
$daSrc = Join-Path $pkg 'desktop-agent\desktop-agent.exe'
$daDir = Join-Path $env:USERPROFILE 'tools\desktop-agent'
$task = $TaskName
$step = ''
function Step($m) { $script:step = $m; Write-Host "`n=== $m" -ForegroundColor Cyan }
function Has($id) { (winget list --id $id -e --accept-source-agreements 2>$null | Out-String) -match [regex]::Escape($id) }
function IsAdmin { ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) }

try {
  if (-not (Test-Path (Join-Path $src 'gateway.py'))) { throw "bridge\gateway.py not found next to setup.ps1 (unzip the whole package first)" }

  Step '1/9 Back up an existing install (if any)'
  if (Test-Path (Join-Path $Dest 'gateway.py')) {
    $bk = Join-Path $Dest 'backup-bridge-state.ps1'
    if (-not (Test-Path $bk)) { Copy-Item (Join-Path $src 'backup-bridge-state.ps1') $Dest }
    & powershell -NoProfile -ExecutionPolicy Bypass -File $bk -Label setup -TaskName $TaskName | Select-Object -Last 1 | Write-Host
  } else { Write-Host 'no existing install' }

  Step '2/9 Prerequisites: Python 3.12 / .NET 10 runtime / Tailscale (winget)'
  if (-not $SkipWinget) {
    $ids = @('Python.Python.3.12', 'Microsoft.DotNet.Runtime.10')
    if (-not $SkipTailscale) { $ids += 'Tailscale.Tailscale' }
    foreach ($id in $ids) {
      if (Has $id) { Write-Host "$id : already installed" }
      else { Write-Host "$id : installing..."; winget install --id $id -e --silent --accept-package-agreements --accept-source-agreements }
    }
  }
  $py = Join-Path $env:LOCALAPPDATA 'Programs\Python\Python312\python.exe'
  if (-not (Test-Path $py)) { $py = (Get-Command python -ErrorAction SilentlyContinue).Source }
  if (-not $py) { throw 'python.exe not found. Re-open PowerShell (PATH refresh) and run setup again.' }
  $pyw = Join-Path (Split-Path $py) 'pythonw.exe'; if (-not (Test-Path $pyw)) { $pyw = $py }

  Step '3/9 desktop-agent (resident server, task AronaDesktopAgent)'
  $daExe = Join-Path $daDir 'desktop-agent.exe'
  if ((-not (Test-Path $daExe)) -or $UpdateDesktopAgent) {
    if (-not (Test-Path $daSrc)) { throw 'desktop-agent.exe is not in this package and not installed' }
    New-Item -ItemType Directory -Force $daDir | Out-Null
    $running = Get-ScheduledTask -TaskName 'AronaDesktopAgent' -ErrorAction SilentlyContinue
    if ($running -and $running.State -eq 'Running') { & $daExe stop-server 2>$null | Out-Null; Start-Sleep 2 }
    Copy-Item $daSrc $daExe -Force
    Write-Host "-> $daExe"
  } else { Write-Host "already installed: $daExe (use -UpdateDesktopAgent to replace it)" }
  if (-not (Get-ScheduledTask -TaskName 'AronaDesktopAgent' -ErrorAction SilentlyContinue)) {
    # same definition as the kit's SETUP.md Step 1 (RunLevel Highest needs an elevated prompt once)
    $reg = "`$a=New-ScheduledTaskAction -Execute '$daExe' -Argument 'serve'; `$t=New-ScheduledTaskTrigger -AtLogOn -User '$env:USERDOMAIN\$env:USERNAME'; " +
           "`$p=New-ScheduledTaskPrincipal -UserId '$env:USERDOMAIN\$env:USERNAME' -LogonType Interactive -RunLevel Highest; " +
           "Register-ScheduledTask -TaskName 'AronaDesktopAgent' -Action `$a -Trigger `$t -Principal `$p -Force | Out-Null"
    if (IsAdmin) { Invoke-Expression $reg }
    else {
      Write-Host 'registering AronaDesktopAgent needs administrator rights once - approve the UAC prompt' -ForegroundColor Yellow
      Start-Process powershell -Verb RunAs -Wait -ArgumentList '-NoProfile', '-Command', $reg
    }
  }
  Start-ScheduledTask -TaskName 'AronaDesktopAgent' -ErrorAction SilentlyContinue
  Start-Sleep 3
  $st = & $daExe status 2>$null | Out-String
  if ($st -notmatch '"ok"\s*:\s*true') { Write-Host "desktop-agent status not ok yet: $st" -ForegroundColor Yellow } else { Write-Host 'desktop-agent: OK' -ForegroundColor Green }

  Step "4/9 Copy the bridge to $Dest"
  New-Item -ItemType Directory -Force $Dest | Out-Null
  # stop a running gateway first: its desktop-mcp child keeps desktop-mcp.dll locked
  $gw = Join-Path $Dest 'gateway.py'
  Stop-ScheduledTask $task -ErrorAction SilentlyContinue
  Get-CimInstance Win32_Process -Filter "Name='python.exe' OR Name='pythonw.exe'" |
    Where-Object { $_.CommandLine -and $_.CommandLine.Contains($gw) } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
  Get-Process desktop-mcp -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($Dest, [StringComparison]::OrdinalIgnoreCase) } |
    Stop-Process -Force -ErrorAction SilentlyContinue
  Start-Sleep 2
  Get-ChildItem $src -File | Where-Object { $_.Name -notlike '*.sample.json' } | Copy-Item -Destination $Dest -Force
  if (Test-Path (Join-Path $src 'desktop-mcp')) { Copy-Item (Join-Path $src 'desktop-mcp') $Dest -Recurse -Force }
  Write-Host "-> $Dest"

  Step '5/9 Config files and API key (existing ones are kept)'
  $cfg = Join-Path $Dest 'pc-bridge.config.json'
  if (-not (Test-Path $cfg)) {
    $c = Get-Content (Join-Path $src 'pc-bridge.config.sample.json') -Raw | ConvertFrom-Json
    $c.port = $Port
    $c | ConvertTo-Json -Depth 6 | Set-Content $cfg -Encoding UTF8
    Write-Host "created $cfg"
  } else { Write-Host "kept $cfg"; $Port = [int]((Get-Content $cfg -Raw | ConvertFrom-Json).port) }
  $mcfg = Join-Path $Dest 'desktop-mcp.config.json'
  if (-not (Test-Path $mcfg)) {
    $log = (Join-Path $Dest 'logs\desktop-mcp.jsonl').Replace('\', '\\')
    (Get-Content (Join-Path $src 'desktop-mcp.config.sample.json') -Raw).Replace('__LOGFILE__', $log) | Set-Content $mcfg -Encoding UTF8
    Write-Host "created $mcfg  (edit allowProcesses / apps for the apps the agent may operate)"
  } else { Write-Host "kept $mcfg" }
  $keyPath = Join-Path $Dest 'api-key.txt'
  if (-not (Test-Path $keyPath)) {
    $b = New-Object byte[] 24; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b)
    [IO.File]::WriteAllText($keyPath, (($b | ForEach-Object { $_.ToString('x2') }) -join ''))
    Write-Host 'created a new API key (api-key.txt)'
  } else { Write-Host 'kept the existing API key (api-key.txt)' }
  $key = (Get-Content $keyPath -Raw).Trim()

  Step '6/9 Python packages'
  & $py -m pip install --upgrade pip --quiet
  & $py -m pip install -r (Join-Path $Dest 'requirements.txt') --quiet
  if ($LASTEXITCODE -ne 0) { throw 'pip install failed' }

  Step "7/9 Logon task $task (pythonw, no window, restarts on failure) and start"
  $gw = Join-Path $Dest 'gateway.py'
  Get-CimInstance Win32_Process -Filter "Name='python.exe' OR Name='pythonw.exe'" |
    Where-Object { $_.CommandLine -and $_.CommandLine.Contains($gw) } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
  $act = New-ScheduledTaskAction -Execute $pyw -Argument "`"$gw`" --log" -WorkingDirectory $Dest
  $trg = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
  $set = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 99 -RestartInterval (New-TimeSpan -Minutes 1) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
  $prn = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Limited
  Register-ScheduledTask -TaskName $task -Action $act -Trigger $trg -Settings $set -Principal $prn -Force | Out-Null
  Stop-ScheduledTask $task -ErrorAction SilentlyContinue
  Start-ScheduledTask $task
  $ok = $false
  for ($i = 0; $i -lt 20 -and -not $ok; $i++) {
    Start-Sleep 2
    try { $ok = (Invoke-WebRequest "http://127.0.0.1:$Port/health" -UseBasicParsing -TimeoutSec 3).StatusCode -eq 200 } catch {}
  }
  if (-not $ok) { throw "gateway did not answer /health on port $Port - see $Dest\logs\gateway.log" }
  Write-Host 'gateway health: OK' -ForegroundColor Green

  Step '8/9 Check: auth gate and tool list (local)'
  & $py (Join-Path $Dest 'check_gateway.py') "http://127.0.0.1:$Port/mcp" --names
  if ($LASTEXITCODE -ne 0) { throw 'check_gateway failed' }

  $url = "http://127.0.0.1:$Port/mcp (local only)"
  if (-not $SkipTailscale) {
    Step '9/9 Tailscale Funnel (public HTTPS URL for Copilot Studio)'
    $ts = 'C:\Program Files\Tailscale\tailscale.exe'
    Write-Host 'a browser window may open - sign in to Tailscale (Funnel must be allowed for the tailnet)'
    & $ts up
    & $ts funnel --bg $Port
    $dns = ((& $ts status --json | ConvertFrom-Json).Self.DNSName).TrimEnd('.')
    $url = "https://$dns/mcp"
    Start-Sleep 3
    & $py (Join-Path $Dest 'check_gateway.py') $url
  } else { Step ('9/9 Tailscale skipped (-SkipTailscale): publish http://127.0.0.1:{0} yourself' -f $Port) }

  try { Set-Clipboard -Value "Bearer $key"; $clip = 'copied to the clipboard' } catch { $clip = 'clipboard not available' }
  Write-Host "`n================ DONE ================" -ForegroundColor Green
  Write-Host "MCP server URL : $url"
  Write-Host "Copilot Studio : Tools > Add a tool > Model Context Protocol > (new)"
  Write-Host "                 Authentication = API key, type = Header, header name = Authorization"
  Write-Host "Header value   : Bearer <key>   (exact: 'Bearer', one space, the key) - $clip"
  if ($ShowKey) { Write-Host "API key        : $key" } else { Write-Host "API key        : stored in $keyPath (-ShowKey prints it)" }
  Write-Host "Guide          : docs\copilot-studio-registration.ja.md in this package"
  Write-Output "SETUP_OK $url"
} catch {
  Write-Host $_.Exception.Message -ForegroundColor Red
  Write-Output "SETUP_FAILED [$step] $($_.Exception.Message)"
  exit 1
}
