using System.Text.Json.Nodes;
using Custos.Core.Adapters;
using Custos.Core.Config;
using Custos.Core.Judging;
using Custos.Core.Onboarding;
using Custos.Core.Results;
using Custos.Core.Util;
using Custos.Core.Foundations;
using Custos.Verification.Onboarding;
using Custos.Web.Records;
using Custos.Web.Onboarding;

namespace Custos.Web.SocketIO.Adapter;

/// <summary>最初の繋ぎ込み（Web と Socket.IO。設計書 第24.10節、第24.11節）。</summary>
internal sealed class WebOnboarding : IOnboarding
{
    private readonly WebSocketIOAdapter _adapter;

    public WebOnboarding(WebSocketIOAdapter adapter)
    {
        _adapter = adapter;
    }

    private IPlatform Platform => _adapter;

    public Task<Observation> ObserveClickerAsync(long seed, TimeSpan duration, int maxSteps, CancellationToken cancellationToken) =>
        new Observer(Platform, _adapter.Log).ClickAsync(seed, duration, maxSteps, cancellationToken);

    public Task<Observation> ObserveHumanAsync(Func<Uri, CancellationToken, Task> waitForEnd, CancellationToken cancellationToken) =>
        new Observer(Platform, _adapter.Log).HumanAsync(waitForEnd, cancellationToken);

    public string Summarize(Observation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (observation.Range == Observation.RawRange)
        {
            return ObservedMessages.Summarize(Platform.DriverFor(observation.Session).Facts(0), observation.FromSeq, observation.ToSeq);
        }

        // 作り替えの間だけ：生の記録より前の観測は、いままでの記録から読む
        var store = new RecordStore(observation.RecordsDir);
        var entries = store.Read(observation.FromSeq - 1).Where(e => e.Seq <= observation.ToSeq).Select(e => (e.Dir ?? string.Empty, e.EventName, e.Sid, e.Kind));
        return ObservationSummary.Summarize(entries);
    }

    public Task<Observation> ObserveAiAsync(Run run, Core.Agents.RoleAgent agent, TimeSpan duration, int maxSteps, CancellationToken cancellationToken) =>
        ConfigAuthor.PlayAsync(Platform, run, agent, duration, maxSteps, _adapter.Log, cancellationToken);

    public Task<(JsonObject? Output, string? Error)> ConfigAuthorAsync(Run run, Core.Agents.RoleAgent agent, string task, string prompt, string schema, bool readCode, CancellationToken cancellationToken) =>
        ConfigAuthor.RunAsync(Platform, run, agent, task, prompt, schema, readCode, cancellationToken);

    public IReadOnlyList<ObservedMessage> Messages(Observation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        return observation.Range == Observation.RawRange
            ? ObservedMessages.FromFacts(Platform.DriverFor(observation.Session).Facts(0), observation.FromSeq, observation.ToSeq)
            : ReadMessages(observation);
    }

    /// <summary>
    /// 作り替えの間だけ：生の記録より前の観測（いままでの記録の行の番号の範囲）を、いままでの記録から読む。Socket.IO の EVENT と ACK だけ。
    /// ACK は、同じ接続の c2s の EVENT の確認応答の ID から、どのイベントへの返事かを引く。送り手・受け手は Engine.IO のセッション（sid）。
    /// </summary>
    internal static IReadOnlyList<ObservedMessage> ReadMessages(Observation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var store = new RecordStore(observation.RecordsDir);
        var pendingAcks = new Dictionary<(string, string, long), string>();
        var messages = new List<ObservedMessage>();
        foreach (var entry in store.Read(observation.FromSeq - 1))
        {
            if (entry.Seq > observation.ToSeq)
            {
                break;
            }

            if (entry.Kind != "eio" || entry.Sid == null || entry.Dir == null)
            {
                continue;
            }

            var payload = entry.Args as JsonArray ?? (entry.Args is { } single ? new JsonArray(single.DeepClone()) : []);
            if (entry.Sio == "event" && entry.EventName != null)
            {
                if (entry.Ack is { } ackId)
                {
                    pendingAcks[(entry.Sid, entry.Dir, ackId)] = entry.EventName;
                }

                messages.Add(new ObservedMessage(entry.Seq, entry.Dir, "event", entry.EventName, entry.Sid, (JsonArray)payload.DeepClone(), entry.Ts));
            }
            else if (entry.Sio == "ack" && entry.Ack is { } ack)
            {
                // 返事の向きは、要求と逆
                var requestDir = entry.Dir == "s2c" ? "c2s" : "s2c";
                pendingAcks.TryGetValue((entry.Sid, requestDir, ack), out var name);
                messages.Add(new ObservedMessage(entry.Seq, entry.Dir, "ack", name, entry.Sid, (JsonArray)payload.DeepClone(), entry.Ts));
            }
        }

        return messages;
    }

    public async Task<DbSchema?> SchemaAsync(CancellationToken cancellationToken)
    {
        if (Platform.Foundation.HasSession)
        {
            try
            {
                return await Platform.Foundation.ReadSchemaAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (CustosException e)
            {
                _adapter.Log("DB のスキーマを読めませんでした。最後に読んだものを使います：" + e.Message);
            }
        }

        var saved = Path.Combine(ConfigLoader.GeneratedDir(_adapter.Workspace.DataDir), "db-schema.json");
        return File.Exists(saved) ? DbSchema.FromJson(JsonNode.Parse(await File.ReadAllTextAsync(saved, cancellationToken).ConfigureAwait(false))) : null;
    }

    public async Task<(IReadOnlyList<ColumnStats> Columns, IReadOnlyList<SequenceStats> Sequences)> DbStatsAsync(DbSchema schema, CancellationToken cancellationToken)
    {
        if (!Platform.Foundation.HasSession)
        {
            return ([], []);
        }

        return (await UndeclaredProber.ColumnsAsync(Platform, schema, cancellationToken).ConfigureAwait(false), await UndeclaredProber.SequencesAsync(Platform, schema, cancellationToken).ConfigureAwait(false));
    }

    public Task<IReadOnlyList<Finding>> UndeclaredChecksAsync(Run run, IReadOnlyList<Observation> observations, CancellationToken cancellationToken) =>
        UndeclaredProber.RunAsync(Platform, _adapter.Config, run, observations, Messages, cancellationToken);
}
