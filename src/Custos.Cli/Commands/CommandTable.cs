namespace Custos.Cli.Commands;

/// <summary>コマンドの処理。</summary>
public delegate Task<int> CommandHandler(CliContext context, CliArgs args, CancellationToken cancellationToken);

/// <summary>コマンド1つ。</summary>
public sealed record CommandSpec(string Name, string Usage, string Description, CommandHandler Handler);

/// <summary>コマンドの一覧（段階0の指示書 付録A と、段階1以降のコマンド）。</summary>
public static class CommandTable
{
    /// <summary>一覧を作る。</summary>
    public static IReadOnlyList<CommandSpec> Build() =>
    [
        // 段階0：土台
        new("config check", "config check", "設定ファイルの書式と参照を検査する（A-2、A-4）", LabCommands.ConfigCheckAsync),
        new("config show", "config show --effective [--file <名前>]", "実際に使われる設定を、値ごとの出どころ（既定値か、どのファイルか）と一緒に表示する", LabCommands.ConfigShowAsync),
        new("up", "up [--build production|test] [--profile <名前>] [--break <壊し方>]... [--egress]", "検証環境を起動する", LabCommands.UpAsync),
        new("down", "down", "検証環境を片付ける", LabCommands.DownAsync),
        new("status", "status", "検証環境の状態を表示する", LabCommands.StatusAsync),
        new("snapshot save", "snapshot save <名前> [--overwrite]", "スナップショットを取る", LabCommands.SnapshotSaveAsync),
        new("snapshot list", "snapshot list", "スナップショットの一覧", LabCommands.SnapshotListAsync),
        new("reset", "reset <名前>", "スナップショットの状態に戻す", LabCommands.ResetAsync),
        new("settle", "settle [--quiet-ms 500] [--timeout-ms 15000]", "通信と DB の更新が止まるまで待つ", LabCommands.SettleAsync),
        new("state get", "state get <キー>", "状態を読む", LabCommands.StateGetAsync),
        new("state dump", "state dump", "すべての状態を読む", LabCommands.StateDumpAsync),
        new("record show", "record show [--since <seq>] [--event <名前>] [--all] [--raw]", "通信の記録をイベント単位で表示する", LabCommands.RecordShowAsync),
        new("record facts", "record facts [--since <seq>] [--check] [--session <ID>]", "ドライバが生の記録から作った事実を表示する（--check：いままでの記録と1対1に対応するかを比べる。作り替えの間だけ）", LabCommands.RecordFactsAsync),
        new("logs", "logs", "アプリのコンテナの標準出力と標準エラー出力", LabCommands.LogsAsync),
        new("call", "call <client|attacker|browser|ops> <method> [<JSON>]", "コンテナ内の部品を直接呼ぶ（調べもの用）", LabCommands.CallAsync),
        new("scenario run", "scenario run <ファイル>", "シナリオを実行する", ScenarioCommands.RunAsync),
        new("conformance", "conformance [--item A-1,B-2] [--break <壊し方>] [--all-breakage]", "適合テストを実行する", ConformanceCommands.RunAsync),
        new("adapter verify", "adapter verify --driver <名前> [--set visible|hidden|all] [--trials N] [--quick] [--only <検査>,...] [--subject <名前>] [--data-dir <dir>]", "適合キットで、ドライバを判定する（観測、操作、制御、壊す確認、十分さ、隠しの題材、本番との一致）", AdapterKitCommands.VerifyAsync),
        new("adapter mutants", "adapter mutants --driver <名前> [--set visible|hidden|all] [--trials N] [--quick] [--only M1,M2] [--subjects visible|all] [--no-baseline]", "変異ごとにキットを回し、キットが変異を落とせたかを一覧にする", AdapterKitCommands.MutantsAsync),
        new("adapter coverage", "adapter coverage [--threshold-records 0.9] [--threshold-bytes 0.9]", "本番アプリでの、ドライバが事実にできた割合、読めなかったもの、読めなかった状態のキー、完了待ちの直後の出来事を表示する", AdapterKitCommands.CoverageAsync),
        new("adapter roles", "adapter roles", "適合キットの作成役（adapter_author、kit_author）の割り当てと制約を表示する（kit/agents.yaml）", AdapterAuthorCommands.RolesAsync),
        new("adapter sandbox-check", "adapter sandbox-check --driver <名前> [--role adapter_author|kit_author]", "作成役のサンドボックスから、隠しの題材、隠しの変異、キット、検証設定に触れられないことを確かめる", AdapterAuthorCommands.SandboxCheckAsync),
        new("adapter author", "adapter author --driver <名前> [--agent scripted|config|claude-code|codex|gemini-cli] [--rounds N] [--from-scratch] [--trials N]", "アダプタ作成役にドライバを書かせ、見える題材でキットに合格するまで直させる", AdapterAuthorCommands.AuthorAsync),
        new("adapter accept", "adapter accept --driver <名前>", "キットの --set all の合格の記録を確かめ、取り込みの記録を残す（kit/accepted/<名前>.json）", AdapterAuthorCommands.AcceptAsync),
        new("bug add", "bug add --title <説明> [--found-by setup] [--category ...] [--severity ...]", "不具合を1件登録する（追記だけ）", RegistryCommands.BugAddAsync),
        new("bug update", "bug update --id <ID,...> [--severity ...] [--category ...] [--duplicate-of <ID>] [--withdraw] --reason <理由>", "登録簿の値を直す（履歴が残る）", RegistryCommands.BugUpdateAsync),
        new("bug export", "bug export", "登録簿を検証用リポジトリに書き出す", RegistryCommands.BugExportAsync),
        new("commit", "commit --type <feat|fix|refactor|test|chore> [--bug <ID>] -m <説明> [--repo <dir>] [--sign]", "種類を付けてコミットする", RegistryCommands.CommitAsync),
        new("testapi check", "testapi check --url <管理用の口> [--public-url <テスト用ビルドの公開の口>] [--prod-url <本番用ビルドの公開の口>] [--timeout-ms 15000] [--note <メモ>]", "アプリの中の部品（テスト用API /__verify/*）の自己検査（T-1〜T-6。検証環境もドライバも使わない。docs/agents/adapter.md 第5.1節）", TestApiCommands.CheckAsync),
        new("dashboard", "dashboard [--port 8765] [--host 127.0.0.1]", "検証の状況を見る画面をブラウザに出す（実行の一覧、実行中のもの、項目ごとの合否、成熟度、登録簿の件数。読むだけ）", DashboardCommands.RunAsync),
        new("commands", "commands [--json]", "コマンドの一覧を群（段階）ごとに出す。--json は画面のボタンに使う形（使い方、引数が要るか、よく使う指定）", CommandCatalog.RunAsync),
        new("results list", "results list", "結果の一覧", LabCommands.ResultsListAsync),
        new("results verify", "results verify", "結果の改ざんを検査する（連鎖とハッシュ）", LabCommands.ResultsVerifyAsync),
        new("results close", "results close --id <ID,...> --reason <理由>", "running のまま残った実行（前のプロセスが封をせずに終わったもの）に、理由を書いて封をする", LabCommands.ResultsCloseAsync),

        // 段階1：機械判定
        new("judge", "judge [--scenario <ファイル>]", "汎用の判定と不変条件で、いまの状態を判定する", JudgeCommands.JudgeAsync),
        new("fuzz", "fuzz [--event <名前>]... [--rounds N] [--seed N]", "イベントのファジング", JudgeCommands.FuzzAsync),
        new("probe phases", "probe phases", "状態遷移と選択肢の検査（局面 × イベント × 送り手）", JudgeCommands.PhasesAsync),
        new("probe authority", "probe authority", "宣言と実態のずれの検査（サーバー権威の値を偽の値で送る）", JudgeCommands.AuthorityAsync),
        new("probe secrets", "probe secrets [--games N]", "隠し情報と再接続トークンの検査", JudgeCommands.SecretsAsync),
        new("bot play", "bot play [--games N] [--seed N]", "相手役のボットで対局を最後まで回す", JudgeCommands.BotPlayAsync),
        new("stage1", "stage1", "段階1の機械判定をまとめて実行する", JudgeCommands.Stage1Async),

        // 段階2：再現性
        new("replay", "replay [--game <ID>]", "手のログからの再生（一致の検査）", ReproCommands.ReplayAsync),
        new("determinism", "determinism [--runs 5] [--scenario <ファイル>]", "決定性の等級を測る（再実行の一致、正直なクライアント同士の比較）", ReproCommands.DeterminismAsync),
        new("probe time", "probe time", "制限時間の検査（時間切れと着手を同時に）", ReproCommands.TimeAsync),
        new("probe disruption", "probe disruption", "切断・再接続・再起動の注入", ReproCommands.DisruptionAsync),

        // 段階3：AIによる探索と修正
        new("ledger build", "ledger build", "確認対象の台帳を作る", AgentCommands.LedgerBuildAsync),
        new("explore", "explore [--role explorer|attacker] [--targets N] [--agent <エージェント>]", "AIによる探索（台帳から割り当てる）", AgentCommands.ExploreAsync),
        new("loop", "loop [--iterations N] [--agent <エージェント>] [--explorer-agent <エージェント>] [--fixer-agent <エージェント>]", "探索・判定・修正のループを回す（探索役と修正役のエージェントは別々に選べる）", AgentCommands.LoopAsync),
        new("fix", "fix --bug <ID> [--agent <エージェント>]", "登録簿の不具合を修正役に直させ、コミットの入口でコミットする", AgentCommands.FixAsync),
        new("hidden run", "hidden run", "隠しシナリオを実行する（リリース判定のときだけ）", AgentCommands.HiddenAsync),
        new("keys init", "keys init [--owner <名前>]", "フレームワークの署名鍵を作る", RegistryCommands.KeysInitAsync),
        new("intake check", "intake check --repo <dir> --base <ref> --head <ref>", "取り込み口の検査", RegistryCommands.IntakeCheckAsync),

        // 段階4：校正と統計
        new("seeds check", "seeds check [--seeds id,...] [--decks N]", "校正用バグの品質チェック（効いているか、自明すぎないか、層の割り当て）", CalibrationCommands.SeedsCheckAsync),
        new("seeds author", "seeds author [--agent <エージェント>] [--count N] [--seed S] [--paths <前方一致,...>]", "シード作成役で校正用バグを作る（scripted は機械的な変異。使えるものを seeds/ に置く）", CalibrationCommands.SeedsAuthorAsync),
        new("verifier measure", "verifier measure [--calibration <ID>] [--agent <エージェント>]", "検証役の感度を測る（校正の証拠を結論を伏せて判定させる）", CalibrationCommands.VerifierMeasureAsync),
        new("calibrate", "calibrate [--seeds <ID,...>] [--phases|--stage1] [--agent <エージェント>]", "校正を実行する（検出率の測定）", CalibrationCommands.CalibrateAsync),
        new("canary", "canary [--count 3]", "毎ループのカナリア", CalibrationCommands.CanaryAsync),
        new("sample", "sample [--n N] [--agent <エージェント>]", "抜き取り検証（ブラインド判定、食い違いの仲裁、誤り率の上限）", CalibrationCommands.SampleAsync),
        new("sample resolve", "sample resolve --report <試行ID> --decision error|not_error --reason <理由> [--sample <ID>]", "抜き取りの食い違いを人間が決める（第21.5節の4）", CalibrationCommands.SampleResolveAsync),
        new("maturity", "maturity", "成熟度のレベルと個別の数値", CalibrationCommands.MaturityAsync),
        new("release", "release", "リリース判定", CalibrationCommands.ReleaseAsync),

        // 段階6：広げる
        new("observe", "observe --driver human|clicker|ai [--minutes N] [--seed N] [--steps N]", "アプリを動かして通信を記録する（観測。設計書 第24.10節）", OnboardingCommands.ObserveAsync),
        new("draft", "draft [--sessions <観測のID,...>]", "観測の記録と DB のスキーマから、下書きを drafts/ に作る", OnboardingCommands.DraftAsync),
        new("draft list", "draft list [--pending] [--direction loosen|tighten|neutral]", "下書きの項目の一覧", OnboardingCommands.DraftListAsync),
        new("draft show", "draft show <ID>", "下書きの項目と、その証拠（秘密の値は伏せる）", OnboardingCommands.DraftShowAsync),
        new("draft accept", "draft accept <ID>...|all [--reason <理由>]", "下書きを config/ と scenarios/ に書き足す（人間が実行する。緩める項目は理由が要る。コミットはしない）", OnboardingCommands.DraftAcceptAsync),
        new("draft reject", "draft reject <ID>... --reason <理由>", "下書きを採らない", OnboardingCommands.DraftRejectAsync),
        new("config diff", "config diff [--base <ref>]", "設定の意味の差分を、緩める・厳しくする・変えないに分けて表示する（緩める差分に承認の記録がなければ警告）", OnboardingCommands.ConfigDiffAsync),
        new("next", "next [--top N]", "次に書くと効果の大きい宣言（設計書 第24.11節）", OnboardingCommands.NextAsync),
        new("config-author plumbing", "config-author plumbing [--agent <エージェント>]", "設定作成役：適合テストの失敗とアプリのコードから、environment.yaml の直し方を出させ、試して通ったものを下書きにする", ConfigAuthorCommands.PlumbingAsync),
        new("config-author spec", "config-author spec --rules <ルールの説明のファイル,...> [--agent <エージェント>]", "設定作成役：ルールの説明と観測の要約から、仕様の層（可視性、局面、不変条件）の下書きを作らせる", ConfigAuthorCommands.SpecAsync),
        new("init", "init --app <app-repo> <verify-dir> [--data-dir <dir>] [--no-ai] [--no-up] [--keep-up]", "アプリのリポジトリから配管を検出して最小の検証用リポジトリを作り、段階0の適合テストに通るまで値を試す（設計書 第24.9節）", InitCommands.InitAsync),
        new("template init", "template init <dir> [--template web-socketio]", "ひな形から検証用リポジトリを作る", TemplateCommands.InitAsync),
        new("instructions init", "instructions init [--repo <dir>] [--files CLAUDE.md,.claude/CLAUDE.md,AGENTS.md,GEMINI.md] [--with adapter]", "開発エージェント向けの指示のファイル（CLAUDE.md など）に、custos の AI 向けの指示書を参照する節を、テンプレート（templates/agents/）から書く。--with adapter で、アダプタ（テスト用API）の実装方法と確かめ方の節も足す", InstructionsCommands.InitAsync),
        new("selftest", "selftest [--data-dir-selftest <dir>] [--keep] [--onboarding [--no-baseline] [--seed N]]", "参照アプリ（既知のバグ入り）で、フレームワーク自体の回帰テストをする。--onboarding は、手書きの設定なしで init、observe、draft を通す確認（設計書 第27.7節）", SelftestCommands.RunAsync),
        new("reference check", "reference check [--game <ID>]", "参照モデルとの食い違いを調べる（手のログを参照モデルで再生する）", ReferenceCommands.CheckAsync),

        // 段階5：性能
        new("perf run", "perf run [--profile mini-1] [--games N] [--concurrency N] [--runs N]", "負荷をかけて計測する", PerfCommands.RunAsync),
        new("perf compare", "perf compare <基準の結果> <比べる結果>", "ビルド間の比較", PerfCommands.CompareAsync),
        new("perf capacity", "perf capacity [--profile mini-1]", "基準を守れる最大の同時対局数（容量）", PerfCommands.CapacityAsync),
    ];

