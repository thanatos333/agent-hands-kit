[Console]::OutputEncoding=[Text.Encoding]::UTF8
# Restart PC Bridge v2: end the task, kill leftovers (v2 gateway + its
# desktop-mcp child), run the task again, check health. Used by
# bridge_watchdog2.py and by hand for recovery.
Write-Output "===BEFORE==="
Get-CimInstance Win32_Process | Where-Object { ($_.Name -eq 'python.exe' -and $_.CommandLine -match 'gateway_v2\.py') -or $_.Name -eq 'desktop-mcp.exe' } | Select-Object ProcessId,CreationDate,Name | Format-Table -Auto | Out-String
Write-Output "===END TASK==="
schtasks /End /TN AronaCopilotBridge 2>&1
Start-Sleep -Seconds 3
Write-Output "===AFTER END==="
$left = Get-CimInstance Win32_Process | Where-Object { ($_.Name -eq 'python.exe' -and $_.CommandLine -match 'gateway_v2\.py') -or $_.Name -eq 'desktop-mcp.exe' }
$left | Select-Object ProcessId,CreationDate,Name | Format-Table -Auto | Out-String
if ($left) {
  foreach ($p in $left) {
    Write-Output ("Stopping leftover pid " + $p.ProcessId + " " + $p.Name)
    Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
  }
  Start-Sleep -Seconds 2
}
Write-Output "===RUN TASK==="
schtasks /Run /TN AronaCopilotBridge 2>&1
Start-Sleep -Seconds 8
Write-Output "===AFTER RUN==="
schtasks /Query /TN AronaCopilotBridge /FO LIST 2>&1 | Select-Object -First 12
Get-CimInstance Win32_Process | Where-Object { ($_.Name -eq 'python.exe' -and $_.CommandLine -match 'gateway_v2\.py') -or $_.Name -eq 'desktop-mcp.exe' } | Select-Object ProcessId,ParentProcessId,CreationDate,Name,CommandLine | Format-List | Out-String -Width 320
Write-Output "===HEALTH==="
try { $h = Invoke-WebRequest -Uri 'http://127.0.0.1:8765/health' -UseBasicParsing -TimeoutSec 5; Write-Output ('health: ' + $h.StatusCode + ' ' + $h.Content) } catch { Write-Output ('health FAIL: ' + $_.Exception.Message) }
Write-Output "===NOW==="
Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
