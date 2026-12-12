using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Custos.Core.Util;

namespace Custos.Core.Facts;

/// <summary>
/// 事実の中身（JSON）の正規化の決まり（作業指示書 タスク2の1。文書は kit/spec/facts.md）。
/// - オブジェクトのキーは、UTF-16 の符号単位の順（序数の順）に並べる。同じキーが重なったら後のものを使う（JavaScript と同じ）。
/// - 数値は IEEE 754 の倍精度として扱い、ECMAScript の Number::toString と同じ形で書く（1.0 は 1、1e21 は 1e+21、-0 は 0）。
///   倍精度で表せない値（非常に大きな整数など）は、倍精度に丸めた値になる。
/// - 文字列は JSON.stringify と同じ形で書く（" と \ と制御文字だけを逃がし、ほかの文字はそのまま。対になっていないサロゲートは \uXXXX）。
/// - 空白は入れない。
/// - 正規化した文字列の UTF-8 が <see cref="MaxInlineBytes"/>（1MiB）を超える中身は、事実に入れず、大きさとハッシュだけを持つ。
/// - バイナリは {"_binary_b64": "&lt;base64&gt;"} の形で表す（Socket.IO の添付など）。
/// </summary>
public static class FactJson
{
    /// <summary>
    /// 事実に中身をそのまま入れる上限（正規化した UTF-8 のバイト数）。Socket.IO の既定の上限（maxHttpBufferSize 1MB）と同じにし、
    /// 判定器が中身を読めない事実が、ふつうの使い方では出ないようにする。
    /// </summary>
    public const int MaxInlineBytes = 1024 * 1024;

    /// <summary>事実に入れる中身の、入れ子の深さの上限。</summary>
    public const int MaxInlineDepth = 64;

    /// <summary>正規化した文字列にする。</summary>
    public static string Canonical(JsonNode? node)
    {
        var builder = new StringBuilder();
        Write(node, builder);
        return builder.ToString();
    }

    /// <summary>
    /// 正規化した文字列から、中身（大きすぎるか、入れ子が深すぎれば null）、大きさ、ハッシュを作る。
    /// 入れ子の深さが <see cref="MaxInlineDepth"/> を超える中身も事実に入れない（読む側の JSON の既定の深さの上限。壊れた形の入力で使われる）。
    /// </summary>
    public static (JsonNode? Payload, long Size, string Sha256) Payload(JsonNode? node)
    {
        var text = Canonical(node);
        var bytes = Encoding.UTF8.GetBytes(text);
        JsonNode? payload = null;
        if (bytes.Length <= MaxInlineBytes)
        {
            try
            {
                payload = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { MaxDepth = MaxInlineDepth });
            }
            catch (JsonException)
            {
                payload = null;
            }
        }

        return (payload, bytes.Length, Hashing.Sha256Hex(bytes));
    }

    /// <summary>正規化した中身のハッシュ（事実の PayloadSha256 と比べる）。</summary>
    public static string Sha256(JsonNode? node) => Hashing.Sha256Hex(Encoding.UTF8.GetBytes(Canonical(node)));

    /// <summary>二つの JSON が、正規化した上で同じか。</summary>
    public static bool Same(JsonNode? a, JsonNode? b) => string.Equals(Canonical(a), Canonical(b), StringComparison.Ordinal);

    /// <summary>ECMAScript の Number::toString と同じ形で、倍精度の数を書く。</summary>
    public static string Number(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            // JSON.stringify は NaN と無限大を null にする
            return "null";
        }

        if (value == 0)
        {
            return "0";
        }

        var negative = value < 0;
        var shortest = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);

        // 最短の桁（s）と、10 の指数（n：s × 10^(n−k) が値）を取り出す
        var exponent = 0;
        var mantissa = shortest;
        var e = shortest.IndexOfAny(['E', 'e']);
        if (e >= 0)
        {
            exponent = int.Parse(shortest.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            mantissa = shortest[..e];
        }

        var dot = mantissa.IndexOf('.', StringComparison.Ordinal);
        var integerPart = dot >= 0 ? mantissa[..dot] : mantissa;
        var fractionPart = dot >= 0 ? mantissa[(dot + 1)..] : string.Empty;
        var digits = (integerPart + fractionPart).TrimStart('0');
        var leadingZeros = (integerPart + fractionPart).Length - digits.Length;
        digits = digits.TrimEnd('0');
        if (digits.Length == 0)
        {
            return "0";
        }

        var k = digits.Length;
        var n = integerPart.Length - leadingZeros + exponent;
        var builder = new StringBuilder();
        if (negative)
        {
            builder.Append('-');
        }

        if (k <= n && n <= 21)
        {
            builder.Append(digits).Append('0', n - k);
        }
        else if (0 < n && n <= 21)
        {
            builder.Append(digits, 0, n).Append('.').Append(digits, n, k - n);
        }
        else if (-6 < n && n <= 0)
        {
            builder.Append("0.").Append('0', -n).Append(digits);
        }
        else
        {
            var power = n - 1;
            builder.Append(digits[0]);
            if (k > 1)
            {
                builder.Append('.').Append(digits, 1, k - 1);
            }

            builder.Append('e').Append(power >= 0 ? '+' : '-').Append(Math.Abs(power).ToString(CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    /// <summary>JSON.stringify と同じ形で文字列を書く。</summary>
    public static string Quote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var builder = new StringBuilder(value.Length + 2);
        WriteString(value, builder);
        return builder.ToString();
    }

    private static void Write(JsonNode? node, StringBuilder builder)
    {
        switch (node)
        {
            case null:
                builder.Append("null");
                break;
            case JsonObject obj:
                builder.Append('{');
                var first = true;

                // 同じキーは JsonObject に二つ入らない（読み込みのときに後のものが残る）
                foreach (var pair in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    WriteString(pair.Key, builder);
                    builder.Append(':');
                    Write(pair.Value, builder);
                }

                builder.Append('}');
                break;
            case JsonArray array:
                builder.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                    {
                        builder.Append(',');
                    }

                    Write(array[i], builder);
                }

                builder.Append(']');
                break;
            case JsonValue value:
                WriteScalar(value, builder);
                break;
            default:
                throw new InvalidOperationException("知らない種類の JSON です");
        }
    }

    private static void WriteScalar(JsonValue value, StringBuilder builder)
    {
        // JsonValue は作り方（文字列から読んだか、値から作ったか）で中身の型が違うので、JSON の文字列から読み直して決める
        using var document = JsonDocument.Parse(value.ToJsonString());
        var element = document.RootElement;
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                WriteString(element.GetString() ?? string.Empty, builder);
                break;
            case JsonValueKind.Number:
                builder.Append(element.TryGetDouble(out var number) ? Number(number) : "null");
                break;
            case JsonValueKind.True:
                builder.Append("true");
                break;
            case JsonValueKind.False:
                builder.Append("false");
                break;
            default:
                builder.Append("null");
                break;
        }
    }

    private static void WriteString(string value, StringBuilder builder)
    {
        builder.Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (c < 0x20)
                    {
                        builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                    {
                        builder.Append(c).Append(value[i + 1]);
                        i++;
                    }
                    else if (char.IsSurrogate(c))
                    {
                        builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(c);
                    }

                    break;
            }
        }

        builder.Append('"');
    }
}
