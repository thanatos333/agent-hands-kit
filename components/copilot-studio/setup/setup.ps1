# PC Bridge setup - Agent Hands Kit "Copilot Studio" component
# Installs / updates the PC Bridge on this Windows PC so a Copilot Studio agent can operate it:
#   desktop-agent (resident server, task AronaDesktopAgent) -> desktop-mcp + precision tools + PC tools
#   -> gateway.py (127.0.0.1, Bearer key, task CopilotPCBridge) -> Tailscale Funnel (public HTTPS URL)
#
#   setup.cmd   (double-click)   or
#   powershell -NoProfile -ExecutionPolicy Bypass -File setup.ps1 [-Dest <folder>] [-Port 8765]
#              [-SkipTailscale] [-ForceFunnel] [-SkipWinget] [-UpdateDesktopAgent] [-ShowKey]
#
# If Tailscale Funnel/Serve on this PC already forwards to a different local port, setup stops
# (SETUP_FAILED) without changing it; pass -ForceFunnel to replace it with -Port.
#
# Re-running is safe: an existing install is backed up first (backup-bridge-state.ps1) and its
# api-key.txt, pc-bridge.config.json and desktop-mcp.config.json are kept (the key Copilot Studio uses stays valid).
# Last line: SETUP_OK <url>  |  SETUP_PARTIAL <url> :: <what is missing> (exit 2)  |  SETUP_FAILED <step> <reason> (exit 1)
param(
  [string]$Dest = (Join-Path $env:USERPROFILE 'tools\copilot-bridge'),
  [int]$Port = 8765,
  [switch]$SkipTailscale,
  [switch]$ForceFunnel,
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
$warn = New-Object System.Collections.Generic.List[string]   # problems that do not stop setup (-> SETUP_PARTIAL)
function Step($m) { $script:step = $m; Write-Host "`n=== $m" -ForegroundColor Cyan }
function Has($id) { (winget list --id $id -e --accept-source-agreements 2>$null | Out-String) -match [regex]::Escape($id) }
function FunnelPorts($tsExe) {
  # local ports the current Tailscale Serve/Funnel config proxies to (empty = nothing configured)
  # fail closed: if the status cannot be read, do not assume "nothing configured"
  $raw = (& $tsExe funnel status --json 2>$null | Out-String)
  if ($LASTEXITCODE -ne 0) { throw "could not read 'tailscale funnel status' (exit $LASTEXITCODE); Funnel left unchanged" }
  if (-not $raw.Trim()) { return @() }
  $ports = @()
  foreach ($m in [regex]::Matches($raw, '"Proxy"\s*:\s*"[^"]*:(\d+)/?"')) { $ports += [int]$m.Groups[1].Value }
  foreach ($m in [regex]::Matches($raw, '"TCPForward"\s*:\s*"[^"]*:(\d+)"')) { $ports += [int]$m.Groups[1].Value }
  return @($ports | Sort-Object -Unique)
}
function Assert-FunnelTarget($tsExe, [int]$port) {
  # stop (throw) when Serve/Funnel already forwards to another local port, unless -ForceFunnel
  $other = @(@(FunnelPorts $tsExe) | Where-Object { $_ -ne $port })
  if ($other.Count -gt 0 -and -not $ForceFunnel) {
    throw ("Tailscale Funnel/Serve already forwards to port {0} (this setup uses {1}); left unchanged. Check 'tailscale funnel status', then run setup again with -ForceFunnel to replace it, or with -Port {0}" -f ($other -join ','), $port)
  }
  return $other
}
function IsAdmin { ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) }

