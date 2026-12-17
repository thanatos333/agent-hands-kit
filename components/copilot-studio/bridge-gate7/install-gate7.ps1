# install-gate7.ps1 - activate gate 7 (hardened gateway + watchdog) on the live PC Bridge.
# For Arona. Without -Apply it only prints what it would do (dry run).
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File install-gate7.ps1            # dry run
#   powershell -NoProfile -ExecutionPolicy Bypass -File install-gate7.ps1 -Apply     # backup + copy + task
#   ... -Apply -Restart     also restarts the bridge (bridge_restart.ps1) and checks a real call
#
# Run it over SSH or detached, NOT through the bridge's own run_powershell when -Restart
# is given: the restart ends the process that would be waiting for the answer.
# Steps (-Apply):
#   1. backup   gateway.py -> backup-gate7-<stamp>\ (gateway.py, game_tools.py, bridge_restart.ps1, task XML)
#               and gateway.py.bak-<stamp>-gate7 next to it
#   2. copy     gateway.py, bridge_hardening.py, bridge_watchdog.py into the bridge folder
#   3. check    python -m py_compile on the copied files; on failure restore the backup and stop
#   4. task     register AronaBridgeWatchdog (every 5 min, pythonw bridge_watchdog.py --once)
#   5. restart  (-Restart only) bridge_restart.ps1, then one watchdog probe in dry-run mode
param(
    [switch]$Apply,
    [switch]$Restart,
    [switch]$NoWatchdogTask,
    [string]$Bridge = 'C:\Users\Atsuya\tools\copilot-bridge',
    [string]$Python = 'C:\Users\Atsuya\AppData\Local\Programs\Python\Python312\python.exe',
    [int]$IntervalMinutes = 5
)
$ErrorActionPreference = 'Stop'
$src = $PSScriptRoot
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$bk = Join-Path $Bridge "backup-gate7-$stamp"
$pyw = Join-Path (Split-Path $Python) 'pythonw.exe'
$log = Join-Path $Bridge 'install-gate7.log'
$files = 'gateway.py', 'bridge_hardening.py', 'bridge_watchdog.py'
function Say($m) { $l = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + ' ' + $m; Write-Output $l; if ($Apply) { Add-Content -Path $log -Value $l -Encoding UTF8 } }

Say "gate7 install: Apply=$Apply Restart=$Restart src=$src bridge=$Bridge"
foreach ($f in $files) { if (-not (Test-Path (Join-Path $src $f))) { throw "missing $f in $src" } }
Say ("live gateway.py sha256=" + (Get-FileHash (Join-Path $Bridge 'gateway.py')).Hash)

# 1 backup
Say "1 backup -> $bk and gateway.py.bak-$stamp-gate7"
if ($Apply) {
    New-Item -ItemType Directory -Path $bk -Force | Out-Null
    foreach ($f in 'gateway.py', 'game_tools.py', 'bridge_restart.ps1', 'bridge_hardening.py', 'bridge_watchdog.py') {
        $p = Join-Path $Bridge $f; if (Test-Path $p) { Copy-Item $p $bk }
    }
    Copy-Item (Join-Path $Bridge 'gateway.py') (Join-Path $Bridge "gateway.py.bak-$stamp-gate7")
    schtasks /Query /TN AronaCopilotBridge /XML 2>$null | Out-File (Join-Path $bk 'AronaCopilotBridge.xml') -Encoding Unicode
    Get-FileHash (Join-Path $bk '*') | ForEach-Object { "$($_.Hash)  $(Split-Path $_.Path -Leaf)" } | Out-File (Join-Path $bk 'SHA256.txt') -Encoding UTF8
}

# 2 copy
Say "2 copy $($files -join ', ') -> $Bridge"
if ($Apply) { foreach ($f in $files) { Copy-Item (Join-Path $src $f) (Join-Path $Bridge $f) -Force } }

# 3 compile check
Say "3 py_compile check"
if ($Apply) {
    Push-Location $Bridge
    & $Python -m py_compile gateway.py bridge_hardening.py bridge_watchdog.py
    $rc = $LASTEXITCODE
    Pop-Location
    if ($rc -ne 0) {
        Copy-Item (Join-Path $bk 'gateway.py') (Join-Path $Bridge 'gateway.py') -Force
        Say "py_compile FAILED ($rc): gateway.py restored from backup; stopping"
        exit 2
    }
}

# 4 watchdog task
$wdArgs = "`"$Bridge\bridge_watchdog.py`" --once"
if ($NoWatchdogTask) { Say "4 watchdog task skipped (-NoWatchdogTask)" }
else {
    Say "4 register task AronaBridgeWatchdog: every $IntervalMinutes min: $pyw $wdArgs"
    if ($Apply) {
        $act = New-ScheduledTaskAction -Execute $pyw -Argument $wdArgs -WorkingDirectory $Bridge
        $trg = New-ScheduledTaskTrigger -Once -At ((Get-Date).AddMinutes(1)) -RepetitionInterval (New-TimeSpan -Minutes $IntervalMinutes)
        $set = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 4) `
            -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable
        $pr = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Limited
        Register-ScheduledTask -TaskName AronaBridgeWatchdog -Action $act -Trigger $trg -Settings $set -Principal $pr -Force | Out-Null
        Say ("   task state: " + (Get-ScheduledTask -TaskName AronaBridgeWatchdog).State)
    }
}

# 5 restart
if ($Restart) {
    Say "5 restart bridge (bridge_restart.ps1) and probe once"
    if ($Apply) {
        & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $Bridge 'bridge_restart.ps1') 2>&1 | ForEach-Object { Say "   $_" }
        Start-Sleep -Seconds 5
        & $Python (Join-Path $Bridge 'bridge_watchdog.py') --dry-run --state (Join-Path $bk 'probe-state.json') --log $log 2>&1 | ForEach-Object { Write-Output "   $_" }
        if ($LASTEXITCODE -ne 0) { Say "probe FAILED after restart: consider rollback-gate7.ps1 -Apply" ; exit 3 }
    }
} else { Say "5 restart not requested: the new gateway.py takes effect at the next bridge restart" }
Say "done (Apply=$Apply). backup=$bk"
