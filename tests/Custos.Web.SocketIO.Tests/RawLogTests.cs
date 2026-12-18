using Custos.Web.Wire;

namespace Custos.Web.SocketIO.Tests;

/// <summary>基盤の生の記録（raw.jsonl。アダプタ適合キットの作業指示書 タスク3の2）。</summary>
public sealed class RawLogTests
{
    [Fact]
    public void RecordsAreNumberedAndReadBack()
    {
        var dir = Path.Combine(Path.GetTempPath(), "custos-raw-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "raw.jsonl");
            using (var writer = new RawLogWriter(path))
            {
                Assert.Equal(1, writer.Append(new WebRawRecord { Type = RawRecordTypes.ConnOpen, Conn = 1, Client = "10.0.0.2" }));
                var body = "40"u8.ToArray();
                Assert.Equal(2, writer.Append(new WebRawRecord { Type = RawRecordTypes.HttpRequest, Conn = 1, Client = "10.0.0.2", Method = "POST", Target = "/socket.io/?EIO=4&transport=polling&sid=abc", BodyKept = true, BodyB64 = Convert.ToBase64String(body), BodySize = body.Length }));
                Assert.Equal(3, writer.Append(new WebRawRecord { Type = RawRecordTypes.HttpResponse, Conn = 1, Client = "10.0.0.2", Status = 200, RequestSeq = 2, BodySize = 2, BodySha256 = "x" }));
            }

            // 書き直しても通し番号は続く
            using (var writer = new RawLogWriter(path))
            {
                Assert.Equal(3, writer.LastSeq);
                Assert.Equal(4, writer.Append(new WebRawRecord { Type = RawRecordTypes.ConnClose, Conn = 1, Client = "10.0.0.2", Reason = "client closed" }));
            }

            var records = RawLogReader.Read(path, 1);
            Assert.Equal([2L, 3L, 4L], records.Select(r => r.Seq));
            Assert.Equal("40", System.Text.Encoding.UTF8.GetString(records[0].Body()));
            Assert.Empty(records[1].Body());
            Assert.Equal(2, records[1].RequestSeq);
            Assert.Contains("\"type\":\"http_request\"", File.ReadAllLines(path)[1], StringComparison.Ordinal);

            // 書きかけの最後の行は読まない
            File.AppendAllText(path, "{\"seq\":5,\"type\":\"conn_open\"");
            Assert.Equal(4, RawLogReader.Read(path, 0).Count);

            var node = WebRawJson.ToNode(records[0]);
            Assert.Equal("POST", WebRawJson.FromNode(node)?.Method);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
