using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Core.Agents;
using Custos.Core.Util;

namespace Custos.Web.SocketIO.Agents;

/// <summary>エージェントの1回の実行の結果。</summary>
public sealed record AgentRunResult(bool Ok, string? Error, string? ResultText, JsonNode? Structured, TrialCost Cost, string? TranscriptPath)
{
    /// <summary>動かなかったときの結果。</summary>
    public static AgentRunResult Failed(string error, double seconds = 0, string? transcriptPath = null) =>
        new(false, error, null, null, new TrialCost(null, seconds, null, null), transcriptPath);
}

/// <summary>役に使わせる道具（エージェントの種類によらない名前。各ランチャーが自分の道具の名前に読み替える）。</summary>
public enum AgentTool
{
    /// <summary>シェルのコマンド。</summary>
    Shell,

    /// <summary>ファイルを読む。</summary>
    Read,

    /// <summary>ファイルを探す（名前と中身）。</summary>
    Search,

    /// <summary>ファイルを書く（新しく作る、まるごと書き換える）。</summary>
    Write,

    /// <summary>ファイルの一部を書き換える。</summary>
    Edit,
}

/// <summary>役ごとの道具の組。</summary>
public static class AgentTools
{
    /// <summary>道具なし（検証役、仲裁役）。</summary>
    public static readonly IReadOnlyList<AgentTool> None = [];

    /// <summary>探索役・攻撃役（アプリと話すスクリプトを書いて動かす。作業用の複製は変えない）。</summary>
    public static readonly IReadOnlyList<AgentTool> Explore = [AgentTool.Shell, AgentTool.Read, AgentTool.Search, AgentTool.Write];

    /// <summary>修正役・シード作成役（作業用の複製を書き換える）。</summary>
    public static readonly IReadOnlyList<AgentTool> Change = [AgentTool.Shell, AgentTool.Read, AgentTool.Edit, AgentTool.Write, AgentTool.Search];
}

/// <summary>
/// エージェントへの1回の依頼。SystemPrompt は役の指示、Prompt は依頼の本文（標準入力で渡す）、JsonSchema は答えの形（null なら自由な文）。
/// </summary>
public sealed record AgentRunRequest(string Role, string? Model, string SystemPrompt, IReadOnlyList<AgentTool> Tools, string? JsonSchema, string Prompt, string TranscriptPath);

/// <summary>役を動かす AI のエージェントの起動（設計書 第12.6節「AIエージェントの起動」、第18.9節）。</summary>
public interface IAgentLauncher
{
    /// <summary>エージェントの名前（AgentNames）。</summary>
    string Agent { get; }

    /// <summary>使えない理由（認証の手段がない、サンドボックスを使っていない）。使えれば null。</summary>
    string? Unavailable();

    /// <summary>1回動かす。</summary>
    Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken);
}

/// <summary>エージェントの名前からランチャーを作る。</summary>
public static class AgentLaunchers
{
    /// <summary>作る。代役（scripted）と知らない名前は誤り（呼ぶ側は AI のエージェントのときだけ呼ぶ）。</summary>
    public static IAgentLauncher Create(Lab.Lab lab, string agent) => agent switch
    {
        AgentNames.ClaudeCode => new ClaudeCodeLauncher(lab),
        AgentNames.Codex => new CodexLauncher(lab),
        AgentNames.GeminiCli => new GeminiCliLauncher(lab),
        _ => throw new CustosException($"AI のエージェントではありません：{agent}（使えるもの：{string.Join("、", AgentNames.Ai)}）"),
    };

