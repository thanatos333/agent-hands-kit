# Upgrade a standard, idle Windows AHK 0.23 installation. Run from a trusted checkout.
[CmdletBinding()]
param([switch]$Codex, [switch]$Compact, [switch]$CpuOnly, [string]$Model)
$ErrorActionPreference = 'Stop'
$base = Join-Path $env:USERPROFILE 'tools\desktop-agent'
$exe = Join-Path $base 'desktop-agent.exe'
$task = 'AronaDesktopAgent'
$source = Join-Path $PSScriptRoot 'desktop-agent-macos\mcp'
$stamp = [guid]::NewGuid().ToString('N')
$work = Join-Path $env:USERPROFILE "tools\ahk-vision\$stamp"
$stage = Join-Path $work 'publish'
$previous = Join-Path $work 'backup'
$python = Join-Path $work 'venv\Scripts\python.exe'
$entry = Join-Path $work 'ahk_mcp.py'
$marker = Join-Path $base 'vision.enabled'
function Assert-Success([string]$step) {
    if ($LASTEXITCODE -ne 0) { throw "$step failed ($LASTEXITCODE)" }
}
function Get-AgentData([string]$action) {
    $r = (& $exe $action --compact | Out-String) | ConvertFrom-Json
    if (-not $r.ok) { throw "Agent $action failed" }
    return $r.data
}
function Start-VerifiedAgent {
    Start-ScheduledTask -TaskName $task
    for ($i=0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 500
        try { $s = Get-AgentData 'status' } catch { continue }
        if ($s.baseDir -eq $base -and $s.serverVersion -eq '1.16.0') { return }
    }
    throw 'Desktop agent did not start'
}
function Stop-IdleAgent {
    $s = Get-AgentData 'status'
    $w = Get-AgentData 'watch-status'
    $p = Get-Process -Id $s.pid
    if ($s.baseDir -ne $base -or $s.serverVersion -ne '1.16.0' -or $p.Path -ne $exe -or
        $s.locked -or $s.stopFilePresent -or $w.watches.Count -or $w.held.Count -or $w.goal.active) {
        throw 'Use the idle, unlocked standard installation with no active jobs. Check STOP manually.'
    }
    $null = Get-AgentData 'stop-server'
    if (-not $p.WaitForExit(10000)) { throw 'Agent is still running' }
}
if ($env:DESKTOP_AGENT_DIR -or $env:DESKTOP_AGENT_PORT -or $env:AHK_API_URL -or $env:AHK_TOKEN_PATH) {
    throw 'Custom instance: use the manual procedure in ADAPTIVE.md'
}
if (-not (Test-Path $exe) -or (Test-Path (Join-Path $base STOP))) { throw 'Check SETUP.md and STOP' }
$actions = (Get-ScheduledTask -TaskName $task).Actions
if ($actions.Count -ne 1 -or $actions[0].Execute.Trim('"') -ne $exe -or $actions[0].Arguments -ne 'serve') {
    throw 'Nonstandard task. See ADAPTIVE.md.'
}
if ($Model) { $Model = (Resolve-Path -LiteralPath $Model).Path }
$existing = $null
$modules = @('ahk_adaptive.py','ahk_library.py','ahk_vision.py','ahk_symbols.py','ahk_mcp.py',
             'test_speed.py','test_vision.py','test_symbols.py','test_adaptive.py','ADAPTIVE.md','AGENTS.md','ahk-manifest.json')
