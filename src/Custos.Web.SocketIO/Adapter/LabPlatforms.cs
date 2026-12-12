using System.Runtime.CompilerServices;
using Custos.Core.Foundations;

namespace Custos.Web.SocketIO.Adapter;

/// <summary>
/// 作り替えの間だけの橋（アダプタ適合キットの作業指示書 タスク4）：まだ共通コアへ移していない部品は Lab を受け取っている。
/// 移した部品（判定器など）は基盤とドライバ（<see cref="IPlatform"/>）を受け取るので、Lab からそれを引けるようにする。
/// すべての部品を移し終えたら外す。
/// </summary>
internal static class LabPlatforms
{
    private static readonly ConditionalWeakTable<Lab.Lab, IPlatform> Map = [];

    /// <summary>Lab と、それを持つアダプタ（IPlatform）を結ぶ。</summary>
    public static void Register(Lab.Lab lab, IPlatform platform) => Map.AddOrUpdate(lab, platform);

    /// <summary>Lab を持つアダプタの基盤とドライバ。</summary>
    public static IPlatform Platform(this Lab.Lab lab) =>
        Map.TryGetValue(lab, out var platform) ? platform : throw new InvalidOperationException("この Lab はアダプタに結ばれていません");
}
