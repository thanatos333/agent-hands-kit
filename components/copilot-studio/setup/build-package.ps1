# build-package.ps1 - build PCBridge-Setup.zip, the package that installs the PC Bridge on another PC
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File build-package.ps1
#       [-DesktopMcpDir <folder with desktop-mcp.exe>] [-DesktopMcpSource <components\desktop-mcp source folder>]
#       [-DesktopAgentExe <desktop-agent.exe>] [-Out <zip path>] [-FrameworkDependent]
#
# By default desktop-mcp is published self-contained (single exe, ~44 MB) from components\desktop-mcp, so the
# target PC needs no .NET runtime and no administrator rights for it. -FrameworkDependent keeps the old, small build
# (the target PC then needs the .NET 10 runtime, whose installer asks for UAC).
#
# Package layout (unzip anywhere, run setup.cmd):
#   PCBridge-Setup\setup.cmd, setup.ps1, README.txt
#   PCBridge-Setup\bridge\          gateway.py, precision_tools.py, check_gateway.py, scripts, *.sample.json
#   PCBridge-Setup\bridge\desktop-mcp\   desktop-mcp build output (self-contained by default)
#   PCBridge-Setup\desktop-agent\desktop-agent.exe
#   PCBridge-Setup\docs\            copilot-studio-registration.ja.md, agent-instructions.ja.md
# The package never contains api-key.txt or your own config files: every PC gets its own key.
# Last line: PACKAGE_OK <zip> <bytes>  |  PACKAGE_FAILED <reason>
param(
  [string]$DesktopMcpDir = '',
  [string]$DesktopMcpSource = '',
  [string]$DesktopAgentExe = (Join-Path $env:USERPROFILE 'tools\desktop-agent\desktop-agent.exe'),
  [string]$Out = '',
  [switch]$FrameworkDependent
)
$ErrorActionPreference = 'Stop'
$comp = Split-Path $PSScriptRoot           # components\copilot-studio
$dist = Join-Path $comp 'dist'
if (-not $Out) { $Out = Join-Path $dist 'PCBridge-Setup.zip' }
$stage = Join-Path $dist 'PCBridge-Setup'

try {
  # desktop-mcp binaries: explicit folder, or build from source, or the usual places
  $repoMcp = Join-Path (Split-Path (Split-Path $comp)) 'components\desktop-mcp'
  if (-not $DesktopMcpDir -and -not $DesktopMcpSource -and -not $FrameworkDependent) { $DesktopMcpSource = $repoMcp }
  if ($DesktopMcpSource) {
    $DesktopMcpDir = Join-Path $dist 'desktop-mcp-build'
    if (Test-Path $DesktopMcpDir) { Remove-Item $DesktopMcpDir -Recurse -Force }
    $pubArgs = @('-c', 'Release', '-o', $DesktopMcpDir)
    if (-not $FrameworkDependent) { $pubArgs += '-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:EnableCompressionInSingleFile=true' }
    dotnet publish $DesktopMcpSource @pubArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish desktop-mcp failed' }
  }
  if (-not $DesktopMcpDir) {
    $repo = Split-Path (Split-Path $comp)
    $cands = @(
      (Join-Path $repo 'components\desktop-mcp\bin\Release\net10.0-windows10.0.19041.0'),
      (Join-Path $env:USERPROFILE 'tools\desktop-mcp'),
      (Join-Path $env:USERPROFILE 'tools\ahk-lcu\components\desktop-mcp\bin\Release\net10.0-windows10.0.19041.0')
    )
    $DesktopMcpDir = $cands | Where-Object { Test-Path (Join-Path $_ 'desktop-mcp.exe') } | Select-Object -First 1
  }
  if (-not $DesktopMcpDir -or -not (Test-Path (Join-Path $DesktopMcpDir 'desktop-mcp.exe'))) {
    throw 'desktop-mcp.exe not found: pass -DesktopMcpDir or -DesktopMcpSource'
  }
  if (-not (Test-Path $DesktopAgentExe)) { throw "desktop-agent.exe not found: $DesktopAgentExe (pass -DesktopAgentExe)" }

  if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
  New-Item -ItemType Directory -Force (Join-Path $stage 'bridge\desktop-mcp'), (Join-Path $stage 'desktop-agent'), (Join-Path $stage 'docs') | Out-Null

  Copy-Item (Join-Path $PSScriptRoot 'setup.ps1'), (Join-Path $PSScriptRoot 'setup.cmd'), (Join-Path $PSScriptRoot 'README.txt') $stage
  $gwFiles = 'gateway.py', 'precision_tools.py', 'check_gateway.py', 'requirements.txt', 'start-gateway.ps1', 'swap-gateway.ps1',
             'backup-bridge-state.ps1', 'control-stop.ps1', 'control-run.ps1', 'pc-bridge.config.sample.json',
           'desktop-mcp.config.sample.json'
  foreach ($f in $gwFiles) { Copy-Item (Join-Path $comp "gateway\$f") (Join-Path $stage 'bridge') }
  Get-ChildItem $DesktopMcpDir -File | Where-Object { $_.Extension -ne '.pdb' -and $_.Name -notlike '*.config.json' } |
    Copy-Item -Destination (Join-Path $stage 'bridge\desktop-mcp')
  Copy-Item $DesktopAgentExe (Join-Path $stage 'desktop-agent\desktop-agent.exe')
  Copy-Item (Join-Path $comp 'docs\*') (Join-Path $stage 'docs')
  Copy-Item (Join-Path $comp 'docs\agent-instructions.ja.md') (Join-Path $stage 'bridge')

  # never ship secrets or personal config
  $bad = Get-ChildItem $stage -Recurse -File | Where-Object { $_.Name -in 'api-key.txt', 'token.txt', 'pc-bridge.config.json', 'desktop-mcp.config.json' }
  if ($bad) { throw "refusing to package secrets/personal config: $($bad.FullName -join ', ')" }

  $daVer = try { ((& $DesktopAgentExe version | ConvertFrom-Json).data.clientVersion) } catch { '?' }
  @{ built = (Get-Date -Format s); desktopAgentVersion = $daVer; desktopMcpFrom = $DesktopMcpDir;
     desktopMcpSelfContained = -not (Test-Path (Join-Path $DesktopMcpDir 'desktop-mcp.runtimeconfig.json')) } |
    ConvertTo-Json | Set-Content (Join-Path $stage 'package-info.json') -Encoding UTF8

  if (Test-Path $Out) { Remove-Item $Out -Force }
  Compress-Archive -Path $stage -DestinationPath $Out
  Write-Output "PACKAGE_OK $Out $((Get-Item $Out).Length)"
} catch {
  Write-Output "PACKAGE_FAILED $($_.Exception.Message)"
  exit 1
}
