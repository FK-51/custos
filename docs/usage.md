# Custos の使い方

対象アプリ `my-app`（Node.js と Socket.IO のターン制のカードゲーム）を検証する例で、段階ごとのコマンドの流れを書く。場所と名前は例なので、自分の環境に合わせて読み替える。

## 前提

- .NET 10 SDK、Docker（Docker Compose を含む）、git。node はアダプタのテストだけで使う。
- 3つのリポジトリとデータの置き場所は、互いの外に置く（[段階0の指示書](stage0-instructions.md) 第3.1節、制約6）。

| 場所 | 例 |
|---|---|
| 対象アプリ（元のリポジトリ。読むだけ） | `~/work/my-app` |
| 対象アプリ（作業用の複製。AI が直す） | `~/work/my-app-work` |
| フレームワーク（このリポジトリ） | `~/work/custos` |
| 検証用リポジトリ | `~/work/my-app-custos` |
| データ（結果、記録、スナップショット、登録簿、秘密の値） | `~/work/var` |

CLI は `dotnet build src/Custos.Cli --artifacts-path <フレームワーク>/artifacts` で作る。場所は環境変数で渡すので、次のようなラッパー（例：`~/work/bin/custos`）を置いておくと楽になる。

```sh
#!/bin/sh
export CUSTOS_VERIFY_REPO="${CUSTOS_VERIFY_REPO:-$HOME/work/my-app-custos}"   # 検証用リポジトリ
export CUSTOS_DATA_DIR="${CUSTOS_DATA_DIR:-$HOME/work/var}"                 # データの置き場所
export CUSTOS_APP_REPO="${CUSTOS_APP_REPO:-$HOME/work/my-app}"              # 対象アプリ
export CUSTOS_READONLY_REPOS="${CUSTOS_READONLY_REPOS:-$HOME/work/my-app}"  # 書き込まないリポジトリ（: 区切り）。custos commit はここに書かない
export CUSTOS_FRAMEWORK_REPO="${CUSTOS_FRAMEWORK_REPO:-$HOME/work/custos}"  # フレームワーク
# DOCKER_HOST：省くと、colima のプロファイル custos のソケット（~/.colima/custos/docker.sock）があればそれ、なければ Docker の既定
exec dotnet "$CUSTOS_FRAMEWORK_REPO/artifacts/bin/Custos.Cli/debug/custos.dll" "$@"
```

## 段階ごとの流れ

```sh
export CUSTOS_APP_REPO=~/work/my-app-work
cd ~/work

# 段階0：土台
./bin/custos config check
./bin/custos up                         # イメージを作り、閉じたネットワークで起動し、初期のスナップショットを取る
./bin/custos conformance --stage 0      # A、B、C、E の必須項目（成熟度レベル1）
./bin/custos conformance --all-breakage # わざと壊す確認

# 段階1：機械判定（AIを使わない）
./bin/custos stage1 --games 3           # ボットの対局、局面の検査、宣言と実態のずれ、隠し情報となりすまし、ファジング、静的解析
./bin/custos bug export                 # 登録簿を検証用リポジトリの registry/ に書き出す

# 段階2：再現性（テスト用ビルド）
./bin/custos up --build test
./bin/custos conformance --item A-1,B-3,B-4,B-5,D-1,D-2,D-3,D-4
./bin/custos replay && ./bin/custos determinism --runs 3
./bin/custos probe time && ./bin/custos probe disruption

# 段階3：探索と修正のループ（API キーがなければ --agent scripted）
./bin/custos ledger build
./bin/custos loop --iterations 1 --agent scripted
./bin/custos loop --iterations 1 --explorer-agent claude-code --fixer-agent codex   # 探索役と修正役に別のエージェント（--agent config なら agents.yaml の割り当て）
./bin/custos fix --bug BUG-0042 --agent claude-code   # 登録簿の不具合を修正役に直させる（ループで直せなかったもの）
./bin/custos hidden run

# 段階4：校正と統計
./bin/custos seeds check && ./bin/custos calibrate
./bin/custos verifier measure --agent claude-code   # 検証役の感度（「誤り」の指摘の理由を仲裁役が確かめ、校正用バグと合うものだけを数える）
./bin/custos canary && ./bin/custos sample --agent claude-code && ./bin/custos maturity && ./bin/custos release
./bin/custos sample resolve --report E004 --decision not_error --reason "seq 7011 は山札切れの比べ合いの通知"   # 仲裁役が決められなかった食い違いを人間が決める

# 段階5：性能
./bin/custos up --profile mini-1
./bin/custos perf run --runs 3 && ./bin/custos perf capacity

# 段階6：広げる
./bin/custos selftest                   # 参照アプリ（既知のバグ入り）でフレームワーク自体の回帰テスト
./bin/custos template init <dir>        # 2つ目のアプリのひな形
./bin/custos instructions init          # 対象アプリの CLAUDE.md（と、あれば AGENTS.md・GEMINI.md）に、custos の AI 向けの指示書を参照する節を書く
./bin/custos reference check            # 参照モデルとの食い違い（参照モデルは参照モデル役が書く）

# いつでも
./bin/custos testapi check --url http://127.0.0.1:3999 --public-url … --prod-url …   # テスト用API の自己検査（ドライバなしで回る。docs/agents/adapter.md 第5.1節）
./bin/custos dashboard                  # 検証の状況をブラウザで見る（http://127.0.0.1:8765/。読むだけ）
```