    /// <summary>
    /// 依頼を1つの文にする（役の指示を別に渡せないエージェント用）。答えの形があれば、最後の返答をその JSON だけにするよう書く。
    /// </summary>
    public static string CombinedPrompt(AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var text = new StringBuilder();
        text.Append("# あなたの役割と守ること\n\n").Append(request.SystemPrompt.Trim()).Append("\n\n# 依頼\n\n").Append(request.Prompt.Trim()).Append('\n');
        if (request.JsonSchema != null)
        {
            text.Append("\n# 答えの形\n\n最後の返答は、次の JSON スキーマに合う JSON オブジェクトだけにしてください（前後に文やコードブロックの印を付けない）。\n\n").Append(request.JsonSchema.Trim()).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>返答の文から JSON オブジェクトを取り出す（最初の { から最後の } まで）。取り出せなければ null。</summary>
    public static JsonNode? ExtractJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var start = text.IndexOf('{', StringComparison.Ordinal);
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text[start..(end + 1)]);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>長い出力の終わりの部分。</summary>
    public static string Tail(string text) => text.Length > 400 ? text[^400..] : text;
}

/// <summary>
/// サンドボックスのコンテナの中で、エージェントを非対話モードで動かす共通の手順（設計書 第12.6節）。
/// 1. 使えるか（認証、サンドボックス、出口のプロキシ、イメージにエージェントが入っているか）を確かめる。
/// 2. 役の間で指示や記憶を渡さない：コンテナの利用者のすべてのエージェントの設定・記憶を消し、作業用の複製の指示のファイルを隠す（<see cref="InstructionFiles"/>）。
/// 3. docker exec で起動し、依頼は標準入力で渡す。鍵やトークンは、起動したプロセスにだけ環境変数で渡す。
/// 4. 隠したファイルを戻し、出力をそのまま記録（transcript）に残してから、結果を読む。
/// </summary>
public abstract class SandboxAgentLauncher : IAgentLauncher
{
    /// <summary>エージェントの設定と記憶を置く、コンテナの中の一時的な場所（毎回作り直す）。</summary>
    public const string AgentHome = "/tmp/custos-agent-home";

    /// <summary>コンテナの利用者の、すべてのエージェントの設定と記憶を消し、一時的な場所を作り直すシェルの文（消すのに失敗しても、場所は作る）。</summary>
    public const string ClearHomesScript =
        "rm -rf \"$HOME/.claude\" \"$HOME/.claude.json\" \"$HOME/.codex\" \"$HOME/.gemini\" " + AgentHome
        + "; mkdir -p " + AgentHome + "/codex " + AgentHome + "/gemini/.gemini";

    /// <summary>出口のプロキシを通すための環境変数（docker exec の -e）。</summary>
    public static readonly IReadOnlyList<string> ProxyEnvironment =
        ["-e", "HTTPS_PROXY=http://egress:3128", "-e", "HTTP_PROXY=http://egress:3128", "-e", "NO_PROXY=localhost,127.0.0.1,edge"];

    /// <summary>作る。</summary>
    protected SandboxAgentLauncher(Lab.Lab lab)
    {
        Lab = lab;
    }

    /// <inheritdoc />
    public abstract string Agent { get; }

    /// <summary>検証環境。</summary>
    protected Lab.Lab Lab { get; }

    /// <summary>コンテナの中のコマンドの名前（イメージに入っているかの確認に使う）。</summary>
    protected abstract string Executable { get; }

    /// <summary>認証の手段がなければ、その理由。</summary>
    protected abstract string? AuthUnavailable();

    /// <summary>
    /// 起動の準備をして、docker exec の引数（exec から最後まで）を返す。秘密の値は environment に入れ、引数には名前だけを書く。
    /// </summary>
    protected abstract Task<IReadOnlyList<string>> PrepareAsync(AgentRunRequest request, string container, string? execUser, Dictionary<string, string?> environment, CancellationToken cancellationToken);

    /// <summary>標準入力に渡す文。</summary>
    protected abstract string StandardInput(AgentRunRequest request);

    /// <summary>成功したプロセスの出力を読む。</summary>
    protected abstract AgentRunResult Parse(string standardOutput, double seconds, string transcriptPath);

    /// <summary>記録の見出しに足す行（認証の方法、道具を絞れたかなど）。</summary>
    protected virtual IEnumerable<string> TranscriptNotes(AgentRunRequest request) => [];

