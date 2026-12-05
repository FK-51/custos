namespace Custos.Cli.Commands;

/// <summary>段階2：再現性のコマンド（設計書 第27.2節）。</summary>
public static class ReproCommands
{
    /// <summary>custos replay：手のログからの再生（一致の検査）。</summary>
    public static async Task<int> ReplayAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var reproduction = context.Reproduction;
        var run = context.Results.Begin("replay", context.Config.Hash, context.Config.FileHashes);
        var findings = await reproduction.ReplayAsync(run, args.Get("game"), cancellationToken).ConfigureAwait(false);
        return JudgeCommands.Finish(context, run, "replay", findings, null, !args.Flag("no-register"));
    }

    /// <summary>custos determinism：決定性の等級を測る（第22.7節）。</summary>
    public static async Task<int> DeterminismAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var reproduction = context.Reproduction;
        var run = context.Results.Begin("determinism", context.Config.Hash, context.Config.FileHashes);

        // --scenario：ほかのシナリオ（校正用バグの確認用シナリオなど）が決定的かを確かめる。以前は help に書いてあるのに読んでいなかった
        var result = await reproduction.DeterminismAsync(run, (int)args.Number("runs", 5), args.Get("scenario"), cancellationToken).ConfigureAwait(false);
        return JudgeCommands.Finish(context, run, "determinism", result.Findings, result.Summary, false);
    }

    /// <summary>custos probe time：制限時間の検査（時間切れと着手を同時に。第25.8節）。テスト用ビルドで実行する。</summary>
    public static async Task<int> TimeAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var reproduction = context.Reproduction;
        var run = context.Results.Begin("probe-time", context.Config.Hash, context.Config.FileHashes);
        var findings = await reproduction.TimeAsync(run, cancellationToken).ConfigureAwait(false);
        return JudgeCommands.Finish(context, run, "time", findings, null, !args.Flag("no-register"));
    }

    /// <summary>custos probe disruption：切断・再接続・再起動の注入（第25.8節、第26.5節）。</summary>
    public static async Task<int> DisruptionAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var reproduction = context.Reproduction;
        var run = context.Results.Begin("probe-disruption", context.Config.Hash, context.Config.FileHashes);
        var findings = await reproduction.DisruptionAsync(run, cancellationToken).ConfigureAwait(false);
        return JudgeCommands.Finish(context, run, "disruption", findings, null, !args.Flag("no-register"));
    }
}
