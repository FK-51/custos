# アダプタ適合キット：調査と境界の案（作業指示書 タスク1）

作業指示書は [adapter-kit-instructions.md](adapter-kit-instructions.md)。この文書は、そのタスク1（調査と境界の案）の結果である。

- 調べたコード：ブランチ `dev/adapter-kit` のコミット 5164ab3（main の上に、最初の繋ぎ込みを軽くする作業の途中の状態を載せたもの）。
- 調べ方：`src/Custos.Web.SocketIO` と、コンテナの中の部品（`Custos.SocketIO.Wire`、`Custos.Agent.*`）、`adapters/node-testapi` の全ファイルを読んだ。
- 人間の確認（指示書 第7章）は、作業の決まり（決め打ちで進め、最後にまとめて見せる）に従い、待たずに進めた。決め打ちした点は第7章に書く。

## 1. 指示書 第1.2節の表との照合

| 項目 | 指示書 | 実際 | 違い |
|---|---|---|---|
| `Custos.Web.SocketIO` | 約12,300行 | 13,073行 | 繋ぎ込みの作業で Onboarding/（581行）と Adapter/WebOnboarding.cs（115行）が増えた。それを除くと 12,377行で一致 |
| プラットフォームに固有の部分（Adapter、Docker、Lab、Records、Scenarios、State） | 約3,200行 | 3,369行 | WebOnboarding.cs の分だけ多い |
| 共通にできる部分（Agents、Calibration、Conformance、Determinism、Judges、Performance、Probes、Repro、Analysis） | 約9,100行 | 9,123行 | 一致 |
| コンテナの中の部品 | 約5,300行 | 5,263行（Wire 1,790、Proxy 1,270、Client 1,460、Browser 368、Ops 375） | 一致。ほかに `Custos.Agent.Common`（481行。RPC の土台と隔離の検査）がある |
| アプリの中で動く部品 | `index.js` 47行 | `index.js` 47行 ＋ `lib/` 1,235行（activity、clock、faults、prng、seed、server、testapi）＋テスト 447行 | **違う**。テスト用API の本体は lib/ にある |
| `RecordEntry` が Socket.IO の形を前提にしている | はい | はい | 一致（`kind` が conn、http、eio、ws。eio の欄に sid、eio、sio、nsp、event_name、args、ack） |
| 判定器と検査が記録を直接読む | はい | はい | 一致（第3節に全箇所） |

指示書にない事実：

- 参照アプリの `app.yaml` は `test_api: none`。参照アプリにはテスト用API が入っていないので、時計・乱数・アプリの中の settle の経路は、参照アプリでは動かない。
- 参照アプリの検証設定には、適合テスト用のシナリオ（reset-probe、game-start、ui-create、judge-positives、state-coverage）がなく、`nodes.sandbox: false`、公開のホスト名に `test` を含む。そのため、適合テストの必須項目のうち A-3、B-1、B-2、C-1、C-2、D-1、E-3、E-4 は、作り替えの前から不合格か「実行できず」である（第5節）。
- 完了待ち（settle）は、いまはアプリの中の `/__verify/settle` ではなく、基盤の静けさの検査（記録用のプロキシの動きと DB のファイルの変化）で行っている。`/__verify/settle` は、A-5 と時間の検査でしか呼ばれない。

## 2. 四つの層への割り当て

層の名前：**C** 共通コア、**F** Web 群の基盤、**D** web-socketio のドライバ、**A** アプリ固有の設定。

### 2.1 Custos.Web.SocketIO