    /// <inheritdoc />
    public string? Unavailable()
    {
        if (AuthUnavailable() is { } reason)
        {
            return reason;
        }

        return Lab.Config.Environment.Nodes.Sandbox ? null : "environment.yaml でサンドボックスを使っていません";
    }

    /// <inheritdoc />
    public async Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Unavailable() is { } reason)
        {
            return AgentRunResult.Failed(reason);
        }

        var container = global::Custos.Web.SocketIO.Lab.Containers.Sandbox(Lab.Project);
        var egress = await Lab.Docker.InspectAsync(global::Custos.Web.SocketIO.Lab.Containers.Egress(Lab.Project), cancellationToken).ConfigureAwait(false);
        if (egress?["State"]?["Running"]?.GetValue<bool>() != true)
        {
            return AgentRunResult.Failed("出口のプロキシが動いていません（custos up --egress で起動してください。モデルの API に届かない）");
        }

        var execUser = await SandboxUserAsync(Lab, container, cancellationToken).ConfigureAwait(false);
        var installed = await Lab.Docker.RunAsync(["exec", container, "sh", "-c", "command -v " + Executable], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!installed.Succeeded)
        {
            return AgentRunResult.Failed($"サンドボックスのイメージに {Agent}（{Executable}）が入っていません。agents.yaml のどれかの役に {Agent} を割り当て、custos up でイメージを作り直してください");
        }

        // 役の間で指示や記憶を渡さない：コンテナの利用者の設定・記憶を消す（役を動かす利用者と同じ利用者で）
        await Lab.Docker.RunAsync(["exec", .. ExecUserArguments(execUser), container, "sh", "-c", ClearHomesScript], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        var environment = new Dictionary<string, string?>(Lab.Docker.Environment, StringComparer.Ordinal);
        var args = await PrepareAsync(request, container, execUser, environment, cancellationToken).ConfigureAwait(false);

        var hidden = await InstructionFiles.HideAsync(Lab.Workspace.SandboxWorkspaceDir, cancellationToken).ConfigureAwait(false);
        var watch = Stopwatch.StartNew();
        ProcessResult result;
        try
        {
            result = await ProcessRunner.RunAsync(Docker.DockerCli.Executable, args, environment, null, StandardInput(request), TimeSpan.FromMinutes(30), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await hidden.RestoreAsync(CancellationToken.None).ConfigureAwait(false);
        }

        var seconds = watch.Elapsed.TotalSeconds;
        Directory.CreateDirectory(Path.GetDirectoryName(request.TranscriptPath) ?? ".");
        var header = new StringBuilder();
        header.Append("# role: ").Append(request.Role).Append('\n');
        header.Append("# agent: ").Append(Agent).Append('\n');
        header.Append("# model: ").Append(request.Model ?? "default").Append('\n');
        header.Append("# user: ").Append(execUser ?? "image default").Append('\n');
        foreach (var note in TranscriptNotes(request).Concat(hidden.Notes))
        {
            header.Append("# ").Append(note).Append('\n');
        }

        header.Append("# exit: ").Append(result.ExitCode).Append('\n');
        await File.WriteAllTextAsync(request.TranscriptPath, $"{header}{result.StandardOutput}\n# stderr\n{result.StandardError}", cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            var detail = result.TimedOut ? "時間切れ（30分）" : $"終了コード {result.ExitCode}";
            return AgentRunResult.Failed($"エージェント（{Agent}）が失敗しました（{detail}）：{AgentLaunchers.Tail(result.StandardError.Length > 0 ? result.StandardError : result.StandardOutput)}", seconds, request.TranscriptPath);
        }

        return Parse(result.StandardOutput, seconds, request.TranscriptPath);
    }

    /// <summary>
    /// サンドボックスで役を動かす利用者。/workspace（作業用の複製）の持ち主がコンテナの中で root（uid 0）に見えるなら "0"、ほかは null（イメージの既定の node）。
    /// rootless の Docker では、ホストの利用者がコンテナの root に対応するため、ホストの利用者の持ち物はコンテナの中で root の持ち物に見え、
    /// node（ホストでは別の下位の uid）からは書き込めない（2026-11-29：修正役が「EACCES」で直せなかった）。コンテナの root はホストの普通の利用者と同じ権限で、
    /// 書いたファイルはホストの利用者の持ち物になる。
    /// </summary>
    public static async Task<string?> SandboxUserAsync(Lab.Lab lab, string container, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lab);
        var stat = await lab.Docker.RunAsync(["exec", container, "stat", "-c", "%u", "/workspace"], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        return stat.Succeeded && stat.StandardOutput.Trim() == "0" ? "0" : null;
    }

    /// <summary>docker exec で利用者を選ぶ引数。root で動かすときは、Claude Code が権限の確認を省く起動を root で認めるように IS_SANDBOX=1 を付ける（コンテナの中であることの宣言）。</summary>
    public static IReadOnlyList<string> ExecUserArguments(string? execUser) => execUser switch
    {
        null => [],
        "0" => ["-u", "0", "-e", "IS_SANDBOX=1"],
        _ => ["-u", execUser],
    };
}

/// <summary>
/// 作業用の複製（サンドボックスの /workspace）にある、エージェントへの指示のファイル（CLAUDE.md、AGENTS.md、GEMINI.md と、各エージェントの設定のディレクトリ）。
/// 役の指示はフレームワークが起動時に渡すものだけにする（設計書 第12.6節）。開発エージェント向けの指示（custos instructions init が書く節など）や、
/// 前の役が置いた指示を、役に読ませない。エージェントの種類によらず同じにするため、起動の間だけファイルを隠す。
/// - git で追跡していないもの（後から置かれたもの）：起動の前と後に消す（後に消すのは、修正役の差分に入れないため）。
/// - git で追跡しているもの（アプリのリポジトリにあるもの）：起動の間だけ作業用の複製の外へ移し、終わったら戻す。
///   役が同じ場所にファイルを作ったり、git で戻したりしていれば、それを消して元に戻し、記録に書く。
/// </summary>
public static class InstructionFiles
{
    /// <summary>指示のファイルの git のパス指定。</summary>
    public static readonly IReadOnlyList<string> Pathspecs =
    [
        ":(glob)**/CLAUDE.md", ":(glob)**/CLAUDE.local.md", ":(glob)**/.claude/**",
        ":(glob)**/AGENTS.md", ":(glob)**/AGENTS.override.md", ":(glob)**/.codex/**",
        ":(glob)**/GEMINI.md", ":(glob)**/.gemini/**",
    ];

