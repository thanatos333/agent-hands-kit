# cap-output.ps1 - cap a command's output before it enters the context.
# Pipe any command through this: if the total output exceeds -MaxChars, the full
# text is saved to a file and only the head plus a pointer line is printed.
# Usage: <command> | powershell -File tools\cap-output.ps1 [-MaxChars 4000] [-Name label]
# Final line: OUTPUT_OK chars=<n> | OUTPUT_CAPPED total=<n> saved=<path>
param([int]$MaxChars = 4000, [string]$Name = 'output')
$ErrorActionPreference = 'Stop'
# Home folder (v0.5 rule): $env:AGENT_HOME overrides; otherwise the folder above this
# script's folder (kit layout: <home>\tools\<tool>.ps1). Never falls back to a drive root.
$AgentHome = if ($env:AGENT_HOME) { $env:AGENT_HOME.TrimEnd('\') } else { Split-Path -Parent $PSScriptRoot }
if (-not $AgentHome -or $AgentHome -match '^([A-Za-z]:)?\\?$') { $AgentHome = $PSScriptRoot }
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$lines = @($input)
$text = ($lines -join "`n")
if ($text.Length -le $MaxChars) {
    Write-Output $text
    Write-Output ("OUTPUT_OK chars=" + $text.Length)
    exit 0
}
$dir = "$AgentHome\out-overflow"
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$safe = ($Name -replace '[^a-zA-Z0-9\-]', '-')
$path = Join-Path $dir ((Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + $safe + '.txt')
[IO.File]::WriteAllText($path, $text, (New-Object System.Text.UTF8Encoding($false)))
Write-Output $text.Substring(0, $MaxChars)
Write-Output ("OUTPUT_CAPPED total=" + $text.Length + " saved=" + $path)
