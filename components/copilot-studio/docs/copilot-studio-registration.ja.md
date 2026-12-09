# Copilot Studio への登録手順（PC Bridge）

Agent Hands Kit の PC Bridge を Microsoft Copilot Studio のエージェントに MCP ツールとして登録し、
エージェントの会話からこの Windows PC を操作できるようにする手順です。
2026-12-08 の構築・再登録作業で実際に判明したこと（ツール一覧が実行時に更新されない問題、コネクタ削除時の参照エラー、
Bearer 認証の完全一致）を手順に織り込んでいます。

---

## 1. 全体像

```
Copilot Studio エージェント
   │  HTTPS  (Streamable HTTP MCP, ヘッダー  Authorization: Bearer <キー>)
   ▼
Tailscale Funnel  https://<PC名>.<tailnet>.ts.net/mcp     … 公開経路（PC のポートは外に開けない）
   ▼
gateway.py  http://127.0.0.1:8765/mcp                    … 認証の関所。/health だけ認証なし
   ├─ desktop-mcp.exe (stdio)  observe / click / type_text …   番号付き要素で操作（基本）
   ├─ precision_tools          click_at / capture / find_on_screen …  精密ツール（要素指定が効かない画面用）
   ├─ PC ツール                run_powershell / read_file / write_file / list_dir / pc_status
   └─ extraServers（任意）     他の stdio MCP サーバーを接頭辞付きで中継（例: CAD の sc_ ツール）
        ▼
desktop-agent.exe serve（常駐サーバー、タスク AronaDesktopAgent）… 実際の入力・画面取得
```

登録すると Copilot Studio 側には次の 2 つができます。**この 2 つは別物**で、トラブル時の扱いが違います。

| もの | どこにあるか | 中身 |
|---|---|---|
| **コネクタ**（MCP サーバーの登録） | Copilot Studio のツール／Power Apps の「カスタム コネクタ」 | サーバー名・URL・認証方式。**ツール一覧のキャッシュもここに紐づく** |
| **接続** | Power Apps の「接続」 | 実際に送るヘッダー値（`Bearer <キー>`） |

---

## 2. 前提

- Windows 10/11、PC にサインインしたまま（GUI 操作は対話セッションが必要）
- Copilot Studio でエージェントを編集・公開できる権限（環境で MCP / カスタムコネクタが許可されていること）
- Tailscale アカウント（Funnel を使える tailnet）。別の公開手段を使う場合は `-SkipTailscale` で導入し、
  `http://127.0.0.1:8765` を HTTPS で公開する仕組みを各自用意します

---

## 3. PC 側の導入

1. `PCBridge-Setup.zip` を展開し、`setup.cmd` をダブルクリックします
   （作り方: リポジトリで `components\copilot-studio\setup\build-package.ps1`）。
2. 途中で次が起きます。
   - winget による Python 3.12 / .NET 10 ランタイム / Tailscale の導入
   - desktop-agent の常駐タスク `AronaDesktopAgent` の登録（初回のみ UAC の承認が 1 回必要）
   - `%USERPROFILE%\tools\copilot-bridge` へのコピー、API キー `api-key.txt` の生成（既存のキーは保持）
   - ログオン時タスク `CopilotPCBridge`（pythonw、ウィンドウなし、落ちたら 1 分後に再起動）
   - Tailscale のサインイン（ブラウザが開く）と Funnel 有効化
3. 最後に表示される次の 3 点を Copilot Studio で使います。
   - **MCP サーバー URL** … `https://<PC名>.<tailnet>.ts.net/mcp`
   - **ヘッダー名** … `Authorization`
   - **ヘッダー値** … `Bearer <キー>`（クリップボードにコピー済み。キー本体は `api-key.txt`）
4. 最終行が `SETUP_OK <URL>` であることを確認します。
5. 操作を許可するアプリを `desktop-mcp.config.json` の `allowProcesses`（プロセス名）と `apps`（open_app の名前）に
   追加します。許可していないアプリへの入力はすべて拒否されます。変更後は `start-gateway.ps1 -Restart`。

### Funnel の向き先ガード（`-ForceFunnel`）

`setup.ps1` は、この PC の Tailscale Funnel / Serve がすでに **別のローカルポート** を向いている場合、
向き先を **書き換えずに停止** します（最終行 `SETUP_FAILED`、終了コード 1）。

- 判定は 2 回行われます。
  - **事前チェック**: 何も入れる前（バックアップ・コピー・タスク登録より前）。Tailscale が導入済みでサインイン済み
    （状態 Running）のときに行います。ここで止まった場合、PC には何も変更が加わっていません。
  - **公開ステップ（9/9）**: `tailscale up` の後、Funnel を設定する直前にもう一度行います。