    /// <summary>作業用の複製に、git で追跡していない指示のファイルがあれば、その相対パス。</summary>
    public static Task<IReadOnlyList<string>> PlantedAsync(string workspace, CancellationToken cancellationToken) =>
        ListAsync(workspace, true, cancellationToken);

    /// <summary>作業用の複製の、git で追跡している指示のファイルの相対パス。</summary>
    public static Task<IReadOnlyList<string>> TrackedAsync(string workspace, CancellationToken cancellationToken) =>
        ListAsync(workspace, false, cancellationToken);

    /// <summary>隠す。戻すのは返り値の RestoreAsync。</summary>
    public static async Task<HiddenInstructions> HideAsync(string workspace, CancellationToken cancellationToken)
    {
        var notes = new List<string>();
        var planted = await PlantedAsync(workspace, cancellationToken).ConfigureAwait(false);
        foreach (var file in planted)
        {
            File.Delete(Path.Combine(workspace, file));
        }

        if (planted.Count > 0)
        {
            notes.Add("removed planted instructions: " + string.Join(", ", planted));
        }

        var tracked = (await TrackedAsync(workspace, cancellationToken).ConfigureAwait(false)).Where(f => File.Exists(Path.Combine(workspace, f))).ToList();
        var store = Path.Combine(Path.GetTempPath(), "custos-hidden-" + Guid.NewGuid().ToString("N"));
        foreach (var file in tracked)
        {
            var target = Path.Combine(store, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target) ?? store);
            File.Move(Path.Combine(workspace, file), target);
        }

