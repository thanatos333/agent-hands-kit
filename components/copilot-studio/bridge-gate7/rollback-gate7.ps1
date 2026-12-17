# rollback-gate7.ps1 - undo install-gate7.ps1. Without -Apply it only prints the plan.
#   powershell -NoProfile -ExecutionPolicy Bypass -File rollback-gate7.ps1 -Apply [-Restart] [-Backup <dir>]
# 1. remove the AronaBridgeWatchdog task (so it cannot restart the bridge meanwhile)
# 2. restore gateway.py, bridge_hardening.py and bridge_watchdog.py from the newest backup-gate7-*
#    folder (or -Backup). A helper the backup does not have did not exist before the install and
#    is removed, so an old gateway never meets a newer helper (REVIEW.md mid 7).
# 3. (-Restart) bridge_restart.ps1; a non-zero exit is reported as a failure (exit 3)
# -NoWatchdogTask and -RestartScript exist for the tests (they keep the real task untouched).
param(
    [switch]$Apply,
    [switch]$Restart,
    [switch]$NoWatchdogTask,
    [string]$Bridge = 'C:\Users\Atsuya\tools\copilot-bridge',
    [string]$Backup = '',
    [string]$RestartScript = ''
)
$ErrorActionPreference = 'Stop'
if (-not $RestartScript) { $RestartScript = Join-Path $Bridge 'bridge_restart.ps1' }
if (-not $Backup) {
    $b = Get-ChildItem $Bridge -Directory -Filter 'backup-gate7-*' | Sort-Object Name -Descending | Select-Object -First 1
    if (-not $b) { throw "no backup-gate7-* folder in $Bridge" }
    $Backup = $b.FullName
}
$g = Join-Path $Backup 'gateway.py'
if (-not (Test-Path $g)) { throw "no gateway.py in $Backup" }
"rollback: Apply=$Apply Restart=$Restart backup=$Backup"
if ($NoWatchdogTask) { "1 watchdog task left alone (-NoWatchdogTask)" }
else {
    "1 unregister task AronaBridgeWatchdog"
    if ($Apply) { Unregister-ScheduledTask -TaskName AronaBridgeWatchdog -Confirm:$false -ErrorAction SilentlyContinue }
}
$bad = 0
foreach ($f in 'gateway.py', 'bridge_hardening.py', 'bridge_watchdog.py') {
    $old = Join-Path $Backup $f; $live = Join-Path $Bridge $f
    if (Test-Path $old) {
        "2 restore $old -> $live (sha256 $((Get-FileHash $old).Hash))"
        if ($Apply) { try { Copy-Item $old $live -Force } catch { $bad++; "   FAILED: $($_.Exception.Message)" } }
    } elseif (Test-Path $live) {
        "2 remove $live (not present before the install)"
        if ($Apply) { try { Remove-Item $live -Force } catch { $bad++; "   FAILED: $($_.Exception.Message)" } }
    }
}
if ($bad) { "restore FAILED for $bad file(s): fix them by hand before restarting"; exit 4 }
if ($Restart) {
    "3 bridge_restart.ps1"
    if ($Apply) {
        & powershell -NoProfile -ExecutionPolicy Bypass -File $RestartScript
        if ($LASTEXITCODE -ne 0) { "restart FAILED (exit $LASTEXITCODE)"; exit 3 }
    }
} else { "3 restart not requested" }
"done"
