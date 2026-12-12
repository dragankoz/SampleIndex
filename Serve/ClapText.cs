using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace SampleIndex.Serve;

/// <summary>
/// CLAP's text encoder (laion/larger_clap_music_and_speech), exported to ONNX by
/// sample-analyzer/scripts/export_clap_text.py. Turns a description into the 512-d unit vector that
/// the stored CLAP audio embeddings are compared with.
/// </summary>
internal sealed class ClapText : IDisposable
{
    readonly RobertaBpe _tok;
    readonly InferenceSession _session;

    public ClapText(string dir)
    {
        foreach (var f in new[] { "clap_text.onnx", "vocab.json", "merges.txt" })
            if (!File.Exists(Path.Combine(dir, f))) throw new FileNotFoundException($"CLAP text model file missing: {Path.Combine(dir, f)}");
        _tok = new RobertaBpe(Path.Combine(dir, "vocab.json"), Path.Combine(dir, "merges.txt"));
        using var opts = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        _session = new InferenceSession(Path.Combine(dir, "clap_text.onnx"), opts);
    }

    public int[] Tokenize(string text) => _tok.Encode(text);

    public float[] Embed(string text)
    {
        var ids = _tok.Encode(text);
        var shape = new[] { 1, ids.Length };
        var input = new DenseTensor<long>(ids.Select(i => (long)i).ToArray(), shape);
        var mask = new DenseTensor<long>(Enumerable.Repeat(1L, ids.Length).ToArray(), shape);
        using var results = _session.Run([
            NamedOnnxValue.CreateFromTensor("input_ids", input),
            NamedOnnxValue.CreateFromTensor("attention_mask", mask),
        ]);
        return results[0].AsEnumerable<float>().ToArray();
    }

    /// <summary>Checks token ids and embeddings against the cases Python wrote at export time.</summary>
    public (int failures, string report) SelfTest(string casesPath)
    {
        var sb = new StringBuilder();
        int bad = 0;
        foreach (var c in JsonDocument.Parse(File.ReadAllText(casesPath)).RootElement.EnumerateArray())
        {
            var text = c.GetProperty("text").GetString()!;
            var want = c.GetProperty("ids").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            var got = Tokenize(text);
            var refEmb = c.GetProperty("embedding").EnumerateArray().Select(e => e.GetSingle()).ToArray();
            var emb = Embed(text);
            var cos = System.Numerics.Tensors.TensorPrimitives.Dot<float>(refEmb, emb);
            var idsOk = want.SequenceEqual(got);
            if (!idsOk || cos < 0.9999f) bad++;
            sb.AppendLine($"{(idsOk ? "ok " : "IDS")} cos {cos:F6}  {JsonSerializer.Serialize(text)}"
                          + (idsOk ? "" : $"\n    want {string.Join(',', want)}\n    got  {string.Join(',', got)}"));
        }
        return (bad, sb.ToString());
    }

    public void Dispose() => _session.Dispose();
}

/// <summary>Byte-level BPE as used by RoBERTa / GPT-2 (add_prefix_space = false): &lt;s&gt; tokens &lt;/s&gt;.</summary>
internal sealed partial class RobertaBpe
{
    const int Bos = 0, Eos = 2, Unk = 3, MaxLen = 512;

    readonly Dictionary<string, int> _vocab;
    readonly Dictionary<(string, string), int> _ranks = [];
    readonly char[] _byteToChar = new char[256];
    readonly Dictionary<string, string[]> _cache = [];

    public RobertaBpe(string vocabPath, string mergesPath)
    {
        _vocab = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(vocabPath))!;
        int rank = 0;
        foreach (var line in File.ReadLines(mergesPath))
        {
            if (line.StartsWith("#version") || line.Length == 0) continue;
            var sp = line.IndexOf(' ');
            if (sp > 0) _ranks[(line[..sp], line[(sp + 1)..])] = rank++;
        }
        // GPT-2's reversible byte -> printable character map.
        var bs = new List<int>();
        for (int b = '!'; b <= '~'; b++) bs.Add(b);
        for (int b = '¡'; b <= '¬'; b++) bs.Add(b);
        for (int b = '®'; b <= 'ÿ'; b++) bs.Add(b);
        int n = 0;
        for (int b = 0; b < 256; b++)
            _byteToChar[b] = bs.Contains(b) ? (char)b : (char)(256 + n++);
    }

    [GeneratedRegex(@"'s|'t|'re|'ve|'m|'ll|'d| ?\p{L}+| ?\p{N}+| ?[^\s\p{L}\p{N}]+|\s+(?!\S)|\s+")]
    private static partial Regex PreTokenize();

    public int[] Encode(string text)
    {
        var ids = new List<int> { Bos };
        foreach (Match m in PreTokenize().Matches(text))
        {
            var mapped = new string(Encoding.UTF8.GetBytes(m.Value).Select(b => _byteToChar[b]).ToArray());
            foreach (var piece in Bpe(mapped))
                ids.Add(_vocab.TryGetValue(piece, out var id) ? id : Unk);
        }
        if (ids.Count > MaxLen - 1) ids.RemoveRange(MaxLen - 1, ids.Count - (MaxLen - 1));
        ids.Add(Eos);
        return [.. ids];
    }

    string[] Bpe(string token)
    {
        lock (_cache)
            if (_cache.TryGetValue(token, out var hit)) return hit;
        // Split into characters, keeping surrogate pairs together (none occur after byte mapping, but be safe).
        var parts = new List<string>();
        for (int i = 0; i < token.Length; i++)
            parts.Add(char.IsHighSurrogate(token[i]) && i + 1 < token.Length ? token.Substring(i++, 2) : token[i].ToString());
        while (parts.Count > 1)
        {
            int best = int.MaxValue, at = -1;
            for (int i = 0; i < parts.Count - 1; i++)
                if (_ranks.TryGetValue((parts[i], parts[i + 1]), out var r) && r < best) { best = r; at = i; }
            if (at < 0) break;
            var (a, b) = (parts[at], parts[at + 1]);
            var merged = new List<string>(parts.Count);
            for (int i = 0; i < parts.Count; i++)
            {
                if (i < parts.Count - 1 && parts[i] == a && parts[i + 1] == b) { merged.Add(a + b); i++; }
                else merged.Add(parts[i]);
            }
            parts = merged;
        }
        var result = parts.ToArray();
        lock (_cache)
            if (_cache.Count < 50_000) _cache[token] = result;
        return result;
    }
}