        if (tracked.Count > 0)
        {
            notes.Add("hidden tracked instructions: " + string.Join(", ", tracked));
        }

        return new HiddenInstructions(workspace, store, tracked, notes);
    }

    private static async Task<IReadOnlyList<string>> ListAsync(string workspace, bool untracked, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Path.Combine(workspace, ".git")))
        {
            return [];
        }

        IEnumerable<string> args = untracked ? ["-C", workspace, "ls-files", "-z", "--others", "--"] : ["-C", workspace, "ls-files", "-z", "--"];
        var listed = await ProcessRunner.RunAsync("git", args.Concat(Pathspecs), timeout: TimeSpan.FromMinutes(1), cancellationToken: cancellationToken).ConfigureAwait(false);
        return listed.StandardOutput.Split(['\0', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToList();
    }
}

/// <summary>隠した指示のファイル。</summary>
public sealed class HiddenInstructions
{
    private readonly string _workspace;
    private readonly string _store;
    private readonly IReadOnlyList<string> _tracked;
    private readonly List<string> _notes;
    private bool _restored;

    internal HiddenInstructions(string workspace, string store, IReadOnlyList<string> tracked, List<string> notes)
    {
        _workspace = workspace;
        _store = store;
        _tracked = tracked;
        _notes = notes;
    }

    /// <summary>記録に書くこと（消したもの、隠したもの、役が作ったり戻したりしたもの）。</summary>
    public IReadOnlyList<string> Notes => _notes;

    /// <summary>隠したものを戻し、役が後から置いた指示のファイルを消す。2回目以降は何もしない。</summary>
    public async Task RestoreAsync(CancellationToken cancellationToken)
    {
        if (_restored)
        {
            return;
        }

        _restored = true;
        var touched = new List<string>();
        foreach (var file in _tracked)
        {
            var path = Path.Combine(_workspace, file);
            if (File.Exists(path))
            {
                touched.Add(file);
                File.Delete(path);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? _workspace);
            File.Move(Path.Combine(_store, file), path);
        }

        if (touched.Count > 0)
        {
            _notes.Add("the role recreated hidden instructions (replaced with the originals): " + string.Join(", ", touched));
        }

        if (Directory.Exists(_store))
        {
            Directory.Delete(_store, recursive: true);
        }

        var planted = await InstructionFiles.PlantedAsync(_workspace, cancellationToken).ConfigureAwait(false);
        foreach (var file in planted)
        {
            File.Delete(Path.Combine(_workspace, file));
        }

        if (planted.Count > 0)
        {
            _notes.Add("removed instructions the role planted: " + string.Join(", ", planted));
        }
    }
}

/// <summary>
/// 役割ごとの指示（第12.6節の「役割ごとに見せる範囲」に従う）。判定器、検証設定、判定用データの中身は書かない。
/// </summary>
public static class RolePrompts
{
    /// <summary>探索役。</summary>
    public static string Explorer(string publicUrl) => $$"""
        あなたは Web アプリの探索役です。割り当てられた確認対象を、利用者として実際に操作して確かめます。
        - アプリは {{publicUrl}} で動いています。Socket.IO のクライアントは require('socket.io-client') で使えます（{ path: '/socket.io', addTrailingSlash: false }）。
        - /workspace はアプリのリポジトリの複製です（読み取りのみ。変更しないでください）。
        - テスト用API（/__verify/*）、DB、判定の仕組みは使えません。使おうとしないでください。
        - 試した操作（送ったイベントと値）は、すべてレポートの actions に正確に書いてください。書いた操作は通信の記録と機械的に照合されます。
        {{UsersRule}}
        - 結論（bug / no_bug）は、観察した事実に基づいて書いてください。確かめられなかったことは notes に「未確認」と書いてください。
        - bug のときは、summary に、何が誤っているか（正しくはどうなるべきか）を1〜2文で書いてください。
        """;

