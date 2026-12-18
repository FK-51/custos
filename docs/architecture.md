# Custos の実装構成

設計書（docs/design.md）を実装するときの、部品の分け方と約束事をまとめる。設計書と食い違う場合は設計書を優先する。

## 1. 場所

| 場所 | 例 | 役割 |
|---|---|---|
| 対象アプリのリポジトリ | `~/work/my-app` | 読むだけ。ビルドの文脈としてだけ使う |
| フレームワークのリポジトリ | `~/work/custos` | このリポジトリ |
| 検証用リポジトリ | `~/work/my-app-custos` | `config/`（設定）、`environment/`（コンテナの定義）、`docs/`、`registry/`（登録簿の書き出し）、`seeds/`（校正用バグ）、`hidden-scenarios/`、`ledger/`、`keys/`（許可する鍵の公開鍵）、`rules/`、`reference-model/` |
| データの置き場所 | `~/work/var` | `results/`、`snapshots/`、`records/`、`control/`、`registry/bugs.db`、`secrets/`、`build/`、`compose/`、`sandbox/`、`docker-config/` |
| AIの作業用の複製 | `~/work/my-app-work` | 修正AIが書き込むアプリの複製。コミットは `custos commit` を通す |

`Workspace`（src/Custos.Core/Util/Workspace.cs）がこれらを持ち、互いの外にあることを検査する。

## 2. 実行時の構成（ローカル検証）

Docker（`DOCKER_HOST`。省くと、colima のプロファイル `custos` のソケット（`~/.colima/custos/docker.sock`）があればそれ、なければ Docker の既定。`DOCKER_CONFIG=<data>/docker-config`）。
compose のファイルは `environment.yaml` から生成し、`<data>/compose/` に置く。

| コンテナ | イメージ | ネットワーク | 役割 |
|---|---|---|---|
| `app` | 対象アプリの Dockerfile（変更しない） | appnet | 対象アプリ。DBの入ったディレクトリは名前付きボリューム `appdata` |
| `edge` | custos-proxy | usernet（公開ホスト名の別名を持つ）、appnet | 記録用のプロキシ。利用者側の通信を中継・記録する |
| `ops` | custos-ops | appnet | 管理側の操作。`appdata` と `<data>/snapshots` をマウントする |
| `client-N` / `attacker-N` | custos-client | usernet | Socket.IO のスクリプトクライアント |
| `browser` | custos-browser（Playwright の公式イメージ） | usernet | ブラウザ |
| `sandbox` | custos-sandbox（node:20-slim + git） | usernet | AI用サンドボックスの枠。対象アプリの複製だけを見せる |
| `egress`（段階3） | custos-egress | usernet、egressnet | モデルのAPIへの出口（許可した宛先だけ） |

- usernet と appnet は `internal: true`（外部への出口なし。名前の解決も外へ出ない）。
- 管理側（ホストの `custos`）から各コンテナへの操作は `docker exec -i`（標準入出力の JSON Lines）で行う。ネットワーク上の管理用の待ち受けは作らない。利用者側から管理側に届く経路がない。
- 記録は `edge` が `<data>/records/<セッション>/` に書く。管理側（ホスト）だけが読む。
- アプリのコンテナの環境変数とコマンドは本番（staging.compose.yml）と同じにする。

## 3. プロジェクト

