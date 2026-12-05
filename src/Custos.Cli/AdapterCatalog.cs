using Custos.Core.Adapters;
using Custos.Core.Config;
using Custos.Core.Util;
using Custos.Web.SocketIO.Adapter;

namespace Custos.Cli;

/// <summary>
/// 同梱するプラットフォームアダプタの一覧（設計書 第14.4節：公式の実装を同梱する）。app.yaml の adapter の名前から作る。
/// コマンドは <see cref="IPlatformAdapter"/> だけを使い、アダプタの実装（Custos.Web.SocketIO など）を参照するのは、Cli の中ではここだけにする。
/// アダプタを足すときは、ここに1行足す。
/// </summary>
public static class AdapterCatalog
{
    /// <summary>使えるアダプタの名前。</summary>
    public static IReadOnlyList<string> Names { get; } = [WebSocketIOAdapter.AdapterName];

    /// <summary>作る。知らない名前なら例外。</summary>
    public static IPlatformAdapter Create(string name, Workspace workspace, ConfigSet config, string? dockerHost, Action<string> log) => name switch
    {
        WebSocketIOAdapter.AdapterName => new WebSocketIOAdapter(workspace, config, dockerHost, log),
        _ => throw new CustosException($"知らないアダプタです：{name}（app.yaml の adapter。使えるもの：{string.Join(", ", Names)}）"),
    };
}