## AIエージェント（役を動かすもの）

まとめた使い方は [README.md](../README.md) の「AI エージェント」にある（エージェントの選び方、準備、止まるとき、開発エージェント向けの指示書）。

- 使えるエージェント：`claude-code`（Claude Code）、`codex`（Codex CLI）、`gemini-cli`（Gemini CLI）。コマンドの `--agent` に書けるのは、これらと `scripted`（AI を使わない代役。省いたときの既定）、`config`（`agents.yaml` の役ごとの割り当て）。知らない名前はエラーになる。`agents.yaml` の `agent` も、知らない名前は書式の誤りになる。
- `loop` は、探索役と修正役のエージェントを `--explorer-agent`、`--fixer-agent` で別々に選べる（なければ `--agent`）。モデルは、`agents.yaml` でその役に同じエージェントを割り当てていれば、そのモデルを使う。
- サンドボックスのイメージには、`agents.yaml` で役に割り当てたエージェントだけが入る（`agents.yaml` がなければ Claude Code）。割り当てていないエージェントを `--agent` で選ぶと、イメージに入っていないというエラーになる。割り当ててから `custos up` で作り直す。
- モデルの API の宛先を、`environment.yaml` の `egress_allow` に書く：`api.anthropic.com:443`（Claude Code）、`api.openai.com:443`（Codex）、`generativelanguage.googleapis.com:443`（Gemini CLI）。足りなければ `custos config check` が警告する。
- 役を起動する前に、作業用の複製にある指示のファイル（CLAUDE.md、AGENTS.md、GEMINI.md、`.claude/`、`.codex/`、`.gemini/`）を、起動の間だけ隠す。役が後から置いたものは消す（設計書 第12.6節）。

### Claude Code

- 起動は `claude -p --output-format json --json-schema … --max-budget-usd …` を、サンドボックスのコンテナの中で行う。指示は標準入力で渡し、使えるツールは `--tools` で絞る。
- 認証：`ANTHROPIC_API_KEY` が CLI を動かす環境にあれば、それを渡して `--bare` で起動する（ファイルには書かない）。なければ、ホストの Claude のログイン（`~/.claude/.credentials.json`。`CUSTOS_CLAUDE_CREDENTIALS` で変えられる）のアクセストークンだけを渡し、`--setting-sources user` で起動する。ホストで一度 `claude` を起動してログインしておく。
- rootless の Docker では、役をコンテナの root（`IS_SANDBOX=1`）で動かす（作業用の複製がコンテナの中で root の持ち物に見えるため。設計書 第12.6節）。
- モデルの API への通信は、`custos up --egress` で起動する出口のプロキシ（許可した宛先だけ）を通る。

### Codex CLI

- 起動は `codex exec --json --ephemeral --ignore-user-config --ignore-rules -` を、サンドボックスのコンテナの中で行う。設定と記憶は毎回作り直す空の `CODEX_HOME` に置く。
- 認証：API キーだけ。`CODEX_API_KEY`（なければ `OPENAI_API_KEY`）を、コンテナの中の codex に `CODEX_API_KEY` で渡す。ChatGPT のログインは使わない。
- 役の指示と依頼を1つの文にして標準入力で渡す。答えの形（JSON スキーマ）は文で伝え、最後の返答から JSON を取り出す（`--output-schema` は、OpenAI の厳密なスキーマの決まりに役の答えの形が合わないので使わない）。
- 道具は1つずつは絞れない。道具なしの役（検証役、仲裁役）は `--disable shell_tool` と `--sandbox read-only`、ほかの役は `--dangerously-bypass-approvals-and-sandbox`（コンテナがサンドボックス）。
- 利用料（USD）は報告されないので、レポートのコスト欄はトークン数と時間だけ。API に届かないと、codex は待ち続ける（30分で打ち切る）。

### Gemini CLI

- 起動は `gemini --output-format json --prompt …` を、サンドボックスのコンテナの中で行う。設定は毎回作り直す空の `GEMINI_CLI_HOME` の `settings.json` に置き、使える道具（`tools.core`、`tools.exclude`）を絞り、`GEMINI.md` を読ませない（`context.fileName` を存在しない名前にする）。
- 認証：API キーだけ（`GEMINI_API_KEY`）。
- 役の指示と依頼を1つの文にして標準入力で渡す。答えの形は文で伝え、答え（`response`）から JSON を取り出す。利用料（USD）は報告されない。

### 役ごと

