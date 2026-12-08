PC Bridge セットアップ（Agent Hands Kit - Copilot Studio 対応）
================================================================

この PC を Microsoft Copilot Studio のエージェントから操作できるようにします。

1. この ZIP をすべて展開し、setup.cmd をダブルクリックします。
   - Python 3.12 / Tailscale を winget で入れます（入っていれば飛ばします）。.NET は同梱なので不要です。
   - 初回だけ、desktop-agent の常駐タスク登録のため UAC の承認を 1 回求められます。
   - Tailscale のサインイン画面がブラウザで開きます。
2. 最後に表示される「MCP server URL」と、クリップボードに入った「Bearer <キー>」を
   Copilot Studio の登録で使います（キー本体は %USERPROFILE%\tools\copilot-bridge\api-key.txt）。
   キーはチャットやメモに貼らないでください。
3. 最終行が SETUP_OK であることを確認します。
   SETUP_PARTIAL の場合: PC 内（http://127.0.0.1:8765/mcp）では動いていますが、公開 URL が作れていません
   （Tailscale が入らない・サインインしていない等）。表示された理由を解消して setup.cmd を再実行します。
4. 操作させたいアプリのプロセス名を %USERPROFILE%\tools\copilot-bridge\desktop-mcp.config.json の
   allowProcesses に追加し、start-gateway.ps1 -Restart で再起動します。

Funnel の向き先ガード（-ForceFunnel）:
   この PC の Tailscale Funnel がすでに別のポートを向いている場合、setup は向き先を書き換えずに
   停止します（SETUP_FAILED）。判定は何も入れる前の事前チェックでも行うので、そこで止まった場合は
   PC に変更は加わっていません。Funnel の状態が読み取れない場合も、書き換えずに止まります。
   tailscale funnel status で向き先を確認し、置き換えてよい場合だけ setup.cmd -ForceFunnel で
   再実行してください。パッケージを試すときは、本番の Funnel に触れないよう -SkipTailscale を付けます。

Copilot Studio への登録・再登録・退避と復旧の手順:
   docs\copilot-studio-registration.ja.md
エージェントの指示文のひな形:
   docs\agent-instructions.ja.md

再実行しても安全です（既存の設定と API キーは保持し、先に退避フォルダーを作ります）。
オプション: setup.cmd -SkipTailscale（公開経路を自分で用意する） / -ForceFunnel（既存の Funnel の向き先を置き換える） / -UpdateDesktopAgent / -Port 8765
非常停止: PC で Ctrl+Alt+F12
