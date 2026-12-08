# swap-gateway.ps1 - replace the running gateway code safely, with automatic rollback
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File swap-gateway.ps1 -From <folder with new gateway files>
#
# 1. backup-bridge-state.ps1 -Label swap   (everything needed to go back)
# 2. copy *.py from -From into this folder, restart the gateway (start-gateway.ps1 -Restart)
# 3. /health fails -> copy the backed-up *.py back and restart again (ROLLBACK)
# Run it detached (e.g. from a one-shot scheduled task) when the caller itself talks to this gateway:
# the restart drops the caller's connection. Log: swap.log. Last line: SWAP_OK | SWAP_ROLLED_BACK | SWAP_FAILED
param([Parameter(Mandatory = $true)][string]$From)
$ErrorActionPreference = 'Continue'
$dir = $PSScriptRoot
$log = Join-Path $dir 'swap.log'
function Log($m) { $l = "[$(Get-Date -Format HH:mm:ss)] $m"; $l | Out-File $log -Append -Encoding utf8; Write-Output $l }

Log "swap start from=$From"
$b = & (Join-Path $dir 'backup-bridge-state.ps1') -Label swap | Select-Object -Last 1
Log $b
if ($b -notlike 'BACKUP_OK*') { Log 'SWAP_FAILED backup failed, nothing changed'; exit 1 }
$bak = $b.Substring(10).Trim()

Copy-Item (Join-Path $From '*.py') $dir -Force
$r = & (Join-Path $dir 'start-gateway.ps1') -Restart | Select-Object -Last 1
Log $r
if ($r -like 'GATEWAY_OK*') { Log 'SWAP_OK'; exit 0 }

Log 'health failed -> ROLLBACK'
Copy-Item (Join-Path $bak '*.py') $dir -Force
$r = & (Join-Path $dir 'start-gateway.ps1') -Restart | Select-Object -Last 1
Log $r
if ($r -like 'GATEWAY_OK*') { Log 'SWAP_ROLLED_BACK'; exit 2 }
Log "SWAP_FAILED rollback did not come up either; see logs\gateway.log and $bak\RECOVERY-NOTES.txt"
exit 1