- 仲裁役（`agents.yaml` の `arbiter`）：検証役の「誤り」の指摘を、記録とルールで確かめる。感度の測定（`verifier measure`）では、指摘が校正用バグの誤りを指しているかを判定し、抜き取り（`sample`）では、指摘が記録で裏付けられるかを判定する（設計書 第21.2節、第21.5節）。ツールは渡さない。

## ドライバを書かせる（適合キット）

ドライバ（`drivers/<名前>/`）は、アプリと話す部品と、基盤の生の記録から事実を作る部品である。判定はしない（境界は `docs/architecture.md`、契約は `kit/spec/driver-contract.md`）。
新しいドライバは、アダプタ作成役（AI）に書かせ、適合キット（`custos adapter verify`）で判定してから取り込む。

1. **題材を用意する**（題材作成役 `kit_author`、または人間）。書き方は `kit/spec/subject.md` と `kit/spec/truth-log.md`。
   - 見える題材は `kit/visible/<ドライバ>/<題材>/`、隠しの題材は非公開のリポジトリ（環境変数 `CUSTOS_KIT_HIDDEN` で指す）の `<ドライバ>/<題材>/`。フレームワークのリポジトリには隠しの題材を置かない。
   - 穴なしの版、穴入りの版（`holes/*.patch`）、真実の記録、シナリオをそろえ、穴と判定器の対応は `kit.yaml` にだけ書く。題材は、プラットフォームの種類ごとに一度、人間が確認する。
   - 穴の効き目は、いまのドライバ（あれば）で `custos adapter verify --driver <名前> --only sufficiency --quick` を回して確かめる。
2. **作成役の割り当てと隔離を確かめる**。
   ```sh
   custos adapter roles                                   # kit/agents.yaml：adapter_author と kit_author は別のモデル（differ）
   custos adapter sandbox-check --driver <名前> --role adapter_author --data-dir <dir>
   custos adapter sandbox-check --driver <名前> --role kit_author --data-dir <dir>
   ```
   作成役のサンドボックスには、役の作業場所だけをマウントする（アダプタ作成役：契約と事実の文書、見える題材、ドライバの複製、見える題材での結果。題材作成役：文書と見本の題材だけ）。
   隠しの題材、隠しの変異、キット、検証設定、ほかのアプリは見せず、指示のファイル（CLAUDE.md など）は写さない。出口はモデルの API だけ。
3. **アダプタ作成役を起動する**。回ごとに、役がドライバを書き、フレームワークがそれを複製（git worktree）に入れてビルドし、見える題材だけでキットを回して、結果を次の回に渡す。
   ```sh
   custos adapter author --driver <名前> --agent config --rounds 5 [--from-scratch] --data-dir <dir>
   ```
   `--agent` を省くと代役（何も変えない。手順の確かめ用）。AI はモデルの API に作業場所を送るので、明示したときだけ動かす。Claude のログインは `CUSTOS_CLAUDE_CREDENTIALS`（既定 `~/.claude/.credentials.json`）か `CLAUDE_CODE_OAUTH_TOKEN`。
4. **キットで判定する**（アダプタ作成役のサンドボックスの外で、人間かフレームワークが回す）。
   ```sh
   export CUSTOS_KIT_HIDDEN=<非公開のリポジトリ>
   custos adapter verify --driver <名前> --set all --data-dir <dir>      # 試行は既定 100 回。作業中は --quick（3 回）
   custos adapter mutants --driver <名前> --set all --data-dir <dir>     # 変異をすべて落とせるか（キットの検出力）
   ```
   七つの検査（観測、操作、制御、壊す確認、十分さ、隠しの題材、本番との一致）の合否と根拠を表で出し、記録（キット・題材・ドライバの版、`result_hash`）を `<dir>/kit/records/` に残す。
   見える題材だけ合格して隠しの題材で落ちるドライバは不合格。宣言していない能力の穴は対象から外し、外したことを書く。
5. **取り込む**。
   ```sh
   custos adapter accept --driver <名前> --data-dir <dir>
   ```
   いまのドライバとキットの版で、`--set all`・試行 100 回以上・全検査・手元の変更なしの合格の記録があるときだけ、`kit/accepted/<名前>.json` に取り込みの記録を残す。
6. **本番アプリでの常時の自己検査**：毎回の実行の後に `custos adapter coverage` で、ドライバが事実にできた割合（件数とバイト数）、読めなかったもの、読めなかった状態のキー、
   完了待ちの直後の出来事を見る。しきい値（既定 90%）を下回ると、結果に印を付け、`custos maturity` に出す（アプリの不具合とは別の「アダプタの範囲」の指摘）。

## 結果

- `var/results/runs/<番号>-<種類>/`：判定の結果と証拠。`manifest.json` と `ledger.jsonl` のハッシュの連鎖で改ざんを検査する（`custos results verify`）。
- `var/registry/bugs.db`：バグの登録簿（追記だけ）。`custos bug export` で検証用リポジトリの `registry/bugs.md` と `bugs.jsonl` に書き出す。