- Funnel の **状態が読み取れない場合**（`tailscale funnel status` が失敗する場合）も、「未設定」とはみなさず、
  書き換えに進まずに止まります。
- 同じポート（既定 8765）を向いている場合や、Funnel が未設定の場合はそのまま進みます。
- 既存の向き先を置き換えてよいときだけ、`-ForceFunnel` を付けて再実行します
  （既存の Serve / Funnel 設定を `tailscale funnel reset` で消してから、`-Port` のポートに向け直します）。

```powershell
tailscale funnel status          # まず現在の向き先を確認する
setup.cmd -ForceFunnel           # 置き換えてよいと確認できた場合だけ
```

> 2026-12-08 の事例: 本番（8765）が動いている PC で、パッケージのテスト用インスタンス（8799）を Funnel 付きで
> 導入したため、Funnel がテスト側に切り替わり、Copilot Studio からの通信が本番キーで 401 になりました。
> **パッケージのテストでは必ず `-SkipTailscale`** と、本番と別の `-Dest` / `-Port` / `-TaskName` を使い、
> テストの前後で `tailscale funnel status` が本番ポートのままか確認してください。

---

## 4. 原則: 作り直す前に、必ず退避する

接続・コネクタ・ゲートウェイのどれかを **作り直す／入れ替える前に** 現在の状態を退避します。

```powershell
cd $env:USERPROFILE\tools\copilot-bridge
powershell -NoProfile -ExecutionPolicy Bypass -File backup-bridge-state.ps1 -Label reconnect
# 最終行: BACKUP_OK <フォルダー>
```

退避フォルダー `backup-<日時>-<ラベル>\` に入るもの:

| ファイル | 用途 |
|---|---|
| gateway.py ほか *.py / 設定 json / 起動スクリプト | ゲートウェイを元のコードに戻す |
| `api-key.txt` | 同じキーで接続を作り直す（**この PC の外に出さない**。チャット・チケット・メモに貼らない） |
| `task-CopilotPCBridge.xml` | ログオンタスクの復元 |
| `tailscale-serve-status.json` / `tailscale-funnel-status.txt` | 公開経路の確認 |
| `tools-snapshot.txt` | **その時点でサーバーが返すツール名と説明文**。再登録後の比較に使う |
| `RECOVERY-NOTES.txt` | Copilot Studio に入れる値（URL・ヘッダー名・値の形式）と戻し方 |

加えて、Copilot Studio 側の設定は画面からしか取れないので、作り直す前に次を控えておきます（キーは書かない）:
コネクタ名、サーバー名、URL、認証方式（API キー／ヘッダー／`Authorization`）、どのエージェントが使っているか、
エージェントの指示文（`docs\agent-instructions.ja.md` を土台にしている場合はその差分）。

**キーは変えないのが基本です。** キーを変えると既存の接続がすべて 401 になります。
変える場合は `api-key.txt` を差し替えてゲートウェイを再起動し、接続を新しい値で作り直します。

---

## 5. 新規登録（初回、または削除後の再登録）

1. Copilot Studio でエージェントを開き、**ツール → ツールの追加 → モデル コンテキスト プロトコル（MCP）→ 新しいツール（追加）**。
2. 入力:
   - サーバー名: `PC Bridge`（任意）
   - サーバーの説明: 例「この Windows PC を操作するツール群（画面操作・ファイル・PowerShell）」
   - サーバー URL: `https://<PC名>.<tailnet>.ts.net/mcp`（末尾 `/mcp` まで）
   - 認証: **API キー** ／ 種類: **ヘッダー** ／ ヘッダー名: **`Authorization`**
3. 作成後、接続の作成を求められたら **キー値に `Bearer <キー>` を入力**します（下の「認証の完全一致」参照）。
4. ツールの一覧画面で、サーバーが返すツールが **すべて** 表示されることを確認します
   （標準構成で 29 個 = 番号付き要素 9 + 精密 15 + PC 5。extraServers を足した分だけ増える）。
   `check_gateway.py --names` の結果、または退避した `tools-snapshot.txt` と突き合わせます。
5. 使わせるツールを有効にし、エージェントの指示文に `docs\agent-instructions.ja.md` の内容を入れます。
6. **公開**します。
7. **新しいチャット**を開いて確認します（第 8 章）。

### 認証の完全一致（重要）

ゲートウェイは `Authorization` ヘッダーが **`Bearer <キー>` と 1 文字違わず一致する** ときだけ通します。

| 送られる値 | 結果 |
|---|---|
| `Bearer 0123abcd…`（Bearer + 半角スペース 1 つ + キー） | OK |
| `0123abcd…`（キーだけ） | **401** |
| `bearer 0123…` / `Bearer  0123…`（スペース 2 つ） / 前後の空白・改行 / 引用符付き | **401** |

