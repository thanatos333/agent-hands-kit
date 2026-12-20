[Console]::OutputEncoding = [Text.Encoding]::UTF8
# Start PC Bridge v2 (gateway_v2.py) if it is not already running.
# The scheduled task AronaCopilotBridge normally runs gateway_v2.py directly;
# this script is the manual / restart-helper entry point.
$dir = 'C:\Users\Atsuya\tools\copilot-bridge-v2'
$py = 'C:\Users\Atsuya\AppData\Local\Programs\Python\Python312\python.exe'
$existing = Get-CimInstance Win32_Process -Filter "Name='python.exe'" | Where-Object { $_.CommandLine -match 'gateway_v2\.py' }
if ($existing) { 'bridge v2 already running pid ' + $existing.ProcessId }
else {
  $p = Start-Process -FilePath $py -ArgumentList 'gateway_v2.py' -WorkingDirectory $dir -WindowStyle Hidden -RedirectStandardOutput "$dir\gateway-v2.out.log" -RedirectStandardError "$dir\gateway-v2.err.log" -PassThru
  'bridge v2 started pid ' + $p.Id
}
Start-Sleep -Seconds 6
try { $h = Invoke-WebRequest -Uri 'http://127.0.0.1:8765/health' -UseBasicParsing -TimeoutSec 5; 'health: ' + $h.StatusCode + ' ' + $h.Content } catch { 'health: FAIL ' + $_.Exception.Message }
