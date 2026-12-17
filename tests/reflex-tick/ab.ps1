param([string]$Cond = 'idle', [int]$Pairs = 6, [string[]]$Modes = @('--multi-60'), [string]$OutDir = (Join-Path $env:TEMP 'reflex-ab'))
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File ab.ps1 -Cond idle -Pairs 6 -Modes --multi-60
# Live probe: opens its own test window and reads it with DXGI capture. Run on an idle desktop.
# Interleaved A/B: old (AHK_PROBE_REFLEX=0) and new (=1) alternate run by run so drift in background load hits both arms.
$exe = Join-Path $PSScriptRoot 'bin\Release\net10.0-windows10.0.19041.0\win-x64\ReflexTickTests.exe'
$dir = Join-Path $OutDir "ab-$Cond"; New-Item -ItemType Directory -Force $dir | Out-Null
foreach ($m in $Modes) {
  $name = if ($m -eq '--multi') { '170' } else { '60' }
  $per = @{ old = @(); new = @() }; $fails = @{ old = 0; new = 0 }; $preempt = @{ old = 0; new = 0 }
  foreach ($arm in 'old','new') { Remove-Item "$dir\loop-$name-$arm.txt" -EA SilentlyContinue }
  for ($p = 1; $p -le $Pairs; $p++) {
    $order = if ($p % 2) { @('old','new') } else { @('new','old') }
    foreach ($arm in $order) {
      $env:AHK_PROBE_REFLEX = if ($arm -eq 'new') { '1' } else { '0' }
      $tmp = "$dir\tmp.txt"; Remove-Item $tmp -EA SilentlyContinue; $env:AHK_PROBE_DUMP = $tmp
      $o = & $exe $m 2>&1 | Out-String; $o | Set-Content "$dir\run-$name-$arm-$p.log" -Encoding utf8
      if ($o -notmatch 'MULTI_TRACK_OK' -or -not (Test-Path $tmp)) { $fails[$arm]++; continue }
      if ($o -match 'SPIKECAUSE gc=(\d+) jit=(\d+) preempt=(\d+) busy=(\d+)') { $preempt[$arm] += [int]$matches[3] }
      $v = Get-Content $tmp; Add-Content "$dir\loop-$name-$arm.txt" $v
      $per[$arm] += @($v | ? { [double]::Parse($_, [Globalization.CultureInfo]::InvariantCulture) -gt 5 }).Count
    }
  }
  foreach ($arm in 'old','new') {
    $v = Get-Content "$dir\loop-$name-$arm.txt" | % { [double]::Parse($_, [Globalization.CultureInfo]::InvariantCulture) } | Sort-Object
    $n = $v.Count; $q = { param($x) $v[[Math]::Min($n - 1, [int][Math]::Ceiling($x * $n) - 1)] }
    "[ab-$Cond $name Hz $arm] runs=$($per[$arm].Count) failed=$($fails[$arm]) n=$n p50=$('{0:F3}' -f (& $q 0.5)) p95=$('{0:F3}' -f (& $q 0.95)) p99=$('{0:F3}' -f (& $q 0.99)) max=$('{0:F3}' -f $v[-1]) over5=$(@($v | ? { $_ -gt 5 }).Count) preempt=$($preempt[$arm]) perRun=$($per[$arm] -join ',')"
  }
}
