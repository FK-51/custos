namespace PathDriver;

/// <summary>検証設定を読むドライバ（違反の見本）。</summary>
public static class ReadsConfig
{
    /// <summary>検証設定の型を使ってしまう。</summary>
    public static string? Name(Custos.Core.Config.ConfigSet config) => config?.App.Name;
}
