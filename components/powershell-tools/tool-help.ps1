# tool-help.ps1 - print one tool's detailed documentation on demand.
# The resident layer is INDEX.md (1 line per tool); use this for details only
# when you actually need them, instead of reading a whole manual.
# Sources, first hit wins (v0.5: no environment variable required):
#   1. a README.md / INDEX.md next to this script, or in $env:AGENT_HOME\tools\
#   2. the header comment block of the tool's own script (every kit tool has one)
# Usage: powershell -File tool-help.ps1 -Name <tool name, e.g. web-read>
#        powershell -File tool-help.ps1 -List      (names of the tools found here)
# Final line: TOOL_HELP_OK name=<n> source=<file> | TOOL_HELP_FAILED not found: <n> next: run with -List
param([string]$Name = '', [switch]$List)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$dirs = @($PSScriptRoot)
if ($env:AGENT_HOME) { $dirs += (Join-Path $env:AGENT_HOME.TrimEnd('\') 'tools') }
$dirs = @($dirs | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -Unique)

if ($List -or -not $Name) {
    $names = foreach ($d in $dirs) { Get-ChildItem -LiteralPath $d -Filter *.ps1 | ForEach-Object { $_.BaseName } }
    $names = @($names | Sort-Object -Unique)
    Write-Output ($names -join "`n")
    Write-Output ("TOOL_HELP_OK list count=" + $names.Count)
    exit 0
}
$key = $Name -replace '\.ps1$', ''

# 1. a manual section in README.md / INDEX.md
foreach ($d in $dirs) {
    foreach ($doc in 'README.md', 'INDEX.md') {
        $path = Join-Path $d $doc
        if (-not (Test-Path -LiteralPath $path)) { continue }
        $lines = [IO.File]::ReadAllLines($path, [Text.Encoding]::UTF8)
        $start = -1
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i] -match '^#{1,3}\s' -and $lines[$i] -match [regex]::Escape($key)) { $start = $i; break }
            if ($lines[$i] -match '^\s*[-*]\s' -and $lines[$i] -match ('(^|[\s/*`])' + [regex]::Escape($key) + '(\.ps1)?\b')) { $start = $i; break }
        }
        if ($start -lt 0) { continue }
        $end = $lines.Count
        for ($j = $start + 1; $j -lt $lines.Count; $j++) {
            if ($lines[$j] -match '^#{1,2}\s') { $end = $j; break }
            if ($lines[$start] -match '^\s*[-*]\s' -and $lines[$j] -match '^\s*[-*]\s') { $end = $j; break }   # one bullet
            if (($j - $start) -ge 80) { $end = $j; break }
        }
        Write-Output ($lines[$start..($end - 1)] -join "`n")
        # a one-line index entry is short: add the script's own header too
        $script = Join-Path $d ($key + '.ps1')
        if (($end - $start) -le 2 -and (Test-Path -LiteralPath $script)) {
            Write-Output ''
            Write-Output ((Get-Content -LiteralPath $script -Encoding UTF8 | Select-Object -First 40 | Where-Object { $_ -match '^\s*#' }) -join "`n")
        }
        Write-Output ("TOOL_HELP_OK name=" + $key + " source=" + $path)
        exit 0
    }
}

# 2. the tool's own header comment block
foreach ($d in $dirs) {
    $script = Join-Path $d ($key + '.ps1')
    if (-not (Test-Path -LiteralPath $script)) { continue }
    $head = @()
    foreach ($l in (Get-Content -LiteralPath $script -Encoding UTF8 | Select-Object -First 60)) {
        if ($l -match '^\s*#') { $head += $l } elseif ($head.Count -gt 0) { break }
    }
    if ($head.Count -eq 0) { $head = @('(no header comment in ' + $script + ')') }
    Write-Output ($head -join "`n")
    Write-Output ("TOOL_HELP_OK name=" + $key + " source=" + $script)
    exit 0
}
Write-Output ("TOOL_HELP_FAILED not found: " + $Name + " next: run tool-help.ps1 -List for the exact tool names")
exit 1