| プロジェクト | 中身 | 依存 |
|---|---|---|
| Custos.Analyzers | 禁止構文の検出（CUS001〜005）、ドライバの境界（CUS010、CUS011：ドライバから判定の名前空間を参照させない） | - |
| Custos.Core | Util、Config、Results、Conformance、Maturity、Scenarios、Judging（Finding、TokenAnalysis）、Adapters（プラットフォームアダプタの契約。下の 3.1）、Agents（台帳、探索のレポートの形式、探索役と機械チェックの契約、修正役に渡すもの）、Calibration（校正用バグの置き場所、校正とカナリアの結果、検証役と仲裁役の判断） | YamlDotNet、Microsoft.Data.Sqlite |
| Custos.Statistics | 統計（上限、信頼区間、Mills、捕獲再捕獲、Goel-Okumoto、順位検定、ブートストラップ）、抜き取り検証の計算（集計、検証役の感度）、リリース判定、性能の妥当性と換算 | Custos.Core |
| Custos.Registry | バグの登録簿（SQLite。機械判定の所見の登録を含む）、コミットの入口（分類、署名、チェックポイント、取り込み口、監査） | Custos.Core |
| Custos.Protocol | ゲームエンジン向けプロトコルのメッセージの型（netstandard2.1）。いまは JSON-RPC の型を手で書いたもの。設計書 第14.7節で gRPC と `.proto` に変えたため、`.proto` から生成する形に置き換える予定（どこからも参照していない） | - |
| Custos.Web.Wire | Web 群の基盤の生の記録（raw.jsonl）の型と読み書き、HTTP/1.1 と WebSocket の枠の読み書き（プロトコルは解釈しない） | - |
| Custos.Verification | 共通コア（アダプタ適合キットの作業指示書 第4.1節）：プロトコルを知らない判定と検査。Judges（段階1の判定器）、Probes（ファジング、局面の検査、隠し情報となりすまし、ボットの対局、静的解析）、Repro（再生、制限時間、切断・再起動、参照モデル）、Determinism、Scenarios（シナリオの実行器）、State、Conformance（適合テストの共通の項目 A、B、C、D-1、D-2、F。Web 群の項目は基盤から足す）、Agents（レポートの機械チェック、探索役、修正役、ループ、エージェントの起動）、Calibration、Performance、Onboarding（観測、設定作成役、宣言なしの検査）、PlatformControl（リセットと完了待ちの組み合わせ）、Kit（適合キット：題材、真実の記録、七つの検査、変異、作成役、常時の自己検査）。ドライバの契約（事実と制御）と基盤の契約だけを使う | Core、Statistics、Registry |
| Custos.Web | Web 群の基盤（第4.1節の「プラットフォーム群の基盤」）：Lab（compose の生成、起動、イメージ、リセット）、Records（生の記録）、Docker、Agents（AI の役のサンドボックス、適合キットの作成役のサンドボックス）、Conformance（Web 群の項目 D-3、D-4、E-1〜E-5）、Performance（cgroup、/proc、tc）、Analysis、Drivers（ドライバに渡す口 `DriverContext`）。プロトコルは解釈しない | Core、Web.Wire、Verification |
| Custos.Web.SocketIO | `app.yaml` の `adapter: web-socketio` の組み立て（`WebSocketIOAdapter`：基盤と web-socketio のドライバをつなぎ、`IPlatform` と段階ごとの面を返す） | Core、Web、Verification、Drivers.WebSocketIO |
| Custos.Agent.Common | コンテナ内の部品の共通部分（JSON Lines の RPC、到達性の検査） | - |
| Custos.Agent.Proxy | 記録用のプロキシ（custos-proxy）。生の記録（raw.jsonl）だけを残す。プロトコルは読み解かない（メッセージ単位の異常の規則は、ドライバが正規表現と分割の形に直して渡す） | Common、Web.Wire |
| Custos.Agent.Ops | DBの読み取り・スナップショット・差し替え（custos-ops） | Common、Microsoft.Data.Sqlite |
| Custos.Agent.Browser | ブラウザ（custos-browser） | Common、Microsoft.Playwright |
| Custos.Cli | コマンド `custos`。検証環境は契約（`IPlatformAdapter`）を通して動かし、アダプタは `AdapterCatalog` で選ぶ | Core、Statistics、Registry（アダプタの実装は `AdapterCatalog` だけが参照する） |
| drivers/web-socketio | web-socketio のドライバ（アダプタ適合キットの作業指示書 第4.1節の「ドライバ」の層）：Custos.Drivers.WebSocketIO.Wire（Engine.IO v4、Socket.IO v5、JavaScript と同じ JSON の読み書き）、Custos.Drivers.WebSocketIO.Client（利用者として話すコンテナの部品 custos-client：スクリプトクライアント、相手役のボット、生のクライアント、負荷）、testapi（アプリの中の部品：Node 向けのテスト用API。テスト用ビルドに preload で組み込む） | Agent.Common、Web.Wire、SocketIOClient、@sinonjs/fake-timers |
| adapters/reference-model | 参照モデルの実行器（runner.js。管理側のネットワークなしのコンテナで動かす） | - |
| analyzers/image | 画像の解析の外部コンポーネント（Python。差分、崩れの検出。selfcheck で陽性と陰性を確かめる） | pillow、numpy（版を固定） |
| kit | 適合キットの文書（spec：ドライバの契約、事実の形、真実の記録、題材の書き方）、見える題材（visible/web-socketio/cardgame）、見える変異（mutants/visible）、作成役の割り当て（agents.yaml）、取り込みの記録（accepted/）。隠しの題材と隠しの変異は、非公開のリポジトリ（`CUSTOS_KIT_HIDDEN`）に置く | - |
| reference-app | 参照アプリ（既知のバグ6件入り）と、その検証用リポジトリ（verify/）。`custos selftest` で回帰テストに使う | socket.io、node:sqlite |
| templates/web-socketio | 2つ目のアプリのひな形（`custos template init`） | - |
| calibration/shared-corrections.json | プロジェクトをまたいで共有する、層ごとの校正の集計値 | - |
| tests/oracle-node | Socket.IO の読み解きの正解を作る Node.js のコード（テスト専用） | socket.io（アプリと同じ版） |

