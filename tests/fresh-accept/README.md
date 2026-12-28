# fresh-accept — speed-adopt item 1 (guarded DXGI screenshots)

Induced-change acceptance for `screenshot backend=dxgi-guarded`. The inducing side paints a
unique colour pair in its own small window, waits for DWM to compose (`DwmFlush`), records
the QPC, then asks the agent for a capture of that spot. Any returned image that shows an
older index is a **stale image**. Per trial it logs route, fallback reason, the painter's QPC,
the agent's requestQpc / presentQpc / acquireReturnQpc and the decoded colour (TSV), so the
two sides' times and contents can be matched afterwards.

Acceptance (impl-brief item 1): 200 induced changes with **zero stale images**, AND the DXGI
route must actually have been taken (a run where every capture fell back to GDI proves the
fallback, not DXGI freshness). Only then may `AHK_SHOT_BACKEND=dxgi-guarded` become a default.

```powershell
# a test instance beside the installed one (elevated if the installed one is elevated)
$env:DESKTOP_AGENT_PORT='8795'; $env:DESKTOP_AGENT_DIR="$PWD\agent8795"
Start-Process <path>\desktop-agent.exe serve      # with ahk_dxgi.dll beside it
dotnet run -c Release -- 200 flush dxgi-guarded 0 8795 "$PWD\agent8795\token.txt" .
dotnet run -c Release -- 200 noflush dxgi-guarded 0 8795 "$PWD\agent8795\token.txt" .   # stress, informative
```

Avoid 19:55-20:40 (scheduled desktop work) and check the foreground window first.

Result 2026-12-28 (non-elevated test instance, RTX 3090 170 Hz): 400/400 captures returned the
current image (0 stale) but **all** fell back to GDI with `no-new-frame`: Desktop Duplication
delivered no frame at all to a non-elevated process in this session (a minimal probe of the
unmodified ahk_dxgi.dll: 30/30 AcquireNextFrame(100 ms) timeouts). The DXGI route is therefore
unverified here and stays opt-in.
