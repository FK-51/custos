using System.Text;
using System.Text.Json;
using Custos.Core.Util;

namespace Custos.Core.Facts;

/// <summary>
/// 事実の記録（facts.jsonl：1行に1件）を書く・読む。事実はドライバが報告し、共通コアが読む。
/// 書きかけの最後の行は読まない。通し番号は1から欠けなく増えることを、書くときに確かめる。
/// </summary>
public sealed class FactLog
{
    private readonly object _gate = new();
    private readonly string _path;
    private long _lastSeq = -1;

    /// <summary>ファイルを指定して作る（なければ、最初に書くときに作る）。</summary>
    public FactLog(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _path = path;
    }

    /// <summary>ファイルの場所。</summary>
    public string Path => _path;

    /// <summary>最後の通し番号（まだ1件もなければ 0）。</summary>
    public long LastSeq
    {
        get
        {
            lock (_gate)
            {
                if (_lastSeq < 0)
                {
                    var all = ReadAll();
                    _lastSeq = all.Count == 0 ? 0 : all[^1].Seq;
                }

                return _lastSeq;
            }
        }
    }

    /// <summary>1行の JSON にする。</summary>
    public static string Serialize(Fact fact) => JsonSerializer.Serialize(fact, Json.Compact);

    /// <summary>1行を読む。</summary>
    public static Fact Deserialize(string line) =>
        JsonSerializer.Deserialize<Fact>(line, Json.Compact) ?? throw new CustosException("事実の行を読めません");

    /// <summary>追記する。通し番号が最後の次でなければ例外（欠けや重なりを許さない）。</summary>
    public void Append(IEnumerable<Fact> facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        lock (_gate)
        {
            var last = LastSeq;
            var builder = new StringBuilder();
            foreach (var fact in facts)
            {
                if (fact.Seq != last + 1)
                {
                    throw new CustosException($"事実の通し番号が続いていません：{last} の次が {fact.Seq}");
                }

                last = fact.Seq;
                builder.Append(Serialize(fact)).Append('\n');
            }

            if (builder.Length == 0)
            {
                return;
            }

            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path) ?? ".");
            File.AppendAllText(_path, builder.ToString(), new UTF8Encoding(false));
            _lastSeq = last;
        }
    }

    /// <summary>すべての事実。</summary>
    public IReadOnlyList<Fact> ReadAll()
    {
        var facts = new List<Fact>();
        if (!File.Exists(_path))
        {
            return facts;
        }

        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = reader.ReadToEnd();
        var end = text.LastIndexOf('\n');
        if (end < 0)
        {
            return facts;
        }

        foreach (var line in text[..end].Split('\n'))
        {
            if (line.Length > 0)
            {
                facts.Add(Deserialize(line));
            }
        }

        return facts;
    }

    /// <summary>通し番号が since より後の事実。</summary>
    public IReadOnlyList<Fact> Since(long since) => ReadAll().Where(f => f.Seq > since).ToList();
}

/// <summary>事実の列を調べる補助。</summary>
public static class FactQueries
{
    /// <summary>生の通信の通し番号 since より後に出どころがある事実（since は含まない）。</summary>
    public static IEnumerable<Fact> AfterRaw(this IEnumerable<Fact> facts, long since) =>
        facts.Where(f => f.Origin.Stream != RawStreams.Traffic || f.Origin.Last > since);

    /// <summary>生の通信の通し番号の範囲（since より後、until 以下）に出どころがある事実。</summary>
    public static IEnumerable<Fact> WithinRaw(this IEnumerable<Fact> facts, long since, long? until) =>
        facts.Where(f => f.Origin.Stream == RawStreams.Traffic && f.Origin.Last > since && (until == null || f.Origin.Last <= until));

    /// <summary>送受信の事実だけ。</summary>
    public static IEnumerable<MessageFact> Messages(this IEnumerable<Fact> facts) => facts.OfType<MessageFact>();

    /// <summary>名前の付いた知らせか要求（Socket.IO のイベントにあたる）。</summary>
    public static bool IsNamed(this MessageFact message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return message.Channel is MessageChannel.Event or MessageChannel.Request && message.Name != null;
    }

    /// <summary>接続の識別子から、アプリが付けた識別子への対応（最後に開いたときのもの）。</summary>
    public static IReadOnlyDictionary<string, string> AppIds(this IEnumerable<Fact> facts)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var connection in facts.OfType<ConnectionFact>().Where(c => c.Event == ConnectionEvent.Opened && c.AppId != null))
        {
            map[connection.Connection] = connection.AppId ?? string.Empty;
        }

        return map;
    }
}
