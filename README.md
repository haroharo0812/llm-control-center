# LLM コントロールセンター (llm-control-center)

ローカル LLM (LM Studio) と Claude (Anthropic API) を 1 つの画面から制御する C# WinForms アプリ (.NET 10)。
「どのモデルに・どのパラメーターで・何を送ってよいか・いくらまで使ってよいか」を規則として持ち、
問い合わせ 1 回ごとに次の順で処理して、何をしたかを画面と監査ログに残す。

```
① 入力検査   禁止語なら送らない / 個人情報 (メール・電話・カード番号・マイナンバー・API キー) を伏字 / 機密語ならローカル限定
② 経路決定   ルーティング規則 (語を含む・文字数) を上から評価 → 失敗時の予備経路
③ パラメーター調整   モデルが受け付けない項目を外す (例: Claude Opus 5.5 に temperature を送ると 400 → 送らない)
④ 予算・回数   「入力見積り + 出力上限いっぱい」で最悪の費用を出し、1 回 / 1 日の上限と 1 分あたり回数で止める
⑤ 呼び出し   一時エラー (429・5xx・時間切れ) は指数バックオフで再試行、だめなら予備経路へ
⑥ 出力検査   応答中の個人情報を伏字 / 監視語で警告
⑦ 監査ログ   JSONL に追記 (入力は伏字後の文だけ)。CSV に書き出せる
```

## 画面

| タブ | できること |
|---|---|
| 状況 | 接続先 (LM Studio・Claude・シミュレーター) の可否、本日の費用と上限、モデル別の回数・速度 |
| ローカルモデル | LM Studio のサーバー起動/停止、ダウンロード済み・読み込み済みモデルの一覧、**コンテキスト長・GPU オフロード・自動解放 (TTL)・同時実行数・識別子を指定した読み込み**、必要メモリの見積り、取り外し |
| チャット | 自動ルーティングか手動でプロファイルを選んで会話。ストリーミング表示・中止・思考の要約・右側に「この 1 回で何をしたか」 |
| プロファイル | モデル + パラメーターの組を編集。**送ると実際にどう直されるか (外す項目・既定値・上限・最大費用) をその場で表示** |
| ルール・制限 | ルーティング規則、予備経路、禁止語・ローカル限定語・監視語、予算、再試行、LM Studio の URL。**モデルに送らずに判定だけ試せる** |
| 比較・計測 | 同じ問いを複数プロファイルに投げ、初回トークンまでの秒数・全体秒数・tok/s・費用を比べる |
| 監査ログ | 一覧・絞り込み・モデル別/日別/プロファイル別の集計・CSV 出力 |

画面例は [docs/screenshots](docs/screenshots) (下記の自動撮影で作ったもの)。

## 対応する接続先

| 提供元 ID | 中身 | 備考 |
|---|---|---|
| `lmstudio` | LM Studio の OpenAI 互換 API (`/v1/chat/completions`, SSE) と CLI `lms` | temperature / top_p / seed / stop を送れる。費用 0 |
| `anthropic` | Anthropic 公式 C# SDK (`Anthropic` 12.55.0) の beta Messages API | effort・思考の要約・拒否時のサーバー側切替 (`fallbacks: "default"`) に対応。鍵は環境変数 `ANTHROPIC_API_KEY` から読み、ファイルに保存しない |
| `sim` | 通信しない検証用モデル (`sim-echo` / `sim-flaky` / `sim-slow` / `sim-pii`) | 再試行・中止・出力検査の動きを鍵なしで確かめる |

モデルごとの制約 (サンプリング指定の可否・effort の段階と既定値・出力上限・料金) は
[ModelCatalog.cs](src/LlmControl.Core/ModelCatalog.cs) にまとめてある。値は 2026-10 時点の Claude API の公開仕様に基づく。

## 使い方

```bash
dotnet run --project src/LlmControl.App
```

- 設定 (`settings.json`) と監査ログ (`audit.jsonl`) は `%LOCALAPPDATA%\LlmControlCenter` に置く (環境変数 `LLMCONTROL_DATA` で変更可)。
- ローカルモデルを使うには LM Studio と `lms` (既定は `%USERPROFILE%\.lmstudio\bin\lms.exe`) が必要。「ローカルモデル」タブからサーバーを起動して読み込む。
- Claude を使うには `ANTHROPIC_API_KEY` を環境変数に設定してから起動する。

### 自動撮影 (動作確認)

```bash
dotnet run --project src/LlmControl.App -- --shots docs/screenshots --live
```

一時フォルダに設定とログを作り、各画面を実際に操作して PNG と `report.txt` (確認項目の OK/NG) を書き出す。
`--live` を付けると LM Studio の実モデルも呼ぶ。普段の設定とログは使わない。

## テスト

```bash
dotnet test tests/LlmControl.Tests
```

69 件。パラメーター調整・個人情報の判定 (Luhn・マイナンバーのチェックデジット)・ルーティング・予算・
LM Studio の CLI 出力と SSE の解析 (実機の出力を使用)・Claude SDK が送る本文とヘッダー (偽の HTTP で確認)・
パイプライン (再試行・予備経路・ローカル限定・中止・監査ログに原文を残さない)・設定の保存・比較計測。

## 構成

```
src/LlmControl.Core   制御の本体 (画面に依存しない)
  ControlPipeline.cs   ①〜⑦の流れ
  ParameterPlanner.cs  モデルの仕様に合わせた送信値の調整
  ModelCatalog.cs      モデルごとの制約と料金
  Guardrails.cs        入出力の検査と個人情報の伏字
  Routing.cs           プロファイル・規則・経路決定
  Budget.cs            費用と回数の歯止め
  LmStudio.cs          lms CLI の操作と OpenAI 互換 API での生成
  AnthropicProvider.cs Claude (公式 SDK)
  SimulatedProvider.cs 検証用モデル
  AuditLog.cs / Settings.cs / Benchmark.cs
src/LlmControl.App    WinForms の画面
tests/LlmControl.Tests xUnit
```

## 確認できていないこと

- Claude への実際の通信は、この PC に API キーがないため試していない。送る本文・ヘッダー・ストリーミング応答の読み取りは偽の HTTP 応答で確認した。
- 拒否時のサーバー側切替が起きたときの `fallback` ブロックの読み取りは、実際の応答で確かめていない。
