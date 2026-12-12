using System.Numerics.Tensors;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;

namespace SampleIndex.Serve;

/// <summary>
/// Read-only access to samples.db. Every call opens the file briefly (no connection pool), so the
/// indexer can swap in a rebuilt samples.db while the server runs.
/// </summary>
internal sealed partial class Store(string dbPath, string root, string modelsDir)
{
    public string Root { get; } = root.TrimEnd('\\');

    public SqliteConnection Open()
    {
        if (!File.Exists(dbPath)) throw new McpException($"index not found: {dbPath} (build it with SampleIndex index)");
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    public static string? Built(SqliteConnection db) => Scalar(db, "select value from library where key = 'built'") as string;

    public static object? Scalar(SqliteConnection db, string sql, params object?[] args)
    {
        using var c = Command(db, sql, args);
        var v = c.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    public static SqliteCommand Command(SqliteConnection db, string sql, IReadOnlyList<object?> args)
    {
        var c = db.CreateCommand();
        c.CommandText = sql;
        for (int i = 0; i < args.Count; i++) c.Parameters.AddWithValue("$p" + i, args[i] ?? DBNull.Value);
        return c;
    }

    public string? WinPath(string? rel) => string.IsNullOrEmpty(rel) ? null : Root + "\\" + rel;

    /// <summary>A Windows path, a WSL path or a path relative to the root -> the relative form stored in samples.path.</summary>
    public string RelPath(string p)
    {
        p = p.Trim().Trim('"');
        foreach (var prefix in new[] { Root + "\\", Library.ToWsl(Root) + "/" })
            if (p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { p = p[prefix.Length..]; break; }
        return p.Replace('/', '\\');
    }

    // ------------------------------------------------------------ CLAP text (loaded on first use)

    ClapText? _clap;
    readonly Lock _clapLock = new();

    public float[] EmbedText(string text)
    {
        lock (_clapLock)
        {
            _clap ??= new ClapText(Path.Combine(modelsDir, "clap-text"));
            return _clap.Embed(text);
        }
    }

    // ------------------------------------------------------------ embeddings

    sealed record Matrix(string Built, string[] Ids, Dictionary<string, int> Index, Half[] Data, int Dim);

    readonly Dictionary<string, Matrix> _mats = [];
    readonly Lock _matLock = new();

    /// <summary>Unit-normalized vectors of one model, reloaded when the index is rebuilt.</summary>
    (string[] ids, Dictionary<string, int> index, Half[] data, int dim) Vectors(string model)
    {
        lock (_matLock)
        {
            using var db = Open();
            var built = Built(db) ?? "";
            if (_mats.TryGetValue(model, out var m) && m.Built == built) return (m.Ids, m.Index, m.Data, m.Dim);
            _mats.Remove(model);
            var count = Convert.ToInt32(Scalar(db, "select count(*) from embeddings where model = $p0", model));
            if (count == 0) throw new McpException($"no {model} embeddings in the index");
            var ids = new string[count];
            Half[]? data = null;
            int dim = 0, n = 0;
            var tmp = Array.Empty<float>();
            using (var c = Command(db, "select sample_id, dtype, dim, vector from embeddings where model = $p0", [model]))
            using (var r = c.ExecuteReader())
                while (r.Read() && n < count)
                {
                    if (data is null) { dim = r.GetInt32(2); data = new Half[(long)count * dim]; tmp = new float[dim]; }
                    var blob = (byte[])r.GetValue(3);
                    if (r.GetString(1) == "float16")
                        TensorPrimitives.ConvertToSingle(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(blob), tmp);
                    else
                        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(blob).CopyTo(tmp);
                    var norm = TensorPrimitives.Norm<float>(tmp);
                    if (norm > 0) TensorPrimitives.Divide(tmp, norm, tmp);
                    TensorPrimitives.ConvertToHalf(tmp, data.AsSpan(n * dim, dim));
                    ids[n++] = r.GetString(0);
                }
            var index = new Dictionary<string, int>(n);
            for (int i = 0; i < n; i++) index[ids[i]] = i;
            m = new Matrix(built, ids[..n], index, data!, dim);
            _mats[model] = m;
            Console.Error.WriteLine($"loaded {n} {model} embeddings");
            return (m.Ids, m.Index, m.Data, m.Dim);
        }
    }

    public float[]? VectorOf(string model, string sampleId)
    {
        var (_, index, data, dim) = Vectors(model);
        if (!index.TryGetValue(sampleId, out var i)) return null;
        var v = new float[dim];
        TensorPrimitives.ConvertToSingle(data.AsSpan(i * dim, dim), v);
        return v;
    }

    /// <summary>The n most similar samples to a query vector, among the allowed ids (null = all), skipping excluded ids.</summary>
    public List<(string id, float score)> Nearest(string model, float[] q, HashSet<string>? allowed, HashSet<string> exclude, int n)
    {
        var (ids, _, data, dim) = Vectors(model);
        if (q.Length != dim) throw new McpException($"query has {q.Length} dimensions, {model} has {dim}");
        var qn = q.ToArray();
        var norm = TensorPrimitives.Norm<float>(qn);
        if (norm > 0) TensorPrimitives.Divide(qn, norm, qn);
        var scores = new float[ids.Length];
        const int chunk = 4096;
        Parallel.For(0, (ids.Length + chunk - 1) / chunk, () => new float[dim], (c, _, buf) =>
        {
            int end = Math.Min(ids.Length, (c + 1) * chunk);
            for (int i = c * chunk; i < end; i++)
            {
                TensorPrimitives.ConvertToSingle(data.AsSpan(i * dim, dim), buf);
                scores[i] = TensorPrimitives.Dot<float>(buf, qn);
            }
            return buf;
        }, _ => { });
        var order = Enumerable.Range(0, ids.Length).ToArray();
        Array.Sort(scores.ToArray(), order);  // ascending
        var res = new List<(string, float)>(n);
        for (int k = order.Length - 1; k >= 0 && res.Count < n; k--)
        {
            var id = ids[order[k]];
            if (exclude.Contains(id) || (allowed is not null && !allowed.Contains(id))) continue;
            res.Add((id, scores[order[k]]));
        }
        return res;
    }

    // ------------------------------------------------------------ rows

    public const string RowCols = """
        s.id, s.path, p.name as pack, s.type, s.category, s.role, s.genre, s.bpm, s.key, s.root_note,
        s.bars, s.duration_s, s.tags, s.mood, s.mood_theme, s.instruments, s.lyrics, s.has_words, s.midi_path,
        s.notes_midi_path, s.drum_midi_path, s.kick_pattern, s.snare_pattern, s.hihat_pattern
        """;

    static readonly string[] Plain = ["type", "category", "role", "genre", "bpm", "key", "root_note", "bars", "tags", "mood", "mood_theme", "instruments"];

    /// <summary>One result row in the compact form the tools return.</summary>
    public JsonObject Compact(SqliteDataReader r, float? score = null)
    {
        object? Get(string col) { var i = r.GetOrdinal(col); return r.IsDBNull(i) ? null : r.GetValue(i); }
        var o = new JsonObject { ["id"] = r.GetString(r.GetOrdinal("id")), ["file"] = WinPath(Get("path") as string), ["pack"] = Get("pack") as string };
        foreach (var k in Plain)
            switch (Get(k))
            {
                case null: break;
                case string s when s.Length == 0: break;
                case string s: o[k] = s; break;
                case double d: o[k] = Math.Round(d, 2); break;
                case long l: o[k] = l; break;
            }
        o["duration_s"] = Get("duration_s") is double dur ? Math.Round(dur, 2) : null;
        if (Get("has_words") is long hw && hw == 1 && Get("lyrics") is string ly && ly.Length > 0)
            o["lyrics"] = ly.Length > 160 ? ly[..160] : ly;
        var midi = new JsonObject();
        foreach (var (k, c) in new[] { ("notes", "notes_midi_path"), ("drums", "drum_midi_path"), ("pack_midi", "midi_path") })
            if (Get(c) is string p && p.Length > 0) midi[k] = WinPath(p);
        if (midi.Count > 0) o["midi"] = midi;
        var pat = new JsonObject();
        foreach (var (k, c) in new[] { ("kick", "kick_pattern"), ("snare", "snare_pattern"), ("hihat", "hihat_pattern") })
            if (Get(c) is string p && p.Length > 0) pat[k] = p;
        if (pat.Count > 0) o["drum_pattern_16ths"] = pat;
        if (score is { } sc) o["score"] = Math.Round(sc, 4);
        return o;
    }

    public Dictionary<string, JsonObject> RowsById(SqliteConnection db, IReadOnlyList<string> ids)
    {
        var res = new Dictionary<string, JsonObject>();
        for (int i = 0; i < ids.Count; i += 500)
        {
            var chunk = ids.Skip(i).Take(500).ToList();
            var ph = string.Join(",", chunk.Select((_, j) => "$p" + j));
            using var c = Command(db, $"select {RowCols} from samples s join packs p on p.id = s.pack_id where s.id in ({ph})", chunk.Cast<object?>().ToList());
            using var r = c.ExecuteReader();
            while (r.Read()) res[r.GetString(0)] = Compact(r);
        }
        return res;
    }

    public static string FtsQuery(string text)
    {
        var words = WordRe().Matches(text).Select(m => m.Value).ToList();
        if (words.Count == 0) throw new McpException("search text has no words");
        return string.Join(" AND ", words.Select(w => $"\"{w}\"*"));
    }

    [GeneratedRegex(@"[\w#]+")] private static partial Regex WordRe();
}