if ($Codex) {
    $configured = (& codex mcp list --json | Out-String) | ConvertFrom-Json
    Assert-Success 'Codex MCP list'
    $registered = $configured | Where-Object { $_.name -eq 'ahk-vision' }
    if ($registered) {
        $transport = $registered.transport
        if ($transport.type -ne 'stdio' -or $transport.args.Count -ne 1 -or $Model) {
            throw 'Custom registration or model change. Use manual setup in ADAPTIVE.md.'
        }
        $existing = Split-Path -Parent $transport.args[0]
        $expectedRoot = Join-Path $env:USERPROFILE 'tools\ahk-vision'
        if ((Split-Path -Parent $existing) -ne $expectedRoot -or (Split-Path -Leaf $existing) -notmatch '^[a-f0-9]{32}$' -or
            $transport.command -ne "$existing\venv\Scripts\python.exe" -or $transport.args[0] -ne "$existing\ahk_mcp.py" -or
            -not (Test-Path -LiteralPath "$existing\ahk_vision.py")) { throw 'Unrecognized registration. See ADAPTIVE.md.' }
        $python = $transport.command
        $entry = $transport.args[0]
    }
}
New-Item -ItemType Directory -Path $previous -Force | Out-Null
if (-not $existing) {
    & python -m venv (Join-Path $work 'venv')
    Assert-Success 'Python venv'
    $deps = @('Pillow>=10','numpy>=1.24')
    if ($Model) { $deps += 'onnxruntime-directml' }
    & $python -m pip install --only-binary=:all: @deps
    Assert-Success 'Python packages'
}
Copy-Item "$source\*.py","$source\ADAPTIVE.md","$PSScriptRoot\AGENTS.md","$PSScriptRoot\ahk-manifest.json" -Destination $work
if ($Compact) {
    New-Item -ItemType File -Path "$work\compact.enabled" | Out-Null
    $modules += 'compact.enabled'
}
$env:AHK_ADAPTIVE = '1'
$env:AHK_MCP_COMPACT = '0'
$env:AHK_PERSIST = '1'
if ($Model) { $env:AHK_VISION_ONNX = $Model }
& $python "$work\test_adaptive.py"
Assert-Success 'Adaptive smoke'
& $python "$work\test_vision.py"
Assert-Success 'Vision smoke'
& $python "$work\test_symbols.py"
Assert-Success 'Symbol smoke'
& $python "$work\test_speed.py"
Assert-Success 'Speed smoke'
if ($Model) {
    Push-Location $work
    try {
        & $python -c "from ahk_vision import model,detect,Image; detect(model(), Image.new('RGB',(640,640)),0)"
        Assert-Success 'ONNX smoke'
    } finally { Pop-Location }
}
& dotnet publish "$PSScriptRoot\components\desktop-agent" -c Release -o $stage
Assert-Success 'Desktop agent build'
$files = @('desktop-agent.exe')
if (-not $CpuOnly) {
    if (-not (Test-Path "$stage\ahk_dxgi.dll")) { throw 'Missing DXGI build. Install VS C++ x64 and Windows SDK (fxc) or use -CpuOnly.' }
    & $python -c "import ctypes,sys; sys.exit(int(ctypes.WinDLL(sys.argv[1]).ahkCheckMoments()!=0))" "$stage\ahk_dxgi.dll"
    Assert-Success 'DXGI shader smoke'
    $files += 'ahk_dxgi.dll'
}
$wasEnabled = Test-Path $marker
foreach ($file in $files) {
    if (Test-Path "$base\$file") { Copy-Item "$base\$file" $previous }
}
if ($existing) {
    foreach ($module in $modules) {
        if (Test-Path -LiteralPath "$existing\$module") { Copy-Item -LiteralPath "$existing\$module" -Destination $previous }
    }
}
Write-Output "Backup: $previous"
Stop-IdleAgent
$started = $false
try {
    foreach ($file in $files) { Copy-Item "$stage\$file" "$base\$file" -Force }
    if ($CpuOnly) {
        if ($wasEnabled) { Remove-Item -LiteralPath $marker }
    } else { New-Item -ItemType File -Path $marker -Force | Out-Null }
    Start-VerifiedAgent
    $started = $true
    $vision = (Get-AgentData 'watch-status').vision
    if (-not $vision -or (-not $CpuOnly -and
        (-not $vision.dllPresent -or -not $vision.shadowConfigured -or -not $vision.trackConfigured -or -not $vision.momentsConfigured))) {
        throw 'Vision settings did not load. Check AHK_WATCH overrides.'
    }
    & powershell -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot\components\powershell-tools\doctor.ps1" -Deep
    Assert-Success 'Deep check'
    if ($existing) {
        foreach ($module in $modules) {
            Copy-Item -LiteralPath "$work\$module" -Destination "$existing\$module" -Force
        }
    }
} catch {
    $failure = $_
    if ($existing) {
        foreach ($module in $modules) {
            if (Test-Path -LiteralPath "$previous\$module") { Copy-Item -LiteralPath "$previous\$module" -Destination "$existing\$module" -Force }
            elseif (Test-Path -LiteralPath "$existing\$module") { Remove-Item -LiteralPath "$existing\$module" }
        }
    }
    if ($started) { Stop-IdleAgent }
    foreach ($file in $files) {
        if (Test-Path "$previous\$file") { Copy-Item "$previous\$file" "$base\$file" -Force }
        elseif (Test-Path "$base\$file") { Remove-Item -LiteralPath "$base\$file" }
    }
    if ($wasEnabled) { New-Item -ItemType File -Path $marker -Force | Out-Null }
    elseif (Test-Path $marker) { Remove-Item -LiteralPath $marker }
    Start-VerifiedAgent
    throw $failure
}
Write-Output "MCP: $python $entry (AHK_ADAPTIVE=1)"
if ($Codex -and -not $existing) {
    $options = @('mcp','add','ahk-vision','--env','AHK_ADAPTIVE=1')
    if ($Model) { $options += @('--env',"AHK_VISION_ONNX=$Model") }
    $options += @('--',$python,$entry)
    & codex @options
    Assert-Success 'Codex registration'
}
Write-Output "VISION_INSTALLED cpuOnly=$CpuOnly codex=$Codex location=$(Split-Path -Parent $entry)"
