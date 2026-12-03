# check-docs.ps1 - the command, error and warning tables in the docs are generated from the code
# (desktop-agent capabilities --markdown ...). Checks that the committed tables equal the generated ones.
#   powershell -NoProfile -ExecutionPolicy Bypass -File check-docs.ps1 [-Exe <desktop-agent.exe>] [-Write]
# -Write replaces the tables in place. Last line: CHECKDOCS_OK | CHECKDOCS_FAILED <file:table> next: ...
# Default -Exe: the newest build of this source (bin\Release\...), not an installed copy, which may be older.
param([string]$Exe = "", [switch]$Write)
$ErrorActionPreference = 'Stop'
if (-not $Exe) {
  $Exe = Get-ChildItem (Join-Path $PSScriptRoot 'bin\Release') -Recurse -Filter desktop-agent.exe -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
  if (-not $Exe) { 'CHECKDOCS_FAILED no build next: dotnet build -c Release, or pass -Exe <desktop-agent.exe>'; exit 1 }
}
$probe = try { (& $Exe capabilities --markdown commands 2>$null | Out-String) } catch { '' }
if ($probe -notmatch '\|') { "CHECKDOCS_FAILED $Exe has no capabilities command (older than 1.7?) next: pass -Exe <a 1.7 build>"; exit 1 }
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
