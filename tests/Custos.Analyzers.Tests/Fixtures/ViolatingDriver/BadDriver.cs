using Custos.Core.Config;
using Custos.Core.Judging;

namespace Custos.Drivers.Violating;

/// <summary>判定の型を参照するドライバ（違反の見本）。</summary>
public static class BadDriver
{
    /// <summary>所見を作ってしまう。</summary>
    public static Finding Report() =>
        Finding.Create("driver", "made_up", Severity.High, 1, "security", "ドライバが所見を作った", null, null, "here");
}