- Copilot Studio の API キー認証は、入力した値を **そのまま** ヘッダー値として送ります。`Bearer ` は自分で付けます。
- 貼り付け時に末尾の改行が入りやすいので、`setup` がクリップボードに入れた値をそのまま使うのが確実です。
- 401 かどうかはゲートウェイのログ `logs\gateway.log` の `POST /mcp ... 401` で分かります。

---

## 6. ツール一覧が実行時に更新されない場合 → コネクタ登録を削除して登録し直す

### 症状（2026-12-08 に実際に起きたこと）

- サーバー（ローカル・公開 URL とも）は 37 ツールを返す。
- ゲートウェイのログには Power Platform（Azure）からの `POST /mcp 200` が来ていて、**今のサーバーには繋がっている**。
- それでも実行時のエージェントが使えるのは **登録当時の 14 ツールだけ**。追加したツール（精密ツールなど）を
  「使えない」と答える。接続の作り直し・エージェントの再公開だけでは直らない。

### 原因の考え方

ツール一覧はコネクタ登録の時点のものが Copilot Studio 側に残り、実行時はそれが使われることがあります。
サーバー側でツールを足したり説明文を変えたりしても、**登録を作り直すまで実行時に反映されない** 前提で扱います。

### 手順

1. **退避**（第 4 章）。`tools-snapshot.txt` に「本来あるべきツール一覧」が入ります。
2. エージェントの **ツール一覧から PC Bridge ツールを削除（外す）**。
3. **エージェントを公開する。** ← 重要。外しただけで公開しないと、次の削除が参照エラーになります。
4. Power Apps（make.powerapps.com、同じ環境）→ **カスタム コネクタ** → PC Bridge のコネクタを **削除**。
   - このとき古い **接続** も一緒に消えます。そのため第 4 章の退避（とくにキーの所在と設定値の控え）が先に必要です。
5. 第 5 章の手順で **新規登録** → 新しい接続（`Bearer <キー>`）→ ツール一覧ですべて表示・有効を確認。
6. **公開**。
7. **新しいチャット**で、追加したツール（例: `cursor_state`、`capture`）を実際に呼ばせて確認（第 8 章）。

### 削除が「他のコンポーネントから参照されている」エラーになる場合

`... is referenced by 1 other components` のようなエラーでコネクタを削除できないときは、
**エージェントからツールを外した状態で、エージェントを一度公開してから** 削除します。
外しただけ（未公開）では公開版のエージェントがまだコネクタを参照しているため削除できません。
複数のエージェントで同じコネクタを使っている場合は、すべてのエージェントで「外す → 公開」をしてから削除します。

---

## 7. ゲートウェイのコードを入れ替えるとき

ツールの追加・説明文の変更などでゲートウェイを差し替える場合:

```powershell
cd $env:USERPROFILE\tools\copilot-bridge
powershell -NoProfile -ExecutionPolicy Bypass -File swap-gateway.ps1 -From <新しい gateway.py 等のあるフォルダー>
# 退避 → 差し替え → 再起動 → /health 失敗なら自動で元に戻す。最終行 SWAP_OK / SWAP_ROLLED_BACK / SWAP_FAILED
```

- このゲートウェイ経由で作業しているエージェント自身が実行すると、再起動で自分の接続が切れます。
  その場合は単発のスケジュールタスクなどで **切り離して** 実行します。
- **ツールの名前・数・説明文を変えたら、第 6 章の再登録が必要** と考えてください（変えたのがコードだけなら不要）。

---

## 8. 動作確認

| 段階 | 方法 | 期待結果 |
|---|---|---|
| ローカル | `python check_gateway.py --names` | `health=200 no-auth=401 wrong-key=401 key-without-Bearer=401`、ツール数、最終行 `CHECK_OK` |
| 公開 URL | `python check_gateway.py https://<PC名>.<tailnet>.ts.net/mcp` | 同上（Funnel 経由） |
| 実行時 | Copilot Studio の **新しいチャット**で「使えるツールの名前を全部挙げて」「cursor_state を実行して結果を教えて」 | 追加したツールが挙がり、実際の値（カーソル位置など）が返る。ログに `POST /mcp 200` |

実行時の確認は、必ず **公開後の新しいチャット** で行います（既存のチャットは古いツール一覧のまま）。

---

## 9. 復旧とトラブルシューティング

