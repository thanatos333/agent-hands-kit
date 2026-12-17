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
#   1. backup   gateway.py, bridge_hardening.py, bridge_watchdog.py (those present), game_tools.py,
#               bridge_restart.ps1, task XML -> backup-gate7-<stamp>\ ; gateway.py.bak-<stamp>-gate7 next to it
#   2. stage    copy the three new files to .gate7-stage-<stamp>\ and py_compile them there;
#               on failure stop with exit 2 - the live files are not touched
#   3. swap     copy the staged files over the live ones; on any error restore all three from the
#               backup (a file that did not exist before is removed again) and stop with exit 4
#   4. task     register AronaBridgeWatchdog (every 5 min, pythonw bridge_watchdog.py --once)
#   5. restart  (-Restart only) bridge_restart.ps1 must exit 0, a watchdog probe (real tool calls)
#               must pass, and /stats - which only the gate 7 gateway serves - must answer 200;
#               otherwise exit 3 (rollback-gate7.ps1 -Apply -Restart puts the previous files back)
# REVIEW.md mid 7 / mid 8 (gate 9). -Source, -RestartScript and -Port exist for the tests.
param(
    [switch]$Apply,
    [switch]$Restart,
    [switch]$NoWatchdogTask,
    [string]$Bridge = 'C:\Users\Atsuya\tools\copilot-bridge',
    [string]$Python = 'C:\Users\Atsuya\AppData\Local\Programs\Python\Python312\python.exe',
    [int]$IntervalMinutes = 5,
    [string]$Source = '',
    [string]$RestartScript = '',
    [int]$Port = 8765
)
$ErrorActionPreference = 'Stop'
$src = if ($Source) { $Source } else { $PSScriptRoot }
if (-not $RestartScript) { $RestartScript = Join-Path $Bridge 'bridge_restart.ps1' }
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$bk = Join-Path $Bridge "backup-gate7-$stamp"
$stage = Join-Path $Bridge ".gate7-stage-$stamp"
$pyw = Join-Path (Split-Path $Python) 'pythonw.exe'
$log = Join-Path $Bridge 'install-gate7.log'
$files = 'gateway.py', 'bridge_hardening.py', 'bridge_watchdog.py'
function Say($m) { $l = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + ' ' + $m; Write-Output $l; if ($Apply) { Add-Content -Path $log -Value $l -Encoding UTF8 } }

# Put all three files back as they were before step 3: copy from the backup, or remove a file
# the backup does not have (it did not exist before). Each file on its own, so one failure
# does not leave the others swapped.
function Restore-Previous {
    $bad = 0
    foreach ($f in $files) {
        $live = Join-Path $Bridge $f; $old = Join-Path $bk $f
        try {
            if (Test-Path $old) { Copy-Item $old $live -Force }
            elseif (Test-Path $live) { Remove-Item $live -Force }
        } catch { $bad++; Say "   restore $f FAILED: $($_.Exception.Message)" }
    }
    return $bad
}

Say "gate7 install: Apply=$Apply Restart=$Restart src=$src bridge=$Bridge port=$Port"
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
    $hashLines = Get-FileHash (Join-Path $bk '*') | ForEach-Object { "$($_.Hash)  $(Split-Path $_.Path -Leaf)" }
    $hashLines | Out-File (Join-Path $bk 'SHA256.txt') -Encoding UTF8
}

# 2 stage + compile check (the live files are untouched until this passes)
Say "2 stage $($files -join ', ') -> $stage and py_compile there"
if ($Apply) {
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    try {
        foreach ($f in $files) { Copy-Item (Join-Path $src $f) (Join-Path $stage $f) -Force }
        Push-Location $stage
        $ErrorActionPreference = 'Continue'  # py_compile's stderr is output here, not a terminating error
        try { & $Python -m py_compile @files 2>&1 | ForEach-Object { Say "   $_" }; $rc = $LASTEXITCODE } finally { Pop-Location }
    } catch { Say "   staging FAILED: $($_.Exception.Message)"; $rc = -1 }
    $ErrorActionPreference = 'Stop'
    if ($rc -ne 0) {
        Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
        Say "py_compile/staging FAILED ($rc): live files unchanged; stopping"
        exit 2
    }
}

# 3 swap
Say "3 swap staged files -> $Bridge"
if ($Apply) {
    try {
        foreach ($f in $files) { Copy-Item (Join-Path $stage $f) (Join-Path $Bridge $f) -Force }
    } catch {
        Say "   copy FAILED: $($_.Exception.Message)"
        $bad = Restore-Previous
        Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
        Say "swap FAILED: previous gateway.py/bridge_hardening.py/bridge_watchdog.py restored (restore failures: $bad); stopping"
        exit 4
    }
    Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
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
        $pr = New-ScheduledTaskPrincipal -UserId ([System.Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType Interactive -RunLevel Limited
        Register-ScheduledTask -TaskName AronaBridgeWatchdog -Action $act -Trigger $trg -Settings $set -Principal $pr -Force | Out-Null
        Say ("   task state: " + (Get-ScheduledTask -TaskName AronaBridgeWatchdog).State)
    }
}

# 5 restart + verification that the NEW gateway is the one answering
if ($Restart) {
    Say "5 restart bridge ($RestartScript), probe once, check /stats on port $Port"
    if ($Apply) {
        $ErrorActionPreference = 'Continue'  # the restart script's stderr is output here, not a terminating error
        & powershell -NoProfile -ExecutionPolicy Bypass -File $RestartScript 2>&1 | ForEach-Object { Say "   $_" }
        $rrc = $LASTEXITCODE
        if ($rrc -ne 0) { Say "restart FAILED (bridge_restart exit $rrc): the old gateway may still be running; consider rollback-gate7.ps1 -Apply -Restart"; exit 3 }
        Start-Sleep -Seconds 5
        $key = Join-Path $Bridge 'api-key.txt'
        & $Python (Join-Path $Bridge 'bridge_watchdog.py') --dry-run --url "http://127.0.0.1:$Port/mcp" --key-file $key `
            --state (Join-Path $bk 'probe-state.json') --log $log 2>&1 | ForEach-Object { Write-Output "   $_" }
        if ($LASTEXITCODE -ne 0) { Say "probe FAILED after restart: consider rollback-gate7.ps1 -Apply -Restart"; exit 3 }
        # /stats exists only in the gate 7 gateway: a 404 means the old process still answers
        $stats = $null
        try {
            $hdr = @{ Authorization = 'Bearer ' + (Get-Content $key -Raw).Trim() }
            $stats = Invoke-WebRequest -UseBasicParsing -Uri "http://127.0.0.1:$Port/stats" -Headers $hdr -TimeoutSec 15
        } catch { Say "   /stats: $($_.Exception.Message)" }
        if (-not $stats -or $stats.StatusCode -ne 200 -or $stats.Content -notmatch '"timeouts"') {
            Say "gate 7 gateway NOT running after restart (/stats missing): consider rollback-gate7.ps1 -Apply -Restart"; exit 3
        }
        Say "   /stats 200: $($stats.Content)"
    }
} else { Say "5 restart not requested: the new gateway.py takes effect at the next bridge restart" }
Say "done (Apply=$Apply). backup=$bk"
