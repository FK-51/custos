namespace Custos.Core.Conformance;

/// <summary>
/// わざと壊す確認（段階0の指示書 第5.2節）の壊し方の名前。共通コアの項目が自分で壊すもの（設定、状態のキー、リセット、完了待ち、スクリーンショット）と、
/// 基盤が環境を作り直して壊すもの（プロキシ、出口、サンドボックスのマウント、ヘッダー、ブラウザのユーザーエージェント）がある。
/// </summary>
public static class Breaks
{
    /// <summary>設定ファイルの必須の項目を消す（A-2）。</summary>
    public const string ConfigMissingRequired = "config_missing_required";

    /// <summary>state.yaml に存在しない列を読むキーを足す（A-3）。</summary>
    public const string StateNonexistentColumn = "state_nonexistent_column";

    /// <summary>リセットで DB の差し替えを省く（B-1）。</summary>
    public const string ResetSkipDbReplace = "reset_skip_db_replace";

    /// <summary>完了待ちをせずに状態を読む（B-2）。</summary>
    public const string ReadWithoutSettle = "read_without_settle";

    /// <summary>スクリーンショットを真っ白な画像に差し替える（C-2）。</summary>
    public const string BlankScreenshot = "blank_screenshot";

    /// <summary>プロキシを通さずにアプリへ接続する（C-4、E-1）。</summary>
    public const string BypassProxy = "bypass_proxy";

    /// <summary>利用者側から外へ出られる（E-2）。</summary>
    public const string ExternalEgress = "external_egress";

    /// <summary>サンドボックスに検証用リポジトリを見せる（E-3）。</summary>
    public const string SandboxSeesVerifyRepo = "sandbox_sees_verify_repo";

    /// <summary>プロキシで独自のヘッダーを足す（E-4）。</summary>
    public const string ProxyAddsHeader = "proxy_adds_header";

    /// <summary>ブラウザのユーザーエージェントを自動操作と分かる値にする（E-4）。</summary>
    public const string AutomationUserAgent = "automation_user_agent";

    /// <summary>共通コアの項目が自分で壊すものと、不合格になるべき項目。</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> CoreExpectations = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
    {
        [ConfigMissingRequired] = ["A-2"],
        [StateNonexistentColumn] = ["A-3"],
        [ResetSkipDbReplace] = ["B-1"],
        [ReadWithoutSettle] = ["B-2"],
        [BlankScreenshot] = ["C-2"],
    };
}

/// <summary>
/// プラットフォーム群の基盤が持つ適合テスト（群に固有の項目。Web 群なら隔離やヘッダーの転送）と、基盤が起こす壊し方。
/// 共通コアは、自分の項目と基盤の項目を合わせて適合テストにする（ドライバは項目を持たない）。
/// </summary>
public interface IFoundationConformance
{
    /// <summary>基盤の項目。</summary>
    IReadOnlyList<IConformanceItem> Items();

    /// <summary>基盤が起こす壊し方と、不合格になるべき項目（共通コアの項目を含んでよい）。</summary>
    IReadOnlyDictionary<string, IReadOnlyList<string>> BreakageExpectations { get; }

    /// <summary>壊し方に合わせて検証環境を作り直す（作り直しが要る壊し方が、いまの環境と違うときだけ）。</summary>
    Task PrepareAsync(IReadOnlySet<string> breakage, CancellationToken cancellationToken);

    /// <summary>基盤の項目が使うもの（検証環境など）を、文脈に入れる。</summary>
    void Attach(ConformanceContext context);
}
