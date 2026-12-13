# Custos

AI エージェントが書いたアプリを、AI エージェントに検証させるためのフレームワークです。名前はラテン語の「番人」から来ています（同じ名前のほかのソフトウェアとは関係ありません）。

- 人が全行をレビューする代わりに、検証環境と判定器を用意し、AI がバグを探して直すループを回します。
- 目標はバグがゼロだと証明することではありません。残っているバグの量を推定し、それをもとにリリースを判断します。
- 検証する側（判定器、検証環境、検証役の AI）そのものも検証します（適合テスト、カナリア、検証役の感度の測定）。

## 文書

| 文書 | 内容 |
|---|---|
| [docs/usage.md](docs/usage.md) | 使い方。最初の対象アプリを例にした、段階ごとのコマンドの流れ |
| [docs/design.md](docs/design.md) | 設計書。考え方と決まりごと。ほかの文書と食い違うときは、これが優先します |
| [docs/architecture.md](docs/architecture.md) | 実装の構成。部品の分け方と約束事 |
| [docs/agents/developer.md](docs/agents/developer.md) | アプリのコードを書く AI 向けの指示書 |
| [docs/agents/adapter.md](docs/agents/adapter.md) | アダプタのアプリ側（テスト用API とテスト用ビルド）を書く AI 向けの指示書。実装の仕方と確かめ方 |
| [docs/stage0-instructions.md](docs/stage0-instructions.md) | 開発の始めに、フレームワークを作る AI に渡した段階0の作業指示書（記録として残すもの）。コードのコメントの「段階0の指示書」はこれを指します |

## 置き場所

custos は、次の4つを互いの外に置いて使います。

| 場所 | 中身 |
|---|---|
| フレームワーク（このリポジトリ） | `custos` コマンドと、検証環境の部品 |
| 検証用リポジトリ（`<アプリ名>-custos`） | 設定（`config/`）、コンテナの定義、校正用のバグなど |
| 対象アプリ（作業用の複製） | AI が直すアプリのコード。コミットは `custos commit` を通します |
| データ | 結果、記録、スナップショット、バグの登録簿、秘密の値 |

## ビルドとテスト

.NET 10 SDK が要ります。検証環境を動かすには、Docker（Docker Compose を含む）も要ります。

```sh
dotnet build src/Custos.Cli --artifacts-path artifacts
dotnet test Custos.slnx --artifacts-path artifacts
```

`--artifacts-path` は、このリポジトリの中を指してください（テストがリポジトリの場所を探すため）。

---

## AI エージェント

custos で使う AI エージェントには、2種類あります。