### 3.1 プラットフォームアダプタの契約（`Custos.Core.Adapters`）

設計書 第12.2節の層のうち、「プラットフォームアダプタ」と「共通コア」の境目。コマンド（`Custos.Cli`）は `IPlatformAdapter` だけを通して検証環境を動かし、アダプタの実装（いまは `Custos.Web.SocketIO` の `WebSocketIOAdapter` だけ）を直接使わない。

- どのアダプタを使うかは `app.yaml` の `adapter`（既定は `web-socketio`）で決まる。`Custos.Cli` の `AdapterCatalog` が名前から作る。アダプタを足すときは、契約を実装し、`AdapterCatalog` に1行足す。
- 契約は能力ごとの面に分ける。検証環境（`IVerificationEnvironment`：起動・片付け・スナップショット・リセット・完了待ち・シナリオ・状態・記録・ログ・部品の呼び出し）と適合テスト（`IConformanceSuite`）は必須。段階1の機械判定（`IMachineJudging`）、段階2の再現性（`IReproduction`）、段階3の AI の役（`IAgentRoles`）、段階4の校正（`ICalibration`）、段階5の性能（`IPerformance`）は、対応しなければ null を返す（設計書 第14.3節の能力の宣言）。null の面を使うコマンドは「アダプタ … は … に対応していません」で止まる。
- 結果（`Run`）を作って封をすること、登録簿への登録、表示、プラットフォームに依存しない計算（台帳、校正用バグの置き場所、抜き取りの集計、検証役の感度、リリース判定、成熟度）はコマンドの側（共通コア）が行う。アダプタは、渡された結果のディレクトリに証拠を書く。
- 段階1・校正の探索の組み立て（どの検査をどの順に回すか）もコマンドの側にあり、アダプタの面の操作を組み合わせる。

## 4. 約束事