| 症状 | 確認・対処 |
|---|---|
| Copilot Studio で接続エラー / 401 | ヘッダー値が `Bearer <キー>` の完全一致か（第 5 章）。`logs\gateway.log` に 401 が出ているか |
| 接続できない（タイムアウト） | `http://127.0.0.1:8765/health` が 200 か → だめなら `start-gateway.ps1 -Restart`、`logs\gateway.log` を見る。200 なら `tailscale funnel status` |
| setup が `Tailscale Funnel/Serve already forwards to port ...` / `could not read 'tailscale funnel status'` で止まる | Funnel がすでに別ポートを向いている（または状態が読めない）ため、向き先を書き換えずに停止した。`tailscale funnel status` で確認し、置き換えてよい場合だけ `-ForceFunnel` で再実行（第 3 章「Funnel の向き先ガード」） |
| Copilot Studio から本番キーで 401 になるが、本番の `/health` は 200 | Funnel が別のインスタンス（テスト用など）を向いている可能性。`tailscale funnel status` の `proxy` が本番ポート（8765）か確認し、違えば `tailscale funnel --bg 8765` で戻す |
| ツール数が少ない / 追加ツールが使えない | サーバー側の数は `check_gateway.py --names`。サーバーが正しいのに実行時に少ない → 第 6 章の再登録 |
| observe 等だけ失敗する | `desktop-mcp` が見つからない（ログに `desktop-mcp not found`）か、操作対象が `allowProcesses` にない |
| 精密ツールが `REFUSED/ERROR: ... not in allowProcesses` | 対象プロセス名を `desktop-mcp.config.json` の `allowProcesses` に追加し再起動 |
| 精密ツールが `desktop-agent ... not found` / 応答なし | `Start-ScheduledTask AronaDesktopAgent`、`desktop-agent.exe status` |
| 入力が止まった（EMERGENCY_STOP） | PC で Ctrl+Alt+F12 が押された／`emergency_stop(stop)`。ユーザーの了承後に `emergency_stop(action="resume")` |
| コネクタを削除できない（参照エラー） | 第 6 章「ツールを外して公開してから削除」 |
| 差し替え後に起動しない | `swap-gateway.ps1` は自動で戻す。手動なら退避フォルダーの *.py を戻して `start-gateway.ps1 -Restart` |

元の状態に戻すときは、退避フォルダーの `RECOVERY-NOTES.txt` の順で:
ファイルを戻す → `start-gateway.ps1 -Restart` → `check_gateway.py` で `tools-snapshot.txt` と一致を確認 →
Copilot Studio 側は（コネクタを消していなければ）そのまま、消した場合は第 5 章で同じ URL・同じキーで再登録。

---

## 9.5 エージェントを途中で止める（1.1.0）

クラウドのエージェントは、こちらが返事をしなくても作業を続けます。チャットを閉じたりゲートウェイを止めたりせずに止めるには、PC で次を実行します。

```powershell
cd $env:USERPROFILE\tools\copilot-bridge
.\control-stop.ps1 -Message "いったん止めてください。PC を使います"   # 最終行 CONTROL_STOP_OK
.\control-run.ps1                                                     # 最終行 CONTROL_RUN_OK
```

- 停止中は、control_status 以外のすべてのツール（desktop-mcp・精密ツール・PC ツール・追加サーバー）が、実行される前に拒否されます。
- 拒否文は「操作をやめて状態を報告する」ようエージェントに伝え、-Message の文も添えます。
- control.json は呼び出しのたびに読むので、ゲートウェイの再起動も Copilot Studio での再登録も要りません。
- ただし、1.0.0 から 1.1.0 に入れ替えるとツールが1つ（control_status）増えます。実行時のツール一覧が更新されない場合は 6章の手順で登録し直します（拒否そのものは再登録しなくても効きます）。
- これは行儀のよいエージェントを止めるための関所です。サンドボックスではありません。Ctrl+Alt+F12（emergency_stop）は、これとは別に精密入力ツールを止めます。

## 10. 安全について

- ゲートウェイは 127.0.0.1 にだけ待ち受け、外からは Funnel 経由のみ。`/health` 以外はすべて Bearer キー必須。
  キーなしではゲートウェイ自体が起動しません。
- 入力は `allowProcesses` のアプリだけ。精密ツールは `guardWords`（`pc-bridge.config.json`）に書いた語が画面に
  出ているウィンドウへのクリックを拒否できます（例: `{"*": ["購入", "Purchase"]}`）。
- PC 側の非常停止: **Ctrl+Alt+F12**（全キー・ボタンを離し、以後の入力を拒否）。
- `run_powershell` / `write_file` は強力です。エージェントの指示文で「送信・投稿・公開・削除・購入・支払い・
  認証情報の入力はユーザーが明示した場合のみ」と縛ってください（`agent-instructions.ja.md` に入っています）。
- 不要になったら: Copilot Studio からツールを外して公開 → コネクタ削除 → `tailscale funnel reset`
  → タスク `CopilotPCBridge` を削除。
