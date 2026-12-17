# Windows向けComputer UseのOSS比較

Windows上で画面や音声を外部に送らずに比較できる機能を対象にした。有料サービスの専用クライアントは検証対象外。アプリ全体の成績やゲームの反応時間は、この表からは判断できない。

## モデルを使わない短文の解釈

ブラウザーの操作を想定し、新規タブ、次のタブ、前のタブ、ページ内検索、全選択、元に戻すの6種類を比較した。入力は[54件の共通データ](shortcut-cases.json)。期待したWindowsのキーの組み合わせを返した件数を示す。保留問題だけは、候補を出さなかった場合が正解。実入力は送信していない。

| 問題 | Agent Hands Kit | Freefall | Valen版 |
|---|---:|---:|---:|
| 英語の定型 | 6/6 | 5/6 | 6/6 |
| 日本語の定型 | 6/6 | 0/6 | 0/6 |
| 中国語の定型 | 0/6 | 0/6 | 6/6 |
| スペイン語の定型 | 0/6 | 2/6 | 0/6 |
| 英語の言い換え（開発用） | 6/6 | 5/6 | 5/6 |
| 否定・条件・複数操作などの保留 | 12/12 | 12/12 | 12/12 |
| 英語の追加表現 | 1/6 | 6/6 | 2/6 |
| 日本語の追加表現 | 2/6 | 0/6 | 0/6 |

AHKの英語の言い換えは初回3/6。丁寧表現とタブ移動の言い換えを実装した後、同じ問題で6/6になった。追加表現12件は変更後に作成し、結果に合わせた再調整はしていない。全方式とも未対応の正例は保留し、別の操作の提案はなかった。少数の手作り問題で、各方式の対応言語も違う。総合順位を付けるには不十分。

## 実際に呼び出した部分

- AHKの [ShortcutSuggestion.Match](../../components/desktop-agent/ShortcutSuggestion.cs) は日本語と英語の定型文から候補を1件返す。CLIの `desktop-agent suggest-key "次のタブ"` はオフラインで動き、候補を実行しない。前面アプリも確認しないため、候補をそのまま自動送信しない。
- [Freefall の instant.match](https://github.com/walidboulanouar/freefall/blob/4ddb9ab5ba59b7576f63ae4d8a7423344bd25bee/src/freefall/instant.py) に Windows と Google Chrome を指定。ブラウザー限定の操作を区別し、英語の揺れや明示したキーにも対応する。画面取得、推論、入力部は起動していない。
- [Valen Team の quickPlan](https://github.com/Valen-Team/open-skydive/blob/b08b1dc64ce98e0275ac124bb7f4f454e1231a73/src/fast.mjs) を desktop 有効、local モードで実行。中国語の短文が得意。より広い文法の処理、OCR、モデルによる再判断は評価範囲外。primary と control は ctrl として比較した。
- [localdive](https://github.com/EschatiaLabs/localdive) は公開資料の調査のみ。画面とアクセシビリティ情報で候補を作り、モデルの確信度が足りないときは確認を求める設計。今回のモデルなしの比較には含めていない。

## 再現方法

指定コミットの次のファイルだけをレビューして配置する。外部コードはGit管理外。配布アプリのインストール、APIキー、マイク、アカウント接続は不要。比較スクリプトはソースのハッシュを照合し、自動ダウンロードしない。

1. [Freefall](https://github.com/walidboulanouar/freefall/tree/4ddb9ab5ba59b7576f63ae4d8a7423344bd25bee/src/freefall) の `src/freefall/` から `instant.py`, `act/keys.py`, `platforms.py`, `commands.py`, `open_links.py`, `draw.py`, `tlds.py` を `tests/reflex-tick/bin/oss/freefall/` 以下に同じ構成で配置する。
2. [Valen Team](https://github.com/Valen-Team/open-skydive/tree/b08b1dc64ce98e0275ac124bb7f4f454e1231a73/src) の `src/` から `actions.mjs`, `local.mjs`, `fast.mjs` を `tests/reflex-tick/bin/oss/valen/` に配置する。各リポジトリのLICENSEも保持する。
3. リポジトリのルートから次を実行する。今回はPython 3.12とNode.js 26を使用した。

```powershell
dotnet build tests/reflex-tick -c Release
python -I -B -S tests/reflex-tick/compare_shortcuts.py
```

各行は問題群の正答数を表示する。`SHORTCUT_COMPARISON_OK` は集計完了を表す。低遅延制御とGPU追跡の測定は[実測記録](RESULTS.md)に分けて記載した。