| フォルダ・ファイル | 行 | 層 | 理由・切り方 |
|---|---|---|---|
| Adapter/WebSocketIOAdapter.cs | 298 | F＋C | 組み立ての根（Lab を作る）は、基盤とドライバを組み合わせる窓口になる。検証環境の操作は F。`record show` の表示（eio の行）は事実の表示に変える。適合テストの組（WebConformanceSuite）は C へ |
| Adapter/WebCapabilities.cs | 231 | C | 契約の各面から、Lab に結びついた実行器へ渡すだけ。`Stack` の値 `node-socketio-sqlite` は共有の補正値の鍵なので変えない |
| Adapter/WebOnboarding.cs | 115 | D＋F＋C | `ReadMessages`（eio を ObservedMessage に変える）はドライバの事実づくりそのもの。スキーマと観測は F、宣言なしの検査は C |
| Agents/AgentLauncher.cs | 524 | C＋F | 依頼の型、指示のファイルを隠す処理、役の指示は C。`docker exec` とサンドボックスの書き込みの検査は F。探索役の指示にある `socket.io-client` と `socket.id` は D が渡す断片にする |
| Agents/ClaudeCodeLauncher.cs、CodexLauncher.cs、GeminiCliLauncher.cs | 563 | C | エージェントごとの引数・認証・出力の読み方。F が渡す「サンドボックスで実行する口」の上で動く |
| Agents/LoopRunner.cs | 492 | C | 探索・判定・登録・修正のループ。D から相手役の約束と利用者の接続の識別子、F から記録の範囲とリセットを受け取る |
| Agents/Reports.cs | 176 | C | レポートの機械チェック。事実と、D の識別子の対応の上で動く |
| Calibration/Arbiter.cs | 134 | C | 証拠の文だけを使う |
| Calibration/Calibration.cs | 480 | C | 校正用バグの品質、検出率、カナリア。F：パッチを当てたビルドとプロキシの規則。D：テスト用API の異常、送られた状態のハッシュ |
| Calibration/SeedAuthoring.cs | 408 | C | git とパッチの扱い。機械的な変異は TypeScript を前提にしている（差し替えられるようにする） |
| Calibration/VerifierSensitivity.cs | 412 | C | 証拠の文（EvidenceText）は、いまは eio の行を読んでいる。事実を読む形に変える |
| Conformance/WebConformance.cs、ItemsA〜E.cs | 2,028 | C＋F | 項目ごとの行き先は第3.3節 |
| Determinism/DeterminismRunner.cs | 349 | C | ハッシュと正規化。接続の順（ConnectionOrder）と送られた状態（SentNode）は、事実の接続と送受信で表せる。種と時計は D の制御 |
| Judges/JudgeContext.cs | 245 | C | 判定の起点、証拠の書き方、記録の SQL の表（sent、recv、acks、http）。表の列は検証設定の SQL から参照される契約なので、事実から同じ列を作る。http の表は F の生の記録から作る |
| Judges/Judges.cs | 510 | C | 汎用の判定器。止まった検査（Engine.IO の握手）は D の健康の確認、ログの決まった形（Node の例外）は F の知識 |
| Performance/PerfRunner.cs | 462 | C＋D＋F | 統計は C、`load.run` と握手の検査は D、cgroup・/proc・tc・`docker update` は F |
| Probes/*.cs | 1,750 | C（EventFuzzer の壊れた形は D） | 第3.1節 |
| Repro/*.cs | 531 | C | 再生の `docker exec` は F、時計とアプリの中の settle は D |
| Analysis/AnalyzerComponent.cs | 59 | F | 解析の外部コンポーネント（Docker で動かす） |
| Docker/AgentSession.cs、DockerCli.cs | 329 | F | `docker exec -i … serve` の上の RPC、docker の呼び出し。プロトコルを知らない |
| Lab/Lab.cs | 711 | F（一部 D、C） | 第3.4節。握手による健康の確認、テスト用API、残す異常、利用者のセッションは D。サンドボックスの複製、侵入のフラグは C |
| Lab/ComposeWriter.cs | 343 | F | client と attacker のサービスが Socket.IO のクライアントのイメージに決め打ちになっている（D が渡すイメージにする）。`--socketio-path` も D の設定。`Breaks`（わざと壊す確認の語彙）は C |
| Lab/ImageBuilder.cs | 300 | F | client のイメージとテスト用ビルド（node-testapi を写す）は D の部品、サンドボックスと解析のイメージは C の部品だが、作り方（発行、ダイジェストの固定、掃除）は F |
| Lab/LabState.cs | 73 | F | |
| Records/RecordStore.cs | 164 | F＋D | `Activity`、`Read`、`Http` は F。`Events`、`SocketIds`、`LatestBySocket` は D（事実と通信の中の状態の読み取り） |
| Scenarios/ScenarioRunner.cs | 591 | C＋D＋F | 手順の繰り返しと変数は C。connect、emit、wait、bot、raw_*、clock は D、browser_*、query、drop_connections、fault、restart_app は F |
| State/StateReader.cs | 214 | C＋F＋D | 振り分けと型の検査は C、SQL と画面は F、通信の中（socket）は D |
| Onboarding/ConfigAuthor.cs | 174 | C＋F | 役は C、ブラウザでの遊びは F |
| Onboarding/Observer.cs | 149 | F | 観測の要約は事実の上で C |
| Onboarding/SchemaReader.cs | 64 | F | SQLite の読み取り |
| Onboarding/UndeclaredProber.cs | 194 | C＋F | 事実の上の検査は C、DB の SQL は F |

### 2.2 コンテナの中の部品とアプリの中の部品

| 部品 | 行 | 層 | 理由・切り方 |
|---|---|---|---|
| Custos.SocketIO.Wire/EngineIo.cs、SocketIo.cs | 622 | D | Engine.IO v4 と Socket.IO v5 の読み書き |
| Custos.SocketIO.Wire/JsJson.cs | 253 | D | JavaScript の JSON.parse / stringify と同じ読み書き |
| Custos.SocketIO.Wire/Records.cs | 308 | F＋D | `RecordEntry` は F の欄（conn、http、ws）と D の欄（sid、eio、sio、args…）を一つの型に持つ。`RecordDecoder` は D |
| Custos.SocketIO.Wire/Http1.cs、WebSocketFrames.cs | 607 | F | HTTP/1.1 と WebSocket の枠。プロトコルに依らないので、基盤の側に移す |
| Custos.Agent.Proxy/ProxyServer.cs | 672 | F（解釈は D） | 第4.5節 |
| Custos.Agent.Proxy/RecordSink.cs、ProxyRules.cs、EgressProxy.cs、Program.cs | 598 | F | 規則のうちイベント名で当てるもの（`ForEvent`）と `--socketio-path` は D の知識 |
| Custos.Agent.Client/*（UserSession、RawClient、SocketPath、Bot、LoadRunner、Program） | 1,460 | D | Socket.IO の利用者、壊れた形の送信、ボット、負荷。ボットと負荷の手順そのものはプロトコルに依らないが、応答の速さのためにコンテナの中で回す |
| Custos.Agent.Browser | 368 | F | Playwright |
| Custos.Agent.Ops | 375 | F | SQLite の読み取り・バックアップ・復元・ハッシュ、管理側からの HTTP |
| Custos.Agent.Common | 481 | F | コンテナの中の RPC の土台と隔離の検査。ドライバのコンテナも使う |
| adapters/node-testapi | 1,282 | D | アプリの中の部品。時計（fake-timers）と ID の差し替え（base64id）は Socket.IO を前提にした既定値を持つ |
| deploy/*.Dockerfile | — | F（client は D、sandbox は C） | |
| templates/web-socketio/environment/testbuild | — | D | テスト用ビルドの作り方 |

### 2.3 迷うもの

- **ボットと負荷**：手順（選択肢の提示を待って返す）はプロトコルに依らないので共通コアに置けるが、いまはコンテナの中で回して応答を速くしている。振る舞いを変えないため、ドライバの能力（`ops.bot`、`ops.load`）として残す。能力を宣言しないドライバのために、共通コアの側の代わりを後で用意できる形にしておく。
- **ログの決まった形**（Node の `TypeError` など）：アプリの実行環境（Node）の知識で、プロトコル（Socket.IO）の知識ではない。基盤（Web 群の Node の構成）の側に置く。
- **完了待ち**：指示書はドライバの制御に置く。いまの実装は基盤の静けさの検査なので、ドライバが「どの通信を動きに数えるか」（生存確認を除く）を決め、基盤が DB の静けさを足す形にする。
- **静的解析**（npm の依存と JS/TS のソースの正規表現）：プロトコルではなくアプリの言語の知識。共通コアに残し、言語ごとの規則として扱う。

## 3. Socket.IO の形を直接読んでいる箇所

記号：**NF** 事実で表せる、**F** 基盤の水準（生の記録、HTTP のヘッダー）、**D:x** ドライバの能力 x が要る。

### 3.1 判定器、検査、再現性

| 場所 | 読んでいるもの | 用途 | 置き換え |
|---|---|---|---|
| JudgeContext.cs:47 | `Records.Activity().LastSeq` | 判定の範囲の起点 | F（生の記録の通し番号） |
| JudgeContext.cs:107-174 | 表 sent/recv/acks/http（sid、socket_id、event、payload＝第1引数、args、transport、ack、valid） | 検証設定の `sent_sql`、`cross_sql` が参照する | 事実から同じ列を作る。sid は接続の識別子、socket_id は AppId、payload は中身の第1要素、transport は事実の補足。http は F |
| Judges.cs:53 | `?EIO=4&transport=polling` の握手 | 止まっていないかの検査 | D の健康の確認 |
| Judges.cs:155 | socket.id の形の正規表現 | ログをまとめるときに ID を伏せる | ID の形を D から受け取る（いまは同じ正規表現を残す） |
| Judges.cs:269-305 | sid → socket.id、`Raw ?? Args`、`EventName ?? Sio` | 秘密の値と侵入のフラグの漏れ | NF（受け手の AppId、中身の正規形）。フラグの応答ヘッダーは F |
| Judges.cs:401-410 | `Events(since, "s2c")`、第1引数 | 送られた状態の路の許可リスト | NF |
| AuthorityProber.cs:51、88-113 | 状態（socket の source）、第1引数へ偽の値 | 宣言と実態のずれ | NF＋D の状態の読み取り |
| EventFuzzer.cs:147-152、257-333 | `raw.connect`/`raw.send`、引数の並びの変異、壊れた枠（`42[...` の途中で切る、未知の型、名前空間など） | ファジング | 引数の並びは中身（配列）で表す。壊れた枠は D:ops.raw |
| PhaseProber.cs:154、193、230-241、321-326 | 通し番号、socket の状態、sid → socket.id、受け手の利用者、`user.events`（クライアントが受け取ったもの） | 局面の検査 | NF（受け手の利用者）。クライアントの見たものは、事実の送受信（受け手がその利用者のもの）で置き換える |
| SecurityProber.cs:270-373 | `attack_start_seq`、`user.info` の socket_id、イベントの第1引数 | 予測できる秘密、XSS、席の乗っ取り | NF＋F（DB、ブラウザ） |
| ReferenceHarness.cs:51-67 | `Events(0, "s2c", name)`、第1引数 | 参照モデルとの照合 | NF |
| ReproRunners.cs:179-249 | テスト用API の時計と settle、`user.events`、`user.info.last_seq` | 制限時間の検査 | D:control.clock、control.settle。受け取ったものは事実で |
| DeterminismRunner.cs:116-252 | 種と時計、`LatestBySocket`、CONNECT の sid、送られたイベント | 決定性の等級 | D の制御＋NF |
| Observer.cs、UndeclaredProber.cs、WebOnboarding.cs | 通し番号の範囲、eio → ObservedMessage | 観測と宣言なしの検査 | NF（ObservedMessage は事実の送受信から作る） |

### 3.2 AI の役、校正、性能

| 場所 | 読んでいるもの | 置き換え |
|---|---|---|
| AgentLauncher.cs:418、440、475 | 役の指示の `socket.io-client`、`path:'/socket.io'`、`socket.id` | D が渡す「利用者としての話し方」の断片 |
| Reports.cs:38-171 | sid → socket.id、c2s のイベント、`JsJson.Stringify(Args)`、記録の範囲、表 | NF＋D の識別子。比べるときの正規形は保つ |
| LoopRunner.cs:97-199 | `user.info` の socket_id、記録の行を通し番号で切り出す | D の利用者と識別子の対応。証拠の切り出しは事実の範囲で |
| Arbiter.cs:101、VerifierSensitivity.cs:54-266 | events.jsonl を直接読んで証拠の文を作る | 事実から作る（AI に見せる文の形は変わる。AI を使わない基準には出ない） |
| Calibration.cs:171-176、351、463 | 送られた状態のハッシュ、`/socket.io` へのエラーの注入、`Injected` | NF。注入の経路は D の宣言する経路（`ProtocolPaths`） |
| Calibration.cs:314-470 | `/__verify/faults`、残す異常 | D:control.faults |
| PerfRunner.cs:90-102、267、451 | `load.run`、すべての s2c のイベントへの遅延、握手 | D:ops.load、D の健康の確認。イベントへの遅延は第4.5節 |

### 3.3 適合テスト

| 項目 | 観測するもの | ドライバの報告だけで決まるか | 移し先 |
|---|---|---|---|
| A-1 | 能力の宣言（app.yaml または `/__verify/capabilities`） | **はい**（自己申告） | C。宣言した能力の版の形を見る。中身の確認は A-5 とキット |
| A-2 | 設定の書式 | いいえ | C |
| A-3 | 状態の各キー（SQL は F、画面は F、socket は D） | 一部（socket のキー） | C（読み手を F と D が差す） |
| A-4 | 参照の実在 | いいえ | C |
| A-5 | 宣言した制御が 200 を返す | **はい**（応答だけで、効き目を見ない） | C。効き目はキットの制御の正しさで見る |
| B-1 | リセット後の DB のハッシュ（F）、古い接続（D の識別子と記録） | いいえ | C |
| B-2 | 完了待ちの後の反映（D の事実、F の DB） | いいえ | C（書き込み中の読み取りは F） |
| B-3 | 時計と種の応答 | **はい**（応答だけ） | C。効き目はキットの制御の正しさで見る |
| B-4、B-5 | 決定性（F の SQL、D の事実） | いいえ | C |
| C-1、C-2、C-3 | 画面、スクリーンショット、ログ | いいえ | F |
| C-4 | クライアントの報告（D）と記録（D の解釈を通した F の記録） | **弱い**（どちらもドライバの解釈を通る） | C。基盤の生の記録（本文のバイト列）と、ドライバの事実を突き合わせる形に直す |
| D-1、D-2 | 判定器の陽性と誤検出 | いいえ | C |
| D-3 | プロキシで遅延を入れたときの応答時間 | いいえ | F |
| D-4 | 解析の外部コンポーネントの自己確認 | はい（ドライバではない） | C |
| E-1〜E-5 | 隔離 | いいえ | F |
| F-1 | リソースプロファイル | いいえ | F |
| F-2〜F-4 | 負荷の結果（D の負荷の部品の報告） | **はい**（ドライバの部品の自己申告） | C（性能はキットの対象外。指示書 1.5） |

わざと壊す確認（10通り）は、どれもドライバに置かない。壊し方と不合格になるべき項目の対応（WebConformance.cs:49-61）はそのまま保つ。

### 3.4 Lab のメンバーとコンテナの RPC の行き先

- F：UpAsync、DownAsync、State、Project、PublicUrl、Records（生の記録）、OpsAsync、BrowserAsync、スナップショット、DbHash、QueryAsync、AppLogs、ContainerState、規則（rules.json）、接続を切る、プロキシの公開、Docker。
- D：ClientAsync、AttackerAsync（`user.*`、`users.*`、`bot.play`、`raw.*`、`load.run`）、TestApiAsync、HasTestApiAsync、StickyFaults、握手による健康の確認、`Records.Events`/`SocketIds`/`LatestBySocket`。
- C：ResetAsync の順番（F の手順と D の手順を並べる）、SettleAsync の判定（D の通信の静けさと F の DB の静けさ）、侵入のフラグ、サンドボックスの複製。
- コンテナの RPC：client と attacker の `user.*`、`bot.play`、`raw.*`、`load.run` はすべて Socket.IO に固有（D）。browser の `page.*`、ops の `db.*`、`http.request`、どのコンテナにもある `probe.*` はプロトコルに依らない（F）。

## 4. 事実の形とドライバの契約の案

実際の型は `src/Custos.Core/Facts/`、`src/Custos.Core/Drivers/` に置く（タスク2）。正規化の決まりと契約の説明は、作成役に見せる `kit/spec/` に置く。

### 4.1 事実

| 種類 | 型 | 中身 |
|---|---|---|
| 接続 | ConnectionFact | 接続の識別子、開いた／閉じた、利用者、アプリが付けた識別子（AppId）、通信の方式、閉じた理由 |
| 送受信 | MessageFact | 向き（ToApp／FromApp）、接続、利用者、通信路（Event、Request、Response、Frame）、名前、正規化した中身（大きければ大きさとハッシュだけ）、対応づけ（Correlation）、決まりに合うか（Valid、Error）、バイナリを含むか、生存確認か、補足（Meta） |
| 状態の観測 | StateFact | キー、誰の値か、利用者、値、出どころ |
| ログと異常 | LogFact | 出力の行、終了（コード、理由）、再起動 |
| 制御の結果 | ControlFact | settle、スナップショット、リセット（状態のハッシュが一致したか）、時計、乱数の種、異常 |
| 読めなかったもの | UnreadableFact | 範囲、理由、向き、接続、バイト数、先頭の一部 |

- すべての事実に、通し番号（ドライバが振る）、時点、ティック（ゲームだけ）、出どころ（生の記録の流れと、その通し番号の範囲）を付ける。
- 生の記録の流れは三つ：`traffic`（利用者側の通信）、`control`（ドライバが管理側からアプリへ送った制御）、`app_output`（アプリの出力と終了）。

### 4.2 正規化

JSON のキーは UTF-16 の符号単位の順、数値は倍精度で ECMAScript の Number::toString と同じ形、文字列は JSON.stringify と同じ逃がし方、1MiB を超える中身は大きさと SHA-256 だけ（Socket.IO の既定の上限と同じ）。詳しくは `kit/spec/facts.md`。

### 4.3 契約

| 面 | 型・メソッド |
|---|---|
| 能力の宣言 | `DriverDeclaration`（名前、版、契約の版、能力ごとの名前と版、基盤に渡すもの） |
| ライフサイクル | 起動と終了は基盤（Compose）。ドライバは `Deployment`（利用者として話す部品のイメージ、アプリの中の部品、プロトコルの経路、遮断する経路）を渡し、`HealthAsync` を持つ |
| 操作 | `OpenAsync`、`SendAsync`（直さずに送る。送れなければ NotSendable）、`CloseAsync`。壊れた形は `DriverInput.Raw`（ops.raw） |
| 観測 | `Facts(since)`、`ReadState`（通信の中の状態だけ） |
| 制御 | `SettleAsync`、`ResetAsync`（基盤が DB を戻す前と後）、`ClockAsync`、`SeedAsync`、`FaultAsync` |

ドライバには `DriverContext`（生の記録を読む口、利用者として話す部品を呼ぶ口、管理側からアプリへの口、書いてよい場所、設定）だけを渡す。Docker、検証設定、結果の保存先、判定器は渡さない。

### 4.4 ゲームエンジンでも成り立つか（設計書 第14.7節の .proto と照らす）

| 契約・事実 | Web（Socket.IO） | ゲームエンジン（gRPC、SDK） |
|---|---|---|
| 能力の宣言と版 | ドライバの宣言（＋テスト用API の `capabilities`） | `Hello` の能力（能力ごとの版）と `Welcome` での確定 |
| 接続の事実 | Engine.IO のセッション、socket.id | ゲームのクライアントの接続、プレイヤーの ID |
| 送受信の事実 | イベント（Event）、確認応答（Request／Response）、生存確認（Frame） | 入力（`input.send`）、通知（`Notification`）、命令と結果（`Command.id` ↔ `CommandResult`：Correlation） |
| 時点 | 時刻 | 時刻＋ティック（`Fact.Tick`） |
| 状態の観測 | 通信の中の値 | `state.get`、`state.subscribe`（出どころ sdk） |
| ログと異常 | Docker のログとコンテナの終了 | `Notification` のクラッシュとログ、プロセスの終了 |
| 制御 | テスト用API（settle、clock、seed、faults）＋基盤の DB の復元 | `snapshot.save`、`reset`、`seed.set`、`time.pause/step`、`fault.enable`（状態のハッシュは `state.hash`） |
| 出どころ | 記録用のプロキシの通し番号 | 受け口が記録したメッセージの通し番号（バイナリは .proto で読める形にして記録する。第14.7節「読みやすさ」） |
| 読めなかったもの | 解けなかった枠、未知の型 | .proto にない型、壊れたメッセージ |

ゲームでは、基盤はフレームワークの gRPC の受け口とゲームの実行の隔離、ドライバはエンジンごとの SDK と、受け口のメッセージを事実にする部分にあたる。契約の型はどれも Web に固有の語を持たない（Socket.IO に固有のものは `Meta` と、ドライバの中だけに置く）。

### 4.5 記録用のプロキシの分け方

- **基盤のプロキシ**は、プロトコルを解釈せずに、生の記録 `raw.jsonl` を書く。1行が1単位（接続の開閉、HTTP の要求、HTTP の応答、WebSocket のメッセージ、遮断、注入）で、すべての経路について通し番号を振る。本文は、ドライバが宣言したプロトコルの経路（`ProtocolPaths`）では base64 で行に入れ、ほかの経路は大きさとハッシュだけにする（いまと同じ範囲。静的なファイルで記録が膨らまないように）。
- **ドライバ**は、`raw.jsonl` を管理側で順に読み、Engine.IO と Socket.IO に解いて事実にする。解けなかったものは「読めなかったもの」にする。
- **完了待ちの「動き」**：いまはプロキシが ping/pong を動きに数えない判断をしている。これをドライバの分類（生存確認か、長いポーリングか）に移し、基盤は生の記録の時刻と開いている要求の一覧だけを出す。
- **イベント名で当てる異常の注入**（性能のカナリアの「すべての s2c のイベントに遅延」）：送る前に当てる必要があるので、生の記録からは作れない。ドライバが、イベント名の規則を、基盤のプロキシが当てられる本文の型（正規表現）に直して渡す。プロキシはドライバのコードを読み込まない。
- **作り替えの間**は、プロキシが `events.jsonl`（いまの形）も書き続け、ドライバの事実と突き合わせて同じ内容になることを確かめてから、読み手を事実に移す。

### 4.6 真実の記録の置き場所

- 題材は、真実の記録を、キットだけが持つ受け取り口（真実の受け口のコンテナ）へ送る。受け口と題材だけがつながる閉じたネットワークを使い、受け口の記録は名前付きのボリュームに置く。ドライバのコンテナと、利用者側のネットワークからは届かない。
- アプリの中の部品（テスト用API）は題材と同じプロセスで動くので、マウントの境目では隠せない。指示書のとおり、本番用ビルドとの一致（真実の記録の比較）と、コードの検査（真実の記録の名前、宛先を参照していないか）で確かめる。
- ホスト側で動くドライバのコード（C#）は、CLI と同じプロセスで動くので、技術的にはホストのファイルを読める。ドライバに渡すのは `DriverContext` だけにし、解析器（CUS010）で判定の名前空間を、キットのコードの検査で真実の記録の名前と置き場所を参照していないことを確かめる。ドライバをプロセスの外（コンテナ）で動かす形は、残りの課題とする。

## 5. 基準

### 5.1 取り方

- フレームワークの複製（git worktree、コミット 5164ab3）でビルドした CLI を使い、参照アプリと検証設定を、リポジトリの外（custos_test の下）に写して回す。作業中の編集がイメージに混ざらないよう、確認はいつも worktree で行う。
- 手順（`.claude/tools/adapter-kit/baseline.sh`。リポジトリの外の道具）：
  1. `config check`、`up`、`conformance`（全項目）
  2. `conformance --all-breakage`（わざと壊す確認）
  3. `stage1 --games 2 --seed 1 --rounds 1 --no-register`
  4. `up --build test`、`replay`、`determinism --runs 3`、`probe time`、`probe disruption`
  5. `ledger build`、`explore --agent scripted --targets 3 --seed 1`
  6. `seeds author --agent scripted --count 4 --seed 1`、`seeds check --decks 2`、`calibrate --games 2`
  7. `selftest`
- 抜き出すもの（`extract.py`）：所見の指紋（判定器、規則、指紋、宣言待ちか）、適合テストの項目ごとの合否、わざと壊す確認の結果、校正用バグの品質と検出、selftest の表。
- 比べ方：同じ手順を作り替えの後に回し、抜き出したものが一致すること（制約1）。決まった種でもぶれるもの（時刻に依る判定など）は、基準を2回取って、ぶれる指紋を分けて扱う。

### 5.2 結果

基準は2回取った。base-1 は参照アプリの検証設定そのまま、base-2 は段階2〜4まで回せるように足した検証設定（テスト用ビルド、決定性と代役の探索のシナリオ、校正用バグ3件）を重ねたもの（`FULL=1`）。

| 項目 | base-1 | base-2 | 作り替えの後（t5、コミット 53a76f5） |
|---|---|---|---|
| 適合テスト（本番用ビルド、最初の回） | 合格 11、不合格 5、実行できず 3、対象外 8（A-3、B-1、B-2、C-1、C-2、D-1、E-3、E-4 が通らない。シナリオとサンドボックスがない、ホスト名に test） | 合格 18、不合格 2（A-5、B-2）、対象外 7 | base-2 と同じ |
| わざと壊す確認 | 10/10 を検出 | 10/10 | 10/10（判定の文も、データの置き場所の違いを除いて同じ） |
| 段階1の所見 | 39 件（判定器と規則 17 種） | 40 件（18 種） | 40 件（18 種。指紋の違いは乱数の秘密の値によるものだけ） |
| selftest（参照アプリの既知のバグ） | 6/6 を検出 | （取っていない） | 6/6 を検出 |
| 校正（校正用バグ 3 件の検出） | 校正用バグなし | 0/3 | 1/3（S003。下の注） |
| 事実の照合（`record facts --check`） | - | - | 全23セッションで、いままでの記録と事実が1対1で一致 |

- 違いはすべて作り替えによるものではないことを、一件ずつ確かめた（作業記録 `.claude/logs/2026-12-12-adapter-kit.md` の t3、t5 の項）。
  決まった種でもぶれるもの：カナリアのプロキシの確率の規則（種なしの乱数）、秘密の値で変わる指紋、利用者側のボットが選択の要求を取りこぼして対局が止まること（8局に1局ほど。作り替えの前からのコード）。
- 注：t5 の校正で S003 が「見つかった」のは、S003 のビルドの1局目で、利用者側のボットが取りこぼして対局が止まったため（詰みの所見）。S003 そのものの検出ではない。

### 5.3 最初のアプリ

最初のアプリの複製での基準は取っていない。いつもの作業場所（Docker を動かすリモートのホスト）に届かず、手元にある最初のアプリの写しは古い版（git の管理の外）だった。結果を公開のリポジトリに書かない決まり（指示書 タスク1の4）にも合わせ、取るときは最初のアプリの検証用リポジトリに置く。

## 6. 作り替えの順番と、振る舞いを変えないための決まり

1. 事実の形と契約を Core に作る（タスク2）。
2. 基盤（`src/Custos.Web`）とドライバ（`drivers/web-socketio`）を切り出す。はじめは `IPlatformAdapter` を窓口に残し、中で基盤とドライバを呼ぶ（タスク3）。
3. プロキシに生の記録を足し、ドライバの事実が、いまの `events.jsonl` の解釈と同じ内容になることを、記録の写しで確かめる。
4. 判定の部品を、判定器 → 検査 → 再現性 → AI の役 → 校正 → 性能の順に、一つずつ共通コア（`src/Custos.Verification`）へ移し、事実を読む形にする。移すたびに基準と比べてコミットする（タスク4）。
5. 適合テストを契約から外し、項目を共通コアと基盤に分ける（タスク5）。

振る舞いを保つための決まり（調査で見つかった、いまの解釈の食い違いを保つ）：

- 記録の SQL の表（sent、recv、acks、http）の名前と列は変えない。`user` の列は、いまと同じく空にする。
- バイナリのイベントを含めるかどうかは、いまの読み手ごとに違う（含める：`Events`、`LatestBySocket`、SentNode。含めない：表、局面、秘密、観測）。事実に「バイナリを含む」を持たせ、読み手ごとに同じ選び方をする。
- 接続の識別子は、読み手ごとに Engine.IO の sid（観測、証拠の文）と socket.id（表、レポート、C-4）を使い分けている。事実は両方を持つ（接続の識別子と AppId）。
- 生存確認を動きに数えるかも読み手ごとに違う（B-1 は数え、B-2 は数えない）。事実に「生存確認か」を持たせる。
- 所見の指紋の作り方（判定器、規則、場所）は変えない。場所に使っているもの（イベント名、第1引数の路、変異の名前）は、事実から同じ文字列になるようにする。
- 通し番号の座標は、作り替えの後は生の記録の通し番号になる（いまの events.jsonl の番号とは別の数になる）。範囲の意味（since は含まない）は保つ。指紋は通し番号を使わないので、基準との比較には影響しない。

## 7. 決め打ちしたこと（人間の確認の代わり）

1. **共通コアの置き場所**：判定の部品は統計（Custos.Statistics）と登録簿（Custos.Registry）を使うので、Core には置けない。新しいプロジェクト `src/Custos.Verification` を作って置く。事実の形と契約（`Custos.Core.Facts`、`Custos.Core.Drivers`）は、指示書のとおり Core に置く。
2. **基盤**：`src/Custos.Web`（Lab、Docker、生の記録、ブラウザ、DB、隔離、Web に固有の適合テストの項目）。
3. **ドライバ**：`drivers/web-socketio/`（ホスト側のドライバ、Engine.IO と Socket.IO の読み書き、利用者として話すコンテナの部品、アプリの中の部品 `testapi/`）。
4. **ドライバはホストのプロセスの中で動かす**（利用者として話す部分はいまと同じくコンテナ）。プロセスの外で動かす形にすると隔離は強くなるが、作り替えが大きくなりすぎる。代わりに、渡すものを `DriverContext` に絞り、解析器とキットのコードの検査で確かめる（第4.6節）。
5. **プロキシの分け方**は第4.5節のとおり。プロキシにドライバのコードを読み込ませない。
6. **真実の記録**は、キットの受け口のコンテナが持つ（第4.6節）。
7. **基準**は参照アプリだけで取る（第5.3節）。