- C# は Directory.Build.props の設定に従う（null許容参照型、警告はエラー、latest-recommended、自前アナライザー）。`dynamic`、`!`、`#pragma warning disable`、`#nullable disable`、抑止の属性は使わない。
- 文字列の比較は `StringComparison.Ordinal`、数値の書式は `CultureInfo.InvariantCulture`。
- JSON のキーは snake_case（`Custos.Core.Util.Json`）。
- 結果は `RunStore` の `Run` に書く（上書き不可、封をすると連鎖に足す）。
- テストは xunit.v3（Microsoft.Testing.Platform）。テストのメソッド名に `_` を使わない（CA1707）。

## 5. データの形

### 5.1 通信の記録（`<data>/records/<session>/raw.jsonl`）と事実

基盤（記録用のプロキシ）は、生の記録（`raw.jsonl`：接続の開始と終了、HTTP の要求と応答、WebSocket の枠。本文は base64）だけを残す。
ドライバが生の記録を読み解いて事実（接続、送受信、状態、ログ、制御、読めなかったもの）にする。事実の形は `kit/spec/facts.md`。
判定器は事実だけを読む（`custos record facts` で表示）。タスク3より前のセッションの `events.jsonl` は、作り替えの間だけ照合（`record facts --check`）に使う。
管理側の呼び出し（テスト用API など）は `control.jsonl`、完了待ちが返ったときの記録は `settles.jsonl`（アダプタの常時の自己検査に使う）。

### 5.2 コンテナ内の部品との RPC（JSON Lines、標準入出力）

要求：`{"id":1,"method":"user.emit","params":{...}}`。応答：`{"id":1,"result":{...}}` か `{"id":1,"error":{"message":"..."}}`。

### 5.3 シナリオ（`Custos.Core.Scenarios`）

操作の列。探索AIのレポートの「試した操作」、確認用シナリオ、隠しシナリオ、適合テストで共用し、決定的に再生できる形にする。

## 6. 段階との対応

| 段階 | 主な部品 |
|---|---|
| 0 | Config、Results、Conformance（A、B、C、E）、Wire、Proxy、Ops、Client、Browser、Web.SocketIO の起動・リセット・記録・状態・完了待ち、Registry（記録のみ） |
| 1 | 汎用の判定、ファジング、不変条件（SQL、送信された状態の SQL、写しの突き合わせ）、状態遷移と選択肢、隠し情報と再接続トークン、相手役のボット、適合テスト D |
| 2 | node-testapi、テスト用ビルド、再生、正直なクライアント同士の比較、制限時間、切断・再接続・再起動の注入、決定性の等級 |
| 3 | Agents（役割ごとの起動、`--bare`）、Ledger、Reports、攻撃AI、修正ループ、隠しシナリオ、署名と取り込み口 |
| 4 | Calibration（シード作成、校正用ビルド、層、カナリア）、Sampling、検証役の感度、リリース判定 |
| 5 | 負荷のボット、計測と妥当性、リソースプロファイル、換算係数 |
| 6 | 参照モデルの枠、ひな形、共有する補正値、参照アプリ、解析の外部コンポーネント |

## 7. コマンドの一覧

`custos --help` で表示する。段階ごとの主なコマンド：

| 段階 | コマンド |
|---|---|
| 0 | config check、up、down、status、snapshot save/list、reset、settle、state get/dump、record show、logs、call、scenario run、conformance、bug add/export、commit、results list/verify |
| 1 | judge、fuzz、probe phases、probe secrets、bot play、stage1 |
| 2 | replay、determinism、probe time、probe disruption |
| 3 | ledger build、explore、loop、hidden run、keys init、intake check |
| 4 | seeds check、calibrate、canary、sample、maturity、release |
| 5 | perf run、perf compare、perf capacity |
| 6 | template init、reference check、selftest、instructions init |
| いつでも | testapi check（テスト用API の自己検査）、dashboard（検証の状況の画面） |
| ドライバ | adapter verify、adapter mutants、adapter coverage、adapter roles、adapter sandbox-check、adapter author、adapter accept（適合キット。docs/usage.md の「ドライバを書かせる」） |

