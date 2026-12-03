# check-docs.ps1 - the command, error and warning tables in the docs are generated from the code
# (desktop-agent capabilities --markdown ...). Checks that the committed tables equal the generated ones.
#   powershell -NoProfile -ExecutionPolicy Bypass -File check-docs.ps1 [-Exe <desktop-agent.exe>] [-Write]
# -Write replaces the tables in place. Last line: CHECKDOCS_OK | CHECKDOCS_FAILED <file:table> next: ...
param([string]$Exe = "$env:USERPROFILE\tools\desktop-agent\desktop-agent.exe", [switch]$Write)
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$targets = @(
  @{ File = 'components\desktop-agent\README.md'; Tables = @('commands', 'warnings') },
  @{ File = 'AGENTS.md'; Tables = @('errors') }
)
$bad = @()
foreach ($t in $targets) {
  $path = Join-Path $root $t.File
  $text = [IO.File]::ReadAllText($path)
  foreach ($name in $t.Tables) {
    $gen = (& $Exe capabilities --markdown $name | Out-String).Trim() -replace "`r`n", "`n"
    $re = "(?s)<!-- generated:$name -->(.*?)<!-- /generated:$name -->"
    $m = [regex]::Match($text, $re)
    if (-not $m.Success) { $bad += "$($t.File):$name(no markers)"; continue }
    $cur = ($m.Groups[1].Value -replace "`r`n", "`n").Trim()
    if ($cur -ne $gen) {
      if ($Write) {
        $nl = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }
        $block = "<!-- generated:$name -->$nl" + ($gen -replace "`n", $nl) + "$nl<!-- /generated:$name -->"
        $text = $text.Substring(0, $m.Index) + $block + $text.Substring($m.Index + $m.Length)
      }
      else { $bad += "$($t.File):$name" }
    }
  }
  if ($Write) { [IO.File]::WriteAllText($path, $text, (New-Object Text.UTF8Encoding $false)) }
}
if ($bad.Count -eq 0) { 'CHECKDOCS_OK' ; exit 0 }
"CHECKDOCS_FAILED $($bad -join ', ') next: run with -Write (after building the exe from this source)"
exit 1
