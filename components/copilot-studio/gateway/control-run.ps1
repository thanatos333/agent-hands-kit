# PC Bridge user stop switch: set the control state back to "run" (tools are accepted again).
#   .\control-run.ps1
param(
    [string]$Path = (Join-Path $PSScriptRoot 'control.json')
)
$obj = [ordered]@{ state = 'run'; message = ''; updated_at = (Get-Date).ToString('o') }
[IO.File]::WriteAllText($Path, ($obj | ConvertTo-Json), (New-Object System.Text.UTF8Encoding $false))
Write-Output "CONTROL_RUN_OK $Path"