| | 役のエージェント | 開発エージェント |
|---|---|---|
| 何をするか | 探索役、攻撃役、修正役、検証役、シード作成役、仲裁役 | アプリのコードを書く |
| 誰が起動するか | custos（サンドボックスのコンテナの中で） | 人（アプリのリポジトリで Claude Code などを動かす） |
| 指示 | custos が起動のたびに渡す | アプリのリポジトリの CLAUDE.md などから、custos の指示書（[developer.md](docs/agents/developer.md)）を参照させる |
| この文書の節 | [役のエージェント](#役のエージェント) | [開発エージェント向けの指示書](#開発エージェント向けの指示書) |

### 役のエージェント

#### 使えるエージェント

| 名前 | CLI（イメージに入る版） | 認証（CLI を動かす環境に置く） | モデルの API の宛先（egress_allow） |
|---|---|---|---|
| `claude-code` | Claude Code（2.1.331） | `ANTHROPIC_API_KEY`。なければ Claude のログイン（`~/.claude/.credentials.json`、`CLAUDE_CODE_OAUTH_TOKEN`） | `api.anthropic.com:443` |
| `codex` | Codex CLI（0.174.0） | `CODEX_API_KEY`（なければ `OPENAI_API_KEY`）。ChatGPT のログインは使わない | `api.openai.com:443` |
| `gemini-cli` | Gemini CLI（0.71.1） | `GEMINI_API_KEY`。Google のログインと Vertex AI は使わない | `generativelanguage.googleapis.com:443` |

鍵は、起動したエージェントのプロセスにだけ環境変数で渡し、ファイルには書きません。

#### 準備

1. 検証用リポジトリの `config/agents.yaml` で、役ごとにエージェントとモデルを割り当てる。

   ```yaml
   version: 1
   defaults:
     agent: claude-code
   roles:
     explorer:    { agent: claude-code, model: claude-sonnet-5-5 }
     fixer:       { agent: codex }                                # model を省くと、エージェントの既定のモデル
     verifier:    { agent: gemini-cli, model: gemini-3-pro }
     seed_author: { agent: claude-code, model: claude-opus-5-5 }
     arbiter:     { agent: claude-code, model: claude-opus-5-5 }
   constraints:
     - differ: [explorer, verifier]       # 同じエージェントとモデルの組にしない
   on_violation: warn                     # warn：警告だけ。error：設定の誤りにする
   ```

   - `agent` に書けるのは上の3つだけです。ほかの名前は書式の誤りになります。
   - 役に書かなかった項目には `defaults` を使います。agents.yaml がなければ、すべて `claude-code`（既定のモデル）です。

2. `config/environment.yaml` の `egress_allow` に、使うエージェントのモデルの API の宛先を書く。

   ```yaml
   egress_allow: ["api.anthropic.com:443", "api.openai.com:443", "generativelanguage.googleapis.com:443"]
   ```

3. 確かめる。

   ```sh
   custos config check
   ```

   宛先が足りないとき、`differ` に反するときは、警告（または誤り）が出ます。

4. 出口のプロキシを付けて、検証環境を起動する。

   ```sh
   custos up --egress
   ```

   サンドボックスのイメージには、agents.yaml で役に割り当てたエージェントだけが入ります。割り当てを変えると、次の `custos up` でイメージを作り直します。

#### コマンドでの選び方

役を使うコマンドは `--agent` を取ります。

| `--agent` の値 | 動き |
|---|---|
| 省略、`scripted` | 代役（AI を使わない機械的な手順）。費用がかからない |
| `config` | agents.yaml の役ごとの割り当て |
| `claude-code`、`codex`、`gemini-cli` | そのエージェント |

- モデルは、agents.yaml でその役に**同じエージェント**を割り当てているときだけ、そのモデルを使います。違うエージェントを `--agent` で選ぶと、エージェントの既定のモデルになります（別の会社のモデル名を渡さないため）。
- `loop` は、探索役と修正役を別々に選べます。役ごとの指定（`--explorer-agent`、`--fixer-agent`）が `--agent` より優先します。

```sh
custos explore --agent config                          # 探索役：agents.yaml の explorer
custos explore --role attacker --agent codex           # 攻撃役：Codex（既定のモデル）
custos loop --explorer-agent claude-code --fixer-agent codex
custos loop --agent config --fixer-agent scripted      # 探索は agents.yaml、修正は代役（data/fixes/<ID>.patch を当てる）
custos fix --bug BUG-0042 --agent config               # 修正役：agents.yaml の fixer
custos seeds author --agent gemini-cli --count 5       # シード作成役
custos verifier measure --agent config                 # 検証役（sampling.yaml の verifier.role の割り当て）
custos sample --agent config
custos calibrate --agent claude-code                   # --agent を付けると、台帳の対象を割り当てる探索役も回す
```

仲裁役は、コマンドでは選びません。いつも agents.yaml の `arbiter` の割り当てを使います。

#### 止まるとき

| 場面 | 出るもの |
|---|---|
| 知らない名前を書いた（`--agent claude` など） | `エラー：--agent に対応していないエージェントが指定されました：claude（使えるもの：scripted、claude-code、codex、gemini-cli、config）` |
| 認証の手段がない | `エラー：explorer のエージェント codex を起動できません：CODEX_API_KEY も OPENAI_API_KEY もありません…` |
| イメージに入っていない（agents.yaml で割り当てていない） | `サンドボックスのイメージに codex（codex）が入っていません。agents.yaml のどれかの役に codex を割り当て、custos up でイメージを作り直してください` |
| 出口のプロキシが動いていない | `出口のプロキシが動いていません（custos up --egress で起動してください…）` |

- 名前と認証の誤りでは、実行を始める前に止まります。結果の記録（`results/runs`）は作られません。
- `loop` は、探索役と修正役の名前を両方確かめてから、起動できるかを確かめます。
- Codex は、モデルの API に届かないと待ち続けます。custos は30分で打ち切ります。`egress_allow` を確かめてください。

#### 起動のときに custos がすること

- 役の指示は custos が起動のたびに渡します。作業用の複製にある指示のファイル（`CLAUDE.md`、`AGENTS.md`、`GEMINI.md`、`.claude/`、`.codex/`、`.gemini/`）は、起動の間だけ外へ移し、終わったら戻します。後から置かれたものは消します。開発エージェント向けの節も、役には読ませません。
- エージェントの設定と記憶は、起動のたびに作り直します（前の役の記憶を次の役に渡さない）。
- エージェントの出力は、そのまま結果のディレクトリに残します。見出しの行に、役、エージェント、モデル、隠したファイルなどを書きます。

  | 役 | 場所（`var/results/runs/<番号>-<種類>/` の下） |
  |---|---|
  | 探索役・攻撃役 | `trials/<試行ID>/transcript.txt` |
  | 修正役 | `fixes/<バグID>/transcript.txt` |
  | 検証役 | `verifier/<記録のセッション>-<範囲>.txt` |
  | 仲裁役 | `arbiter/<種類>-<記録のセッション>-<範囲>.txt` |
  | シード作成役 | `seed-author/transcript.txt` |

#### エージェントごとの違い

| | Claude Code | Codex CLI | Gemini CLI |
|---|---|---|---|
| 役の指示の渡し方 | `--append-system-prompt` | 依頼と1つの文にして標準入力 | 依頼と1つの文にして標準入力 |
| 答えの形（JSON） | `--json-schema` で強制 | 文で伝え、最後の返答から取り出す | 文で伝え、答えから取り出す |
| 道具の絞り方 | `--tools` で1つずつ | 絞れない。道具なしの役だけシェルを外して読むだけにする | `settings.json` の `tools.core` と `tools.exclude` |
| 記録する費用 | 利用料（USD）、トークン数、時間 | トークン数、時間 | トークン数、時間 |
| 1回の予算の上限（`max_budget_usd_per_run`） | 効く | 効かない | 効かない |

### 開発エージェント向けの指示書

アプリのコードを書く AI に、最初から `custos commit` を使わせるための仕組みです。

- 指示書：[developer.md](docs/agents/developer.md)。コミットのしかた、実装中に見つけたバグの登録、してはいけないことを書いています。custos の版と一緒に変わります。
- `custos instructions init` で、アプリのリポジトリの指示のファイルに、指示書の場所と要点の節を書きます。指示書の中身は写しません。

#### 使い方

```sh
custos instructions init                                   # CUSTOS_APP_REPO のリポジトリに書く
custos instructions init --repo ~/work/my-app              # リポジトリを指定する
custos instructions init --files CLAUDE.md,AGENTS.md,GEMINI.md
custos instructions init --with adapter                    # アダプタ（テスト用API）の実装方法と確かめ方の節も足す
custos instructions init --files .claude/CLAUDE.md         # Claude Code のもう1つの置き場所
```

- 節の中身は、テンプレート（`templates/agents/developer.md`、`templates/agents/adapter.md`）から作ります。指示書の場所（`{{developer_guide}}`、`{{adapter_guide}}`）を埋めます。
- `--with adapter` の節は、テスト用API の契約の要点と、確かめる順（アプリのテスト → `custos testapi check` → 適合テスト → `custos dashboard`）です。一度書けば、`--with` を省いてもう一度実行しても残ります。

- `--files` を省くと、`CLAUDE.md`（なければ作る。直下になく `.claude/CLAUDE.md` だけがあれば、そちら）と、既にある `AGENTS.md`・`GEMINI.md` に書きます。書けるのはこの4つだけです。
- 書く節はこの形です。

  ```markdown
  <!-- custos:begin（custos instructions init が書いた節。指示書の場所が変わったら、このコマンドをもう一度実行する） -->
  ## custos（検証の仕組み）

  このリポジトリは custos で検証しています。作業を始める前に、custos の AI 向けの指示書を読み、それに従ってください。

  - 指示書：`/usr/local/lib/custos/docs/agents/developer.md`
  - 要点：コミットは `git commit` ではなく `custos commit --type <feat|fix|refactor|test|chore> -m "<説明>"` で行う。実装中に見つけて直したバグは、`fix` でコミットする（それがバグの登録になる）。
  <!-- custos:end -->
  ```

- 何度実行しても、節は1つのままです。節の外は変えません。custos を入れ直して場所が変わったら、もう一度実行してください。
- `CUSTOS_READONLY_REPOS` にあるリポジトリには書きません。
- 書いた後のコミットも custos で行います。

  ```sh
  git add CLAUDE.md AGENTS.md
  custos commit --type chore -m "開発エージェントに custos の指示書を参照させる"
  ```

#### 指示書の場所

custos は、次の順に指示書を探し、見つかった場所を節に書きます。

1. 環境変数 `CUSTOS_FRAMEWORK_REPO` の `docs/agents/developer.md`
2. 実行ファイルから上にたどった、フレームワークのリポジトリ（`Custos.slnx` のある場所）の `docs/agents/developer.md`
3. 実行ファイルの隣の `docs/agents/developer.md`

ビルドと `dotnet publish` で、指示書と設計書は実行ファイルの隣の `docs/` にも置かれます。custos だけを別の場所に入れても、指示書はその隣にあります。

### 関連

- [使い方（docs/usage.md）](docs/usage.md)：段階ごとのコマンドの流れ
- [設計書 第12.6節](docs/design.md#126-隔離)：隔離と、エージェントの起動
- [設計書 第18.9節](docs/design.md#189-役割ごとのエージェントとモデルagentsyaml)：agents.yaml
- [設計書 第20章](docs/design.md#20-バグの登録簿とコミットの管理)：バグの登録簿とコミットの管理