    /// <summary>位置引数の先頭から、いちばん長く一致するコマンドを探す。</summary>
    public static (CommandSpec? Command, int Consumed) Find(IReadOnlyList<CommandSpec> commands, IReadOnlyList<string> positional)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(positional);
        for (var length = Math.Min(3, positional.Count); length >= 1; length--)
        {
            var name = string.Join(' ', positional.Take(length));
            var command = commands.FirstOrDefault(c => c.Name == name);
            if (command != null)
            {
                return (command, length);
            }
        }

        return (null, 0);
    }

    /// <summary>使い方を表示する。</summary>
    public static void PrintHelp(IReadOnlyList<CommandSpec> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        Console.Out.WriteLine("custos — AIエージェント開発のための自律検証環境（Quis custodiet ipsos custodes?）");
        Console.Out.WriteLine();
        Console.Out.WriteLine("共通の指定：--verify-repo <dir> --data-dir <dir> --app-repo <dir>（環境変数 CUSTOS_VERIFY_REPO、CUSTOS_DATA_DIR、CUSTOS_APP_REPO でも可）、--json");
        Console.Out.WriteLine($"<エージェント>：{string.Join(" / ", Custos.Core.Agents.AgentNames.CommandChoices)}（省くと scripted。config は agents.yaml の役ごとの割り当て）");
        Console.Out.WriteLine();
        foreach (var command in commands)
        {
            Console.Out.WriteLine($"  custos {command.Usage}");
            Console.Out.WriteLine($"      {command.Description}");
        }
    }
}
