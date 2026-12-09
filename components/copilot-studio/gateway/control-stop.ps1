# PC Bridge user stop switch: set the control state to "stop".
# While stopped, the gateway refuses every tool call except control_status, before anything runs, and tells the
# agent to stop and report. The optional -Message is appended to that refusal (for example why, or what to do next).
#   .\control-stop.ps1
#   .\control-stop.ps1 -Message "Stop editing; I am using the PC now."
# Resume with control-run.ps1. No gateway restart is needed: the file is read on every call.
param(
    [string]$Message = '',
    [string]$Path = (Join-Path $PSScriptRoot 'control.json')
)
$obj = [ordered]@{ state = 'stop'; message = $Message; updated_at = (Get-Date).ToString('o') }
[IO.File]::WriteAllText($Path, ($obj | ConvertTo-Json), (New-Object System.Text.UTF8Encoding $false))
Write-Output "CONTROL_STOP_OK $Path"