try {
  # Funnel guard, before anything is installed: a PC whose Funnel already serves another port is left untouched
  $ts0 = Join-Path $env:ProgramFiles 'Tailscale\tailscale.exe'
  if (-not $SkipTailscale -and (Test-Path $ts0)) {
    $state = try { (& $ts0 status --json 2>$null | Out-String | ConvertFrom-Json).BackendState } catch { '' }
    if ($state -eq 'Running') { $script:step = '0/9 Funnel pre-check'; $null = Assert-FunnelTarget $ts0 $Port; Write-Host "Funnel pre-check: OK (port $Port)" }
  }
  if (-not (Test-Path (Join-Path $src 'gateway.py'))) { throw "bridge\gateway.py not found next to setup.ps1 (unzip the whole package first)" }

  Step '1/9 Back up an existing install (if any)'
  if (Test-Path (Join-Path $Dest 'gateway.py')) {
    $bk = Join-Path $Dest 'backup-bridge-state.ps1'
    if (-not (Test-Path $bk)) { Copy-Item (Join-Path $src 'backup-bridge-state.ps1') $Dest }
    & powershell -NoProfile -ExecutionPolicy Bypass -File $bk -Label setup -TaskName $TaskName | Select-Object -Last 1 | Write-Host
  } else { Write-Host 'no existing install' }

  Step '2/9 Prerequisites: Python 3.12 / .NET 10 runtime (only if needed) / Tailscale (winget)'
  # a self-contained desktop-mcp (no runtimeconfig.json) needs no .NET runtime, so no admin rights for it
  $needDotnet = Test-Path (Join-Path $src 'desktop-mcp\desktop-mcp.runtimeconfig.json')
  $dotnetOk = { [bool](Get-ChildItem "$env:ProgramFiles\dotnet\shared\Microsoft.NETCore.App" -Directory -Filter '10.*' -ErrorAction SilentlyContinue) }
  $ts = Join-Path $env:ProgramFiles 'Tailscale\tailscale.exe'
  function WingetInstall($id) {
    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) { Write-Host "$id : winget not available" -ForegroundColor Yellow; return }
    if (Has $id) { Write-Host "$id : already installed"; return }
    Write-Host "$id : installing..."
    winget install --id $id -e --silent --accept-package-agreements --accept-source-agreements
    if ($LASTEXITCODE -ne 0) { Write-Host ("$id : winget failed (exit 0x{0:X8})" -f $LASTEXITCODE) -ForegroundColor Yellow }
  }
  if (-not $SkipWinget) {
    WingetInstall 'Python.Python.3.12'
    if ($needDotnet -and -not (& $dotnetOk)) { WingetInstall 'Microsoft.DotNet.Runtime.10' }
    if (-not $SkipTailscale -and -not (Test-Path $ts)) { WingetInstall 'Tailscale.Tailscale' }
  }
  # verify what was actually installed (winget's exit code alone is not trusted)
  if ($needDotnet) {
    if (& $dotnetOk) { Write-Host '.NET 10 runtime: OK' -ForegroundColor Green }
    else { throw '.NET 10 runtime is missing (its installer needs administrator rights; exit 1602 = the UAC prompt was declined). Approve UAC and run setup again, or use a package with the self-contained desktop-mcp.' }
  } else { Write-Host '.NET runtime: not needed (self-contained desktop-mcp)' }
  if (-not $SkipTailscale -and -not (Test-Path $ts)) {
    $warn.Add('Tailscale is not installed (download blocked by the network, or no administrator rights): no public URL was made')
    Write-Host 'Tailscale: NOT installed - setup continues, the public URL step will be skipped' -ForegroundColor Yellow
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
  $mcpDest = Join-Path $Dest 'desktop-mcp'
  # replace the whole folder: a framework-dependent build's leftovers must not sit next to a self-contained one
  if ((Test-Path (Join-Path $src 'desktop-mcp')) -and (Test-Path $mcpDest)) { Remove-Item $mcpDest -Recurse -Force }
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
  & $py -m pip install --upgrade pip --quiet --no-warn-script-location
  & $py -m pip install -r (Join-Path $Dest 'requirements.txt') --quiet --no-warn-script-location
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
  if ($SkipTailscale) { Step ('9/9 Tailscale skipped (-SkipTailscale): publish http://127.0.0.1:{0} yourself' -f $Port) }
  elseif (-not (Test-Path $ts)) { Step '9/9 Tailscale Funnel: skipped (Tailscale is not installed)' }
  else {
    Step '9/9 Tailscale Funnel (public HTTPS URL for Copilot Studio)'
    Write-Host 'a browser window may open - sign in to Tailscale (Funnel must be allowed for the tailnet)'
    & $ts up
    if ($LASTEXITCODE -ne 0) { $warn.Add("'tailscale up' failed (exit $LASTEXITCODE): sign in and run setup again") }
    else {
      $other = @(Assert-FunnelTarget $ts $Port)   # re-check after 'tailscale up' (throws unless -ForceFunnel)
      if ($other.Count -gt 0) {
        Write-Host ("-ForceFunnel: replacing the existing Funnel/Serve config (port {0}) with port {1}" -f ($other -join ','), $Port) -ForegroundColor Yellow
        & $ts funnel reset
        if ($LASTEXITCODE -ne 0) { throw "'tailscale funnel reset' failed (exit $LASTEXITCODE)" }
      }
      & $ts funnel --bg $Port
      if ($LASTEXITCODE -ne 0) { $warn.Add("'tailscale funnel' failed (exit $LASTEXITCODE): allow Funnel in the tailnet policy and run setup again") }
      else {
        $dns = ((& $ts status --json | ConvertFrom-Json).Self.DNSName).TrimEnd('.')
        $url = "https://$dns/mcp"
        Start-Sleep 3
        & $py (Join-Path $Dest 'check_gateway.py') $url
        if ($LASTEXITCODE -ne 0) { $warn.Add("check through the public URL failed: $url") }
      }
    }
  }

  try { Set-Clipboard -Value "Bearer $key"; $clip = 'copied to the clipboard' } catch { $clip = 'clipboard not available' }
  Write-Host "`n================ DONE ================" -ForegroundColor Green
  Write-Host "MCP server URL : $url"
  Write-Host "Copilot Studio : Tools > Add a tool > Model Context Protocol > (new)"
  Write-Host "                 Authentication = API key, type = Header, header name = Authorization"
  Write-Host "Header value   : Bearer <key>   (exact: 'Bearer', one space, the key) - $clip"
  if ($ShowKey) { Write-Host "API key        : $key" } else { Write-Host "API key        : stored in $keyPath (-ShowKey prints it)" }
  Write-Host "Guide          : docs\copilot-studio-registration.ja.md in this package"
  if ($warn.Count -gt 0) {
    Write-Host "`n---------------- NOT FINISHED ----------------" -ForegroundColor Yellow
    $warn | ForEach-Object { Write-Host " - $_" -ForegroundColor Yellow }
    Write-Output "SETUP_PARTIAL $url :: $($warn -join ' | ')"
    exit 2
  }
  Write-Output "SETUP_OK $url"
} catch {
  Write-Host $_.Exception.Message -ForegroundColor Red
  Write-Output "SETUP_FAILED [$step] $($_.Exception.Message)"
  exit 1
}
