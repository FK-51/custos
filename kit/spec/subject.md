# 適合キットの題材（kit.yaml と置き場所）

適合キット（`custos adapter verify`）は、題材アプリを動かし、ドライバの報告を題材の真実の記録（`truth-log.md`）と突き合わせる。
この文書は、題材の置き場所と `kit.yaml` の書き方を決める。題材作成役（`kit_author`）は、この文書と `truth-log.md` に沿って題材を作る。

## 置き場所

| 置き場所 | 中身 | 見せる相手 |
|---|---|---|
| `kit/visible/<ドライバ>/<題材>/` | 見える題材 | アダプタ作成役にも見せる |
| `<kit-hidden-repo>/<ドライバ>/<題材>/` | 隠しの題材。環境変数 `CUSTOS_KIT_HIDDEN` で指す非公開のリポジトリ | アダプタ作成役に見せない。フレームワークのリポジトリの中に置かない（キットが拒む） |

題材のディレクトリ：

```
kit.yaml        題材の宣言（下）。穴の一覧と、穴を見つけるべき判定器は、ここにだけ書く
app/            穴なしの版のアプリ（Dockerfile を含む）。真実の記録を書き、キットの制御の口を開く
holes/<穴>.patch 穴入りの版の差分（app/ に patch -p1 で当てる）。題材のコードに穴の目印を書かない
verify/         題材の検証設定（config、scenarios、environment/testbuild）。いつもの検証用リポジトリと同じ形
```

## kit.yaml

| 項目 | 意味 | 既定 |
|---|---|---|
| `name` | 題材の名前 | ディレクトリの名前 |
| `driver` | 対象のドライバ | （必須） |
| `app`、`verify` | アプリと検証設定のディレクトリ | `app`、`verify` |
| `control_port` | 題材の制御の口の番号（`KIT_CONTROL_PORT` として題材に渡す） | 3998 |
| `observe` | 観測の正しさで動かすシナリオ（`verify/scenarios` からの相対） | なし |
| `control.start` | 制御の正しさで、状態を変えて対局を始めるシナリオ | `two-players-start.yaml` |
| `control.bot_users` | ボットに打たせる利用者（`control.start` がつなぐ） | `[alice, bob]` |
| `control.seed_source` | 乱数の種で決まるはずの乱数の出どころ（真実の記録の `random` の `source`） | `deck` |
| `probe_event` | 操作の正しさで送る名前。題材は受け取ったものを真実の記録に書くだけで、状態を変えない | `kitEcho` |
| `holes` | 穴の一覧（下） | なし |
| `nondeterministic.random_sources` | 乱数の出どころの一覧（説明のため） | なし |
| `nondeterministic.paths` | 本番との一致で値を比べない路（`$.a.b` の形。送受信の中身の、オブジェクトの要素に当てる） | なし |

穴の項目：

| 項目 | 意味 |
|---|---|
| `id` | 穴の名前（`holes/<id>.patch`） |
| `description` | 穴の説明 |
| `judge`、`rule` | 穴を見つけるべき判定器と規則（所見の `judge` と `rule`） |
| `probe` | 判定器を動かす検査：`fuzz`（ファジング）、`security`（秘密と乗っ取り）、`phase`（局面）、`game`（ボットの対局と段階1の判定） |
| `needs` | 判定器が頼るドライバの能力。宣言していない能力の穴は、十分さの検査の対象から外し、外したことを結果に書く |

## 題材がすること

1. `KIT_TRUTH_PATH` があれば、真実の記録を書く（`truth-log.md`）。起動し直しても、通し番号はファイルの続きから。
2. `KIT_CONTROL_PORT` があれば、制御の口を開く（`GET /kit/state`、`POST /kit/unknown`、`POST /kit/hang`、`POST /kit/crash`）。
3. `KIT_SEED` があれば、乱数をその種で決める（本番との一致で、本番用ビルドとテスト用ビルドに同じ対局をさせる）。
4. `probe_event` の名前を受け取っても、状態を変えない（真実の記録の `recv` には書く）。
5. 時間で動く処理を、少なくとも一つ、1 秒より短いタイマーで持つ（制御の正しさの、時計を止める確かめに使う）。

## 穴の効き目

穴ごとに、穴入りの版でその判定器が所見を出し、穴なしの版で出さないことを、キットの十分さの検査で確かめる（`custos adapter verify`）。
題材を足したとき、または穴を変えたときは、いまの web-socketio のドライバで `--only sufficiency` を回し、穴がすべて見つかることを確かめてから、人間の確認を受ける。
