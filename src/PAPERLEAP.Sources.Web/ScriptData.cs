using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PAPERLEAP.Sources.Web;

// Decode data literals only. Never execute JavaScript supplied by a comic site.
public static class ScriptData
{
    private const int MaxLength = 8 * 1024 * 1024;
    private const string Literal = "(?:\"(?:\\\\.|[^\"\\\\])*\"|'(?:\\\\.|[^'\\\\])*')";
    public static string StringValue(string literal)
    {
        if (literal.Length < 2) throw new InvalidDataException("无效脚本字符串。");
        return Regex.Replace(literal[1..^1], @"\\(u[0-9a-fA-F]{4}|x[0-9a-fA-F]{2}|[\s\S])", m => m.Groups[1].Value switch
        {
            "n" => "\n", "r" => "\r", "t" => "\t", "b" => "\b", "f" => "\f",
            var s when s.StartsWith('u') || s.StartsWith('x') => ((char)int.Parse(s[1..], NumberStyles.HexNumber)).ToString(),
            var s => s
        });
    }
    public static string Variable(string script, string name)
    {
        var m = Regex.Match(script, @"\b" + Regex.Escape(name) + @"\s*=\s*(" + Literal + @"|\d+)", RegexOptions.None, TimeSpan.FromSeconds(1));
        if (!m.Success) throw new InvalidDataException($"原站脚本缺少 {name}。");
        var value = m.Groups[1].Value;
        return value[0] is '\'' or '"' ? StringValue(value) : value;
    }
    public static string[] Array(string script, string name)
    {
        var m = Regex.Match(script, @"\b" + Regex.Escape(name) + @"\s*=\s*(\[(?:\s*" + Literal + @"\s*,?)*\s*\])", RegexOptions.None, TimeSpan.FromSeconds(1));
        if (!m.Success) throw new InvalidDataException($"原站脚本缺少 {name} 图片列表。");
        return Regex.Matches(m.Groups[1].Value, Literal).Select(x => StringValue(x.Value)).ToArray();
    }
    public static string Unpack(string script)
    {
        // Dean Edwards packer: extract payload/dictionary; substitute base-N words without eval.
        var m = Regex.Match(script, @"}\s*\(\s*(" + Literal + @")\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*(" + Literal + @")(?<tail>[\s\S]{0,200})", RegexOptions.None, TimeSpan.FromSeconds(1));
        if (!m.Success) return script;
        var payload = StringValue(m.Groups[1].Value);
        var radix = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        var count = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        if (radix is < 2 or > 62 || count > 100000) throw new InvalidDataException("原站脚本编码不受支持。");
        var dictionary = StringValue(m.Groups[4].Value);
        if (m.Groups["tail"].Value.Contains("splic", StringComparison.Ordinal) || m.Groups["tail"].Value.Contains("\\x73\\x70\\x6c\\x69\\x63", StringComparison.Ordinal))
            dictionary = DecompressBase64(dictionary);
        var words = dictionary.Split('|');
        var result = Regex.Replace(payload, @"\b[0-9a-zA-Z]+\b", token =>
        {
            long n = 0;
            foreach (var c in token.Value)
            {
                var digit = c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'z' ? c - 'a' + 10 : c - 'A' + 36;
                if (digit >= radix || n > count) return token.Value;
                n = n * radix + digit;
            }
            return n < words.Length && words[n].Length > 0 ? words[n] : token.Value;
        }, RegexOptions.None, TimeSpan.FromSeconds(2));
        if (result.Length > MaxLength) throw new InvalidDataException("脚本解码超过大小限制。");
        return result;
    }

    // LZ-string's base64 bit stream, bounded to prevent malformed data exhausting memory.
    public static string DecompressBase64(string input)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/=";
        var cursor = 0;
        var bit = 32;
        int Read(int bits)
        {
            var value = 0;
            for (var i = 0; i < bits; i++)
            {
                if (cursor >= input.Length) throw new InvalidDataException("压缩目录不完整。");
                var ch = alphabet.IndexOf(input[cursor]);
                if (ch < 0) throw new InvalidDataException("压缩目录字符无效。");
                if ((ch & bit) != 0) value |= 1 << i;
                bit >>= 1;
                if (bit == 0) { bit = 32; cursor++; }
            }
            return value;
        }
        var first = Read(2);
        if (first == 2) return "";
        var w = ((char)Read(first == 0 ? 8 : 16)).ToString();
        var dict = new List<string> { "", "", "", w };
        var result = new StringBuilder(w);
        var width = 3;
        var enlarge = 4;
        while (result.Length <= MaxLength && dict.Count < 1000000)
        {
            var code = Read(width);
            if (code == 2) return result.ToString();
            if (code is 0 or 1)
            {
                dict.Add(((char)Read(code == 0 ? 8 : 16)).ToString());
                code = dict.Count - 1;
                enlarge--;
            }
            if (enlarge == 0) { enlarge = 1 << width; width++; }
            var entry = code < dict.Count ? dict[code] : code == dict.Count ? w + w[0] : throw new InvalidDataException("压缩目录索引无效。");
            result.Append(entry);
            dict.Add(w + entry[0]);
            enlarge--;
            w = entry;
            if (enlarge == 0) { enlarge = 1 << width; width++; }
        }
        throw new InvalidDataException("压缩目录超过大小限制。");
    }
    public static JsonElement ObjectArgument(string script, string function)
    {
        var start = script.IndexOf(function, StringComparison.Ordinal);
        start = start < 0 ? -1 : script.IndexOf('{', start);
        if (start < 0) throw new InvalidDataException("原站未返回图片数据。");
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(script[start..]));
        using var doc = JsonDocument.ParseValue(ref reader);
        return doc.RootElement.Clone();
    }
}