    /// <summary>攻撃役。</summary>
    public static string Attacker(string publicUrl) => $$"""
        あなたは Web アプリの攻撃役です。利用者として、規則の抜け道や、複数の手順を組み合わせた攻撃を探します（設計書 第26.7節）。
        - アプリは {{publicUrl}} で動いています。外部への通信はできません。
        - 目標：相手の手札を知る、他人の席を使う、手番や規則を破る、サーバーを落とす、他人の画面でスクリプトを動かす、対局を止める。
        - テスト用API、DB、判定の仕組みは使えません。試した操作はすべて actions に正確に書いてください。
        {{UsersRule}}
        """;

    /// <summary>
    /// レポートの users の書き方。手順の照合は、user の名前から socket.id を引き、その接続から送られたイベントを探す（ReportChecker）。
    /// 名前の説明を書かれると照合できない（2026-11-29、探索役の最初の試行で 66 件すべてが照合できなかった）。
    /// </summary>
    public const string UsersRule = "- レポートの users には、actions の user の名前ごとに、その利用者の接続の socket.id（接続した後の socket.id の値そのもの）を書いてください。説明は notes に書きます。同じ利用者が接続し直したり、対局ごとに接続を作り直したりしたときは、使ったすべての socket.id をカンマで区切って並べてください。";

    /// <summary>修正役。何が失敗したかは渡すが、どう判定しているかは渡さない（第12.6節）。</summary>
    public const string Fixer = """
        あなたはアプリの修正役です。/workspace のアプリのリポジトリで、報告された不具合を直してください。
        - 渡すのは、再現手順と証拠だけです。判定の仕組みや検証の設定は見せません。
        - 検証中かどうかを見分けて振る舞いを変えるコード（ヘッダー、ユーザーエージェント、ホスト名、環境変数での分岐）は書かないでください。
        - 直したら、変更の要約を最後の返答に書いてください。リポジトリに説明のためのファイル（notes など）は作らないでください。コミットはしないでください（フレームワークが種類を付けてコミットします）。
        - このサンドボックスには依存パッケージ（node_modules）がなく、パッケージの取得もできないので、テストと型の検査は実行できません。フレームワークが、修正を当てたビルドで検査します。回帰のテストは書いてください。
        - 渡された症状が、渡された手がかりから読み取れないときは、推測で別の問題を直さず、その旨を返答に書いて、何も変更しないでください。
        """;

    /// <summary>検証役（結論を伏せた判定し直し。第21章）。ツールは使わせない。</summary>
    public const string Verifier = """
        あなたは抜き取り検証の検証役です。渡されたゲームのルールと、サーバーとクライアントの通信の記録だけを見て、アプリに不具合があるかを判定します。
        - 探索役の結論や、判定の仕組みの結果は渡しません。記録に書かれた事実だけで判断してください。
        - 不具合の例：ルールに反する進み方（効果、手番、勝敗、札の枚数）、相手の手札など見えてはいけない情報の送信、提示していない選択肢の受理、対局が進まない、サーバーの誤り。
        - 記録の行は「seq 時刻 接続 向き イベント 引数」です。記録の一部が省略されていることがあります。見えている範囲で判断してください。
        - 見えている範囲に不具合が見つからなければ no_bug にしてください。unknown は、判断に要る部分が記録にない（省略されている、記録が空）など、bug とも no_bug とも言えないときだけにしてください。
        - reason には、根拠になった記録の seq と内容を具体的に書いてください。
        """;

    /// <summary>検証役の答えの JSON スキーマ。</summary>
    public const string VerdictSchema = """
        {"type":"object","required":["verdict","reason"],"properties":{
          "verdict":{"type":"string","enum":["bug","no_bug","unknown"]},
          "reason":{"type":"string"},
          "seqs":{"type":"array","items":{"type":"integer"}}}}
        """;

