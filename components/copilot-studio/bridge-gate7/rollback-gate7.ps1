# rollback-gate7.ps1 - undo install-gate7.ps1. Without -Apply it only prints the plan.
#   powershell -NoProfile -ExecutionPolicy Bypass -File rollback-gate7.ps1 -Apply [-Restart] [-Backup <dir>]
# 1. remove the AronaBridgeWatchdog task (so it cannot restart the bridge meanwhile)
# 2. restore gateway.py from the newest backup-gate7-* folder (or -Backup)
# 3. (-Restart) bridge_restart.ps1 and a health check
# bridge_hardening.py / bridge_watchdog.py may stay: the old gateway.py does not import them.
param(
    [switch]$Apply,
    [switch]$Restart,
    [string]$Bridge = 'C:\Users\Atsuya\tools\copilot-bridge',
    [string]$Backup = ''
)
$ErrorActionPreference = 'Stop'
if (-not $Backup) {
    $b = Get-ChildItem $Bridge -Directory -Filter 'backup-gate7-*' | Sort-Object Name -Descending | Select-Object -First 1
    if (-not $b) { throw "no backup-gate7-* folder in $Bridge" }
    $Backup = $b.FullName
}
$g = Join-Path $Backup 'gateway.py'
if (-not (Test-Path $g)) { throw "no gateway.py in $Backup" }
"rollback: Apply=$Apply Restart=$Restart backup=$Backup"
"1 unregister task AronaBridgeWatchdog"
if ($Apply) { Unregister-ScheduledTask -TaskName AronaBridgeWatchdog -Confirm:$false -ErrorAction SilentlyContinue }
"2 restore $g -> $Bridge\gateway.py (sha256 $((Get-FileHash $g).Hash))"
if ($Apply) { Copy-Item $g (Join-Path $Bridge 'gateway.py') -Force }
if ($Restart) {
    "3 bridge_restart.ps1"
    if ($Apply) { & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $Bridge 'bridge_restart.ps1') }
} else { "3 restart not requested" }
"done"
