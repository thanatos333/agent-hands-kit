# backup-bridge-state.ps1 - save everything needed to restore the PC Bridge BEFORE you change it
#   (before re-creating the Copilot Studio connection / connector, swapping gateway.py, or re-running setup)
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File backup-bridge-state.ps1 [-Label reconnect] [-NoKey]
#
# Creates <this folder>\backup-<yyyyMMdd-HHmmss>[-label]\ with:
#   gateway files and configs, api-key.txt (unless -NoKey; it stays on this PC - never paste it elsewhere),
#   the logon task definition, Tailscale serve/funnel status, the tool list the gateway returns right now,
#   and RECOVERY-NOTES.txt: what Copilot Studio must be given to reconnect (URL, header name, value format).
# Last line: BACKUP_OK <folder>  |  BACKUP_FAILED <reason>
param([string]$Label = '', [switch]$NoKey, [string]$TaskName = 'CopilotPCBridge')
$ErrorActionPreference = 'Stop'
$dir = $PSScriptRoot
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$name = if ($Label) { "backup-$stamp-$Label" } else { "backup-$stamp" }
$out = Join-Path $dir $name
New-Item -ItemType Directory -Force $out | Out-Null

try {
  $files = 'gateway.py', 'precision_tools.py', 'check_gateway.py', 'pc-bridge.config.json', 'desktop-mcp.config.json',
           'start-gateway.ps1', 'swap-gateway.ps1', 'requirements.txt', 'agent-instructions.ja.md'
  if (-not $NoKey) { $files += 'api-key.txt' }
  foreach ($f in $files) { $p = Join-Path $dir $f; if (Test-Path $p) { Copy-Item $p $out } }

  $port = 8765
  $cfgPath = Join-Path $dir 'pc-bridge.config.json'
  if (Test-Path $cfgPath) { $c = Get-Content $cfgPath -Raw | ConvertFrom-Json; if ($c.port) { $port = [int]$c.port } }

  # logon task
  $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
  if ($task) { Export-ScheduledTask -TaskName $TaskName | Set-Content (Join-Path $out "task-$TaskName.xml") -Encoding Unicode }

  # Tailscale (public URL)
  $ts = 'C:\Program Files\Tailscale\tailscale.exe'
  $dns = ''
  if (Test-Path $ts) {
    & $ts serve status --json 2>&1 | Out-File (Join-Path $out 'tailscale-serve-status.json') -Encoding utf8
    & $ts funnel status 2>&1 | Out-File (Join-Path $out 'tailscale-funnel-status.txt') -Encoding utf8
    try { $dns = ((& $ts status --json | ConvertFrom-Json).Self.DNSName).TrimEnd('.') } catch {}
  }

  # what the gateway returns right now (names and descriptions) - compare after re-registration
  $py = (Get-Command python -ErrorAction SilentlyContinue).Source
  $p312 = "$env:LOCALAPPDATA\Programs\Python\Python312\python.exe"; if (Test-Path $p312) { $py = $p312 }
  $chk = Join-Path $dir 'check_gateway.py'
  if ($py -and (Test-Path $chk)) {
    $urls = @("http://127.0.0.1:$port/mcp"); if ($dns) { $urls += "https://$dns/mcp" }
    & $py $chk @urls --descriptions 2>&1 | Out-File (Join-Path $out 'tools-snapshot.txt') -Encoding utf8
  }

  $keyNote = if ($NoKey) { '(not copied: -NoKey)' } else { "api-key.txt in this folder ($((Get-Item (Join-Path $dir 'api-key.txt')).Length) bytes)" }
  $publicUrl = if ($dns) { "https://$dns/mcp" } else { '(Tailscale not found - fill in your public URL)' }
  @"
PC Bridge recovery notes  ($stamp)
=====================================
MCP server URL (Copilot Studio)   : $publicUrl
Local URL                         : http://127.0.0.1:$port/mcp      health: GET /health (no auth) -> {"ok": true}
Transport                         : Streamable HTTP
Authentication (Copilot Studio)   : API key / parameter: header / header name: Authorization
Header value                      : Bearer <key>   (the word Bearer, ONE space, then the key - exact match,
                                    no quotes, no trailing space or newline)
Key                               : $keyNote - never paste the key into chats, tickets or other files
Logon task                        : $TaskName  (task-$TaskName.xml)
Tool list at backup time          : tools-snapshot.txt

Restore the gateway files         : copy the .py / .json files of this folder back, then start-gateway.ps1 -Restart
Restore the logon task            : Register-ScheduledTask -TaskName $TaskName -Xml (Get-Content task-$TaskName.xml -Raw) -Force
Re-create the Copilot Studio side : docs\copilot-studio-registration.ja.md (component folder), section 5 / 6
"@ | Set-Content (Join-Path $out 'RECOVERY-NOTES.txt') -Encoding UTF8

  Write-Output "BACKUP_OK $out"
} catch {
  Write-Output "BACKUP_FAILED $($_.Exception.Message)"
  exit 1
}