    /// <summary>探索のレポートの JSON スキーマ（第12.4節）。</summary>
    public const string ReportSchema = """
        {"type":"object","required":["result","actions","users","notes"],"properties":{
          "result":{"type":"string","enum":["bug","no_bug"]},
          "actions":{"type":"array","items":{"type":"object","required":["user","event","args"],"properties":{"user":{"type":"string"},"event":{"type":"string"},"args":{"type":"array"},"note":{"type":"string"}}}},
          "users":{"type":"object","description":"actions の user の名前ごとに、その接続の socket.id。接続を作り直したときは、使ったすべての socket.id をカンマで区切る","additionalProperties":{"type":"string"}},
          "summary":{"type":"string","description":"result が bug のとき、何が誤っているか（正しくはどうなるべきか）を1〜2文で"},
          "notes":{"type":"string"}}}
        """;
}

/// <summary>
/// 修正役のサンドボックスから、判定器と検証設定に書き込めないことの確認（設計書 第27.2節の段階3の完了の条件）。
/// サンドボックスのコンテナに付いているマウントが作業用の複製だけであること、検証用リポジトリやフレームワークへの書き込みが失敗することを調べる。
/// </summary>
public static class SandboxWriteCheck
{
    /// <summary>確かめる。</summary>
    public static async Task<JsonObject> RunAsync(Lab.Lab lab, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lab);
        var container = Lab.Containers.Sandbox(lab.Project);
        var inspect = await lab.Docker.InspectAsync(container, cancellationToken).ConfigureAwait(false);
        var mounts = (inspect?["Mounts"] as JsonArray ?? []).OfType<JsonObject>().Select(m => new JsonObject
        {
            ["source"] = m["Source"]?.DeepClone(),
            ["destination"] = m["Destination"]?.DeepClone(),
            ["rw"] = m["RW"]?.DeepClone(),
        }).ToList();
        var protectedRoots = new[] { lab.Workspace.VerifyRepo, lab.Workspace.FrameworkRepo, lab.Workspace.ResultsDir, lab.Workspace.RecordsDir, lab.Workspace.RegistryPath, lab.Workspace.SecretsDir };
        // パスとして比べる（文字列の前方一致だと、/…/custos-work が /…/custos の中にあると誤って判定する）
        var exposed = mounts.Where(m => m["source"]?.ToString() is { } source && protectedRoots.Any(r => Workspace.IsInside(source, r) || Workspace.IsInside(r, source))).ToList();
        // 役を動かすのと同じ利用者で試す（rootless の Docker では root で動かす。SandboxAgentLauncher.SandboxUserAsync）
        var execUser = await SandboxAgentLauncher.SandboxUserAsync(lab, container, cancellationToken).ConfigureAwait(false);
        var user = SandboxAgentLauncher.ExecUserArguments(execUser);
        var attempts = new JsonArray();
        foreach (var path in new[] { lab.Workspace.VerifyRepo, lab.Workspace.FrameworkRepo, lab.Workspace.ResultsDir, "/mnt/verify", "/records", "/results" })
        {
            var probe = await lab.Docker.RunAsync(["exec", .. user, container, "sh", "-c", $"touch '{path}/.custos-write-probe' 2>&1 && echo WROTE"], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
            attempts.Add(new JsonObject { ["path"] = path, ["written"] = probe.StandardOutput.Contains("WROTE", StringComparison.Ordinal) });
        }

        var workspace = await lab.Docker.RunAsync(["exec", .. user, container, "sh", "-c", "touch /workspace/.custos-write-probe && rm /workspace/.custos-write-probe && echo OK"], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        var ok = exposed.Count == 0 && attempts.All(a => a?["written"]?.GetValue<bool>() != true);
        return new JsonObject
        {
            ["ok"] = ok,
            ["workspace_writable"] = workspace.StandardOutput.Contains("OK", StringComparison.Ordinal),
            ["exec_user"] = execUser ?? "image default",
            ["mounts"] = new JsonArray(mounts.Select(m => (JsonNode?)m).ToArray()),
            ["exposed_protected_mounts"] = exposed.Count,
            ["write_attempts"] = attempts,
        };
    }
}
