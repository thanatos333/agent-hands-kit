# doctor.ps1 - self-check of the Agent Hands Kit on this PC: paths, versions, dependencies.
# Read-only: it creates, changes and deletes nothing. Output is ONE JSON object
# (checks[]: id, status ok|warn|fail|skip, detail, fix) so an agent can see what is
# missing from facts instead of guessing, followed by the result line.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File doctor.ps1 [-Manifest <path>] [-NoServer] [-Deep]
#   -NoServer  skip the checks that talk to the running desktop-agent server
#   -Deep      also prove the eyes work: take a real (small) screenshot and check it is not blank,
#              and report the monitor layout / scaling and the size of the screenshot folder
# Final line: DOCTOR_OK checks=<n> warn=<n> | DOCTOR_FAILED fail=<n> first=<id> next: <fix of the first failure>
param([string]$Manifest = '', [switch]$NoServer, [switch]$Deep)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

# Home folder (v0.5 rule): $env:AGENT_HOME overrides; otherwise the folder above this
# script's folder (kit layout: <home>\tools\<tool>.ps1). Never falls back to a drive root.
$AgentHome = if ($env:AGENT_HOME) { $env:AGENT_HOME.TrimEnd('\') } else { Split-Path -Parent $PSScriptRoot }
if (-not $AgentHome -or $AgentHome -match '^([A-Za-z]:)?\\?$') { $AgentHome = $PSScriptRoot }

$checks = New-Object System.Collections.Generic.List[object]
function Add-Check([string]$Id, [string]$Status, [string]$Detail, [string]$Fix = '') {
    $o = [ordered]@{ id = $Id; status = $Status; detail = $Detail }
    if ($Fix) { $o.fix = $Fix }
    $checks.Add([pscustomobject]$o)
}

# ---- environment -------------------------------------------------------------
Add-Check 'powershell' 'ok' ("PowerShell " + $PSVersionTable.PSVersion + " (" + $PSVersionTable.PSEdition + ")")
$sess = [System.Diagnostics.Process]::GetCurrentProcess().SessionId
if ($sess -eq 0) {
    Add-Check 'session' 'warn' 'running in session 0 (service/SSH): GUI tools must go through the resident desktop-agent' 'call desktop-agent.exe (it talks to the server in the logged-on session)'
} else { Add-Check 'session' 'ok' ("interactive session " + $sess) }

# ---- home folder (stumble 2: tools fell back to the drive root) ---------------
if ($env:AGENT_HOME) {
    if (Test-Path -LiteralPath $env:AGENT_HOME) { Add-Check 'home' 'ok' ("AGENT_HOME=" + $env:AGENT_HOME + " (override)") }
    else { Add-Check 'home' 'warn' ("AGENT_HOME=" + $env:AGENT_HOME + " does not exist; tools will create sub-folders there on first use") 'create the folder or unset AGENT_HOME to use the script-relative home' }
} else {
    Add-Check 'home' 'ok' ("AGENT_HOME not set; script-relative home = " + $AgentHome)
}
$root = [IO.Path]::GetPathRoot($PSScriptRoot)
$strays = @('out-overflow', 'fetched', 'state', 'jobs', 'scheduled') | ForEach-Object { Join-Path $root $_ } | Where-Object { Test-Path -LiteralPath $_ }
if ($strays) {
    Add-Check 'drive-root-leftovers' 'warn' ("folders at the drive root that older kit versions may have created: " + ($strays -join ', ')) 'check their contents; if they are kit leftovers, a human can move or delete them'
} else { Add-Check 'drive-root-leftovers' 'ok' ("none under " + $root) }

# ---- manifest (stumble 4: capability discovery) --------------------------------
$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)     # when run from <repo>\components\powershell-tools
$cands = @()
if ($Manifest) { $cands += $Manifest }
$cands += (Join-Path $PSScriptRoot 'ahk-manifest.json'), (Join-Path $AgentHome 'tools\ahk-manifest.json'), (Join-Path $repoRoot 'ahk-manifest.json')
$mf = $cands | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
$man = $null
if ($mf) {
    try {
        $man = [IO.File]::ReadAllText($mf, [Text.Encoding]::UTF8) | ConvertFrom-Json
        Add-Check 'manifest' 'ok' ("" + $mf + " kitVersion=" + $man.kitVersion)
    } catch { Add-Check 'manifest' 'fail' ("" + $mf + " is not valid JSON: " + $_.Exception.Message) 'restore ahk-manifest.json from the kit' }
} else {
    Add-Check 'manifest' 'warn' ("ahk-manifest.json not found (looked in: " + (($cands | Select-Object -Unique) -join '; ') + ")") 'copy ahk-manifest.json from the kit root next to doctor.ps1'
}

# ---- tools listed in the manifest ------------------------------------------------
if ($man) {
    foreach ($c in $man.components) {
        if (-not $c.tools) { continue }
        $srcDir = if ($c.source) { Join-Path $repoRoot ($c.source -replace '/', '\') } else { $null }
        $missing = @(); $found = 0
        foreach ($t in $c.tools) {
            $here = Join-Path $PSScriptRoot $t.file
            $inRepo = if ($srcDir) { Join-Path $srcDir $t.file } else { $null }
            if ((Test-Path -LiteralPath $here) -or ($inRepo -and (Test-Path -LiteralPath $inRepo))) { $found++ } else { $missing += $t.file }
        }
        $st = if ($missing.Count -eq 0) { 'ok' } elseif ($c.optional) { 'skip' } else { 'warn' }
        $d = "" + $found + "/" + $c.tools.Count + " present"
        if ($missing) { $d += "; missing: " + ($missing -join ', ') }
        $fix = if ($missing -and -not $c.optional) { 'copy ' + $c.source + ' into ' + $PSScriptRoot + ' (SETUP.md Step 2/3)' } else { '' }
        Add-Check ("tools:" + $c.id) $st $d $fix
    }
}

# ---- desktop-agent --------------------------------------------------------------
$daDir = Join-Path $env:USERPROFILE 'tools\desktop-agent'
$da = Join-Path $daDir 'desktop-agent.exe'
$minVer = if ($man) { ($man.components | Where-Object id -eq 'desktop-agent').version.minimum } else { $null }
if (-not (Test-Path -LiteralPath $da)) {
    Add-Check 'desktop-agent:exe' 'fail' ("not found: " + $da) 'build it: dotnet publish components\desktop-agent -c Release -o $env:USERPROFILE\tools\desktop-agent (SETUP.md Step 1)'
} else {
    $cv = $null
    try { $cv = (& $da version 2>$null | Out-String | ConvertFrom-Json).data.clientVersion } catch { }
    if (-not $cv) {
        Add-Check 'desktop-agent:exe' 'warn' ("present, but too old to report its version offline (< 1.4.0): " + $da) 'rebuild from the kit source (SETUP.md Step 1)'
    } elseif ($minVer -and ([version]$cv -lt [version]$minVer)) {
        Add-Check 'desktop-agent:exe' 'warn' ("version " + $cv + " < required " + $minVer) 'rebuild from the kit source (SETUP.md Step 1)'
    } else { Add-Check 'desktop-agent:exe' 'ok' ("version " + $cv + " at " + $da) }

    if (Test-Path -LiteralPath (Join-Path $daDir 'token.txt')) { Add-Check 'desktop-agent:token' 'ok' 'token.txt present' }
    else { Add-Check 'desktop-agent:token' 'warn' 'token.txt missing (the server creates it on first start)' 'start the server once: Start-ScheduledTask -TaskName AronaDesktopAgent' }

    $task = $null
    try { $task = Get-ScheduledTask -TaskName 'AronaDesktopAgent' -ErrorAction Stop } catch { }
    if ($task) { Add-Check 'desktop-agent:task' 'ok' ("scheduled task AronaDesktopAgent state=" + $task.State) }
    else { Add-Check 'desktop-agent:task' 'warn' 'scheduled task AronaDesktopAgent not found (no auto-start at logon)' 'register it (SETUP.md Step 1.3)' }

    if (Test-Path -LiteralPath (Join-Path $daDir 'STOP')) {
        Add-Check 'desktop-agent:stopfile' 'fail' ("STOP file present in " + $daDir + ": every input is refused") 'a human removes the STOP file when it is safe to resume'
    }

    if ($NoServer) { Add-Check 'desktop-agent:server' 'skip' '-NoServer' }
    else {
        $st = $null
        try { $st = & $da status 2>$null | Out-String | ConvertFrom-Json } catch { }
        if ($st -and $st.ok) {
            $sv = $st.data.serverVersion
            $d = "serverVersion=" + $sv + " session=" + $st.data.sessionId + " locked=" + $st.data.locked
            if ($st.data.logDir) { $d += " logs=" + $st.data.logDir }
            if ($st.data.locked) { Add-Check 'desktop-agent:server' 'warn' $d 'the desktop is locked: input is refused until a human unlocks it' }
            elseif ($cv -and $sv -ne $cv) { Add-Check 'desktop-agent:server' 'warn' ($d + " (running server differs from the exe on disk " + $cv + ")") 'restart the server: desktop-agent.exe stop-server, then Start-ScheduledTask -TaskName AronaDesktopAgent' }
            else { Add-Check 'desktop-agent:server' 'ok' $d }
            if ($st.data.PSObject.Properties.Name -contains 'elevated') {
                $ev = if ($st.data.elevated) { 'elevated (can drive admin windows too)' } else { 'not elevated: input to admin (elevated) windows will be ignored by Windows' }
                Add-Check 'desktop-agent:elevation' 'ok' $ev
            }
            if ($Deep -and -not $st.data.locked) {
                $mon = $null
                try { $mon = & $da monitors 2>$null | Out-String | ConvertFrom-Json } catch { }
                if ($mon -and $mon.ok) { Add-Check 'desktop-agent:monitors' 'ok' (($mon.data | ConvertTo-Json -Compress -Depth 4)) }
                $shot = $null
                try { $shot = & $da screenshot --scale 0.25 2>$null | Out-String | ConvertFrom-Json } catch { }
                $sp = if ($shot -and $shot.ok) { @($shot.data.path, $shot.data.file, $shot.data.out) | Where-Object { $_ } | Select-Object -First 1 } else { $null }
                if ($sp -and (Test-Path -LiteralPath $sp)) {
                    Add-Type -AssemblyName System.Drawing
                    $bmp = [System.Drawing.Bitmap]::FromFile($sp)
                    $cols = @{}
                    for ($yy = 0; $yy -lt $bmp.Height; $yy += [Math]::Max(1, [int]($bmp.Height / 24))) {
                        for ($xx = 0; $xx -lt $bmp.Width; $xx += [Math]::Max(1, [int]($bmp.Width / 24))) { $cols[$bmp.GetPixel($xx, $yy).ToArgb()] = 1 }
                    }
                    $wd = $bmp.Width; $ht = $bmp.Height; $bmp.Dispose()
                    if ($cols.Count -ge 4) { Add-Check 'desktop-agent:eyes' 'ok' ("screenshot " + $wd + "x" + $ht + " with " + $cols.Count + " distinct sampled colors: " + $sp) }
                    else { Add-Check 'desktop-agent:eyes' 'fail' ("screenshot looks blank (" + $cols.Count + " colors): " + $sp) 'the server may run in the wrong session (session 0) or the screen is off/locked; re-register the task as Interactive (SETUP.md Step 1.3)' }
                } else {
                    $err = if ($shot) { $shot.error } else { 'no JSON' }
                    Add-Check 'desktop-agent:eyes' 'fail' ("screenshot failed: " + $err) 'see the error; check the desktop is unlocked'
                }
                $sd = Join-Path $daDir 'shots'
                if (Test-Path -LiteralPath $sd) {
                    $mb = [Math]::Round(((Get-ChildItem -LiteralPath $sd -File -Recurse -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum) / 1MB, 1)
                    $stt = if ($mb -gt 1024) { 'warn' } else { 'ok' }
                    Add-Check 'desktop-agent:shots-size' $stt ("" + $mb + " MB in " + $sd) $(if ($stt -eq 'warn') { 'old screenshots/receipts can be archived or deleted by a human' } else { '' })
                }
            }
        } else {
            $err = if ($st) { $st.error } else { 'no JSON from status' }
            Add-Check 'desktop-agent:server' 'fail' ("server not reachable: " + $err) 'Start-ScheduledTask -TaskName AronaDesktopAgent, then run doctor again'
        }
    }
}

# ---- optional dependencies (presence only, nothing is started) ----------------------
function Find-First([string[]]$Paths) { $Paths | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1 }
$deps = [ordered]@{
    'dotnet-sdk' = { (Get-Command dotnet -ErrorAction SilentlyContinue).Source }
    'everything-es' = { Find-First @("$env:USERPROFILE\tools\everything\es.exe") }
    'ripgrep' = { Find-First @("$env:USERPROFILE\tools\bin\rg.exe"); (Get-Command rg -ErrorAction SilentlyContinue).Source }
    'poppler' = { Find-First @("$env:USERPROFILE\tools\bin\poppler") }
    'browser-edge-or-chrome' = { Find-First @("$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe", "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Google\Chrome\Application\chrome.exe", "$env:LOCALAPPDATA\Google\Chrome\Application\chrome.exe") }
    'blender' = { Find-First @(Get-ChildItem "$env:ProgramFiles\Blender Foundation" -Recurse -Filter blender.exe -Depth 2 -ErrorAction SilentlyContinue | ForEach-Object FullName) }
    'inkscape' = { Find-First @("$env:ProgramFiles\Inkscape\bin\inkscape.exe") }
    'freecad' = { Find-First @(Get-ChildItem "$env:ProgramFiles" -Filter 'FreeCAD*' -Directory -ErrorAction SilentlyContinue | ForEach-Object { Join-Path $_.FullName 'bin\FreeCADCmd.exe' }) }
    'kicad' = { Find-First @(Get-ChildItem "$env:ProgramFiles\KiCad", "$env:LOCALAPPDATA\Programs\KiCad" -Recurse -Filter kicad-cli.exe -Depth 3 -ErrorAction SilentlyContinue | ForEach-Object FullName) }
    'ltspice' = { Find-First @("$env:LOCALAPPDATA\Programs\ADI\LTspice\LTspice.exe", "$env:ProgramFiles\ADI\LTspice\LTspice.exe") }
    'voicevox' = { Find-First @("$env:LOCALAPPDATA\Programs\VOICEVOX\VOICEVOX.exe") }
}
foreach ($k in $deps.Keys) {
    $p = $null
    try { $p = & $deps[$k] | Where-Object { $_ } | Select-Object -First 1 } catch { }
    if ($p) { Add-Check ("dep:" + $k) 'ok' ("" + $p) } else { Add-Check ("dep:" + $k) 'skip' 'not found (only needed by the tools that use it)' }
}

# ---- report ------------------------------------------------------------------------
$fail = @($checks | Where-Object status -eq 'fail')
$warn = @($checks | Where-Object status -eq 'warn')
$report = [ordered]@{
    kit = 'agent-hands-kit'
    kitVersion = if ($man) { $man.kitVersion } else { $null }
    home = $AgentHome
    toolsDir = $PSScriptRoot
    manifest = $mf
    time = (Get-Date).ToString('s')
    summary = [ordered]@{ ok = @($checks | Where-Object status -eq 'ok').Count; warn = $warn.Count; fail = $fail.Count; skip = @($checks | Where-Object status -eq 'skip').Count }
    checks = $checks
}
Write-Output ($report | ConvertTo-Json -Depth 5)
if ($fail.Count -gt 0) {
    Write-Output ("DOCTOR_FAILED fail=" + $fail.Count + " first=" + $fail[0].id + " next: " + $fail[0].fix)
    exit 1
}
Write-Output ("DOCTOR_OK checks=" + $checks.Count + " warn=" + $warn.Count)
exit 0
