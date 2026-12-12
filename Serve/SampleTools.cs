using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using SQLitePCL;

namespace SampleIndex.Serve;

// Parameter names are snake_case on purpose: they are the tool's argument names on the wire.
#pragma warning disable IDE1006

[McpServerToolType]
internal sealed class SampleTools(Store store)
{
    const int MaxLimit = 200;

    const string D_Type = "loop or one-shot";
    const string D_Category = "e.g. kick, snare, bass, pad, vocal, drums, riser (see library_overview)";
    const string D_Role = "drums, bass, melodic, vocal or fx";
    const string D_Genre = "Genre, e.g. 'Deep House', 'Drum n Bass' (see library_overview)";
    const string D_Pack = "Part of a pack name (case-insensitive)";
    const string D_Bpm = "Target tempo";
    const string D_BpmTol = "Allowed tempo difference in BPM";
    const string D_Half = "Also accept half and double the target tempo";
    const string D_Key = "Key, e.g. 'Am', 'F# minor', 'Eb major' or Camelot '8A'";
    const string D_Compat = "Also accept harmonically compatible keys (Camelot neighbours and relative key)";
    const string D_Root = "Root note of one-shots, e.g. 'C#' (pitch class, any octave)";
    const string D_MinDur = "Minimum length in seconds";
    const string D_MaxDur = "Maximum length in seconds";
    const string D_Bars = "Exact loop length in bars";
    const string D_Lyrics = "true: only vocals with real sung/spoken words; false: exclude them";
    const string D_Four = "Drum loops with a four-on-the-floor kick";
    const string D_Midi = "Only samples that have a transcribed MIDI file (notes or drums)";
    const string D_Sample = "Sample id, or its file path (Windows, WSL or relative to the library root)";

    static int Limit(int n) => n is < 1 or > MaxLimit ? throw new McpException($"limit must be 1-{MaxLimit}") : n;

    [McpServerTool(Name = "library_overview", ReadOnly = true, Idempotent = true)]
    [Description("Library totals and the values the filters accept (types, categories, roles, genres with counts).")]
    public JsonObject LibraryOverview()
    {
        using var db = store.Open();
        JsonArray Count(string col, int n = 100)
        {
            var arr = new JsonArray();
            using var c = Store.Command(db, $"select {col}, count(*) c from samples where {col} is not null group by 1 order by c desc limit {n}", []);
            using var r = c.ExecuteReader();
            while (r.Read()) arr.Add(new JsonObject { ["value"] = r.GetString(0), ["samples"] = r.GetInt64(1) });
            return arr;
        }
        var emb = new JsonObject();
        using (var c = Store.Command(db, "select model, count(*) from embeddings group by model", []))
        using (var r = c.ExecuteReader())
            while (r.Read()) emb[r.GetString(0)] = r.GetInt64(1);
        long N(string sql) => Convert.ToInt64(Store.Scalar(db, sql));
        return new JsonObject
        {
            ["root"] = store.Root, ["built"] = Store.Built(db),
            ["packs"] = N("select count(*) from packs"), ["samples"] = N("select count(*) from samples"),
            ["types"] = Count("type"), ["roles"] = Count("role"), ["categories"] = Count("category"),
            ["genres_top100"] = Count("genre"),
            ["with_lyrics"] = N("select count(*) from samples where has_words = 1"),
            ["with_notes_midi"] = N("select count(*) from samples where notes_midi_path is not null"),
            ["with_drum_midi"] = N("select count(*) from samples where drum_midi_path is not null"),
            ["embeddings"] = emb, ["notes"] = Store.Scalar(db, "select value from library where key = 'notes'") as string,
        };
    }

    [McpServerTool(Name = "search_samples", ReadOnly = true, Idempotent = true)]
    [Description("Find samples by filters and/or words. Returns matches with file paths, tempo, key and MIDI paths.")]
    public JsonObject SearchSamples(
        [Description("Words to find in names, tags, genres, lyrics (prefix match, all words required)")] string? text = null,
        [Description(D_Type)] string? type = null, [Description(D_Category)] string? category = null,
        [Description(D_Role)] string? role = null, [Description(D_Genre)] string? genre = null, [Description(D_Pack)] string? pack = null,
        [Description(D_Bpm)] double? bpm = null, [Description(D_BpmTol)] double bpm_tolerance = 2.0, [Description(D_Half)] bool half_double = false,
        [Description(D_Key)] string? key = null, [Description(D_Compat)] bool compatible_keys = false, [Description(D_Root)] string? root_note = null,
        [Description(D_MinDur)] double? min_duration_s = null, [Description(D_MaxDur)] double? max_duration_s = null, [Description(D_Bars)] double? bars = null,
        [Description(D_Lyrics)] bool? has_lyrics = null, [Description(D_Four)] bool? four_on_the_floor = null, [Description(D_Midi)] bool? has_midi = null,
        [Description("relevance, bpm, duration, name or random")] string sort = "relevance",
        [Description("1-200")] int limit = 25, [Description("Skip this many results")] int offset = 0)
    {
        var (where, args) = new Filters(type, category, role, genre, pack, bpm, bpm_tolerance, half_double, key, compatible_keys, root_note,
                                        min_duration_s, max_duration_s, bars, has_lyrics, four_on_the_floor, has_midi).Build();
        var order = sort switch
        {
            "relevance" or "name" => "s.path", "bpm" => "s.bpm", "duration" => "s.duration_s", "random" => "random()",
            _ => throw new McpException("sort must be relevance, bpm, duration, name or random"),
        };
        if (sort == "name") order = "s.filename";
        var from = "samples s join packs p on p.id = s.pack_id";
        if (!string.IsNullOrWhiteSpace(text))
        {
            from = "samples_fts join samples s on s.id = samples_fts.id join packs p on p.id = s.pack_id";
            where.Insert(0, $"samples_fts match $p{args.Count}");
            args.Add(Store.FtsQuery(text));
            if (sort == "relevance") order = "samples_fts.rank";
        }
        using var db = store.Open();
        var cond = string.Join(" and ", where);
        var total = Convert.ToInt64(Store.Scalar(db, $"select count(*) from {from} where {cond}", [.. args]));
        var results = new JsonArray();
        using (var c = Store.Command(db, $"select {Store.RowCols} from {from} where {cond} order by {order} limit {Limit(limit)} offset {Math.Max(0, offset)}", args))
        using (var r = c.ExecuteReader())
            while (r.Read()) results.Add(store.Compact(r));
        return new JsonObject { ["total"] = total, ["offset"] = offset, ["results"] = results };
    }

    [McpServerTool(Name = "describe_sound", ReadOnly = true, Idempotent = true)]
    [Description("Find samples that sound like a text description (CLAP audio-text similarity), optionally filtered.")]
    public JsonObject DescribeSound(
        [Description("What it should sound like, e.g. 'warm detuned analog pad', 'crunchy breakbeat with vinyl noise'")] string description,
        [Description(D_Type)] string? type = null, [Description(D_Category)] string? category = null,
        [Description(D_Role)] string? role = null, [Description(D_Genre)] string? genre = null, [Description(D_Pack)] string? pack = null,
        [Description(D_Bpm)] double? bpm = null, [Description(D_BpmTol)] double bpm_tolerance = 2.0, [Description(D_Half)] bool half_double = false,
        [Description(D_Key)] string? key = null, [Description(D_Compat)] bool compatible_keys = false, [Description(D_Root)] string? root_note = null,
        [Description(D_MinDur)] double? min_duration_s = null, [Description(D_MaxDur)] double? max_duration_s = null, [Description(D_Bars)] double? bars = null,
        [Description(D_Lyrics)] bool? has_lyrics = null, [Description(D_Four)] bool? four_on_the_floor = null, [Description(D_Midi)] bool? has_midi = null,
        [Description("1-200")] int limit = 20)
    {
        if (string.IsNullOrWhiteSpace(description)) throw new McpException("description is empty");
        var f = new Filters(type, category, role, genre, pack, bpm, bpm_tolerance, half_double, key, compatible_keys, root_note,
                            min_duration_s, max_duration_s, bars, has_lyrics, four_on_the_floor, has_midi);
        var q = store.EmbedText(description);
        using var db = store.Open();
        var top = store.Nearest("clap", q, AllowedIds(db, f, null), [], Limit(limit));
        return new JsonObject { ["results"] = Results(db, top) };
    }

    [McpServerTool(Name = "similar_samples", ReadOnly = true, Idempotent = true)]
    [Description("Samples that sound like a given sample. Exact duplicates (same audio) are left out.")]
    public JsonObject SimilarSamples(
        [Description(D_Sample)] string sample,
        [Description("clap: overall sound/timbre; effnet: style/genre feel; mert: musical content")] string model = "clap",
        [Description(D_Type)] string? type = null, [Description(D_Category)] string? category = null,
        [Description(D_Role)] string? role = null, [Description(D_Genre)] string? genre = null, [Description(D_Pack)] string? pack = null,
        [Description(D_Bpm)] double? bpm = null, [Description(D_BpmTol)] double bpm_tolerance = 2.0, [Description(D_Half)] bool half_double = false,
        [Description(D_Key)] string? key = null, [Description(D_Compat)] bool compatible_keys = false, [Description(D_Root)] string? root_note = null,
        [Description(D_MinDur)] double? min_duration_s = null, [Description(D_MaxDur)] double? max_duration_s = null,
        [Description("Leave out samples from the same pack")] bool exclude_same_pack = false,
        [Description("1-200")] int limit = 20)
    {
        if (model is not ("clap" or "effnet" or "mert")) throw new McpException("model must be clap, effnet or mert");
        var f = new Filters(type, category, role, genre, pack, bpm, bpm_tolerance, half_double, key, compatible_keys, root_note,
                            min_duration_s, max_duration_s);
        using var db = store.Open();
        var (id, packId, md5) = FindSample(db, sample);
        var v = store.VectorOf(model, id) ?? throw new McpException($"no {model} embedding for this sample; try another model");
        var exclude = new HashSet<string> { id };
        if (md5 is not null)
        {
            using var c = Store.Command(db, "select id from samples where audio_md5 = $p0", [md5]);
            using var r = c.ExecuteReader();
            while (r.Read()) exclude.Add(r.GetString(0));
        }
        var top = store.Nearest(model, v, AllowedIds(db, f, exclude_same_pack ? packId : null), exclude, Limit(limit));
        return new JsonObject
        {
            ["source"] = store.RowsById(db, [id])[id], ["model"] = model, ["results"] = Results(db, top),
        };
    }

    [McpServerTool(Name = "get_sample", ReadOnly = true, Idempotent = true)]
    [Description("Everything known about one sample: all analysed values, review flags, duplicates and MIDI files.")]
    public JsonObject GetSample(
        [Description(D_Sample)] string sample,
        [Description("Also return the full analysis record with every field's confidence and source")] bool include_raw = false)
    {
        using var db = store.Open();
        var (id, _, _) = FindSample(db, sample);
        var o = new JsonObject();
        string? raw = null;
        using (var c = Store.Command(db, "select p.name as pack, s.* from samples s join packs p on p.id = s.pack_id where s.id = $p0", [id]))
        using (var r = c.ExecuteReader())
        {
            r.Read();
            o["file"] = store.WinPath(r.GetString(r.GetOrdinal("path")));
            for (int i = 0; i < r.FieldCount; i++)
            {
                var name = r.GetName(i);
                if (r.IsDBNull(i) || name == "pack_id") continue;
                if (name == "json") { raw = r.GetString(i); continue; }
                var val = r.GetValue(i);
                o[name] = name is "midi_path" or "notes_midi_path" or "drum_midi_path" ? store.WinPath((string)val) : Node(val);
            }
        }
        o["review"] = Rows(db, "select field, reason from review_queue where sample_id = $p0", id);
        o["duplicates"] = Rows(db, "select other_path, how from duplicates where sample_id = $p0", id);
        var midi = Rows(db, "select * from midi_files where sample_id = $p0", id);
        foreach (var m in midi.OfType<JsonObject>())
            if (m["path"]?.GetValue<string>() is { } p) m["path"] = store.WinPath(p);
        o["midi_files"] = midi;
        if (include_raw && raw is not null) o["raw"] = JsonNode.Parse(raw);
        return o;
    }

    [McpServerTool(Name = "list_packs", ReadOnly = true, Idempotent = true)]
    [Description("Packs with their size, main categories, tempos, keys and genres.")]
    public JsonObject ListPacks(
        [Description("Part of a pack name")] string? query = null,
        [Description("1-200")] int limit = 50, [Description("Skip this many packs")] int offset = 0)
    {
        using var db = store.Open();
        var (w, a) = string.IsNullOrWhiteSpace(query) ? ("", new List<object?>()) : ("where name like $p0", [$"%{query}%"]);
        var total = Convert.ToInt64(Store.Scalar(db, $"select count(*) from packs {w}", [.. a]));
        var packs = new JsonArray();
        var list = new List<(long id, string name, string path, long files, long review, string? summary)>();
        using (var c = Store.Command(db, $"select id, name, path, file_count, review_items, summary from packs {w} order by name limit {Limit(limit)} offset {Math.Max(0, offset)}", a))
        using (var r = c.ExecuteReader())
            while (r.Read())
                list.Add((r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? 0 : r.GetInt64(3), r.IsDBNull(4) ? 0 : r.GetInt64(4), r.IsDBNull(5) ? null : r.GetString(5)));
        foreach (var p in list)
        {
            var s = p.summary is null ? new JsonObject() : JsonNode.Parse(p.summary)!.AsObject();
            JsonObject Top(string k, int n)
            {
                var o = new JsonObject();
                if (s[k] is JsonObject d)
                    foreach (var kv in d.OrderByDescending(kv => kv.Value?.GetValue<double>() ?? 0).Take(n)) o[kv.Key] = kv.Value?.DeepClone();
                return o;
            }
            var genres = new JsonObject();
            using (var c = Store.Command(db, "select genre, count(*) c from samples where pack_id = $p0 and genre is not null group by 1 order by c desc limit 3", [p.id]))
            using (var r = c.ExecuteReader())
                while (r.Read()) genres[r.GetString(0)] = r.GetInt64(1);
            packs.Add(new JsonObject
            {
                ["name"] = p.name, ["folder"] = store.WinPath(p.path), ["files"] = p.files, ["types"] = s["types"]?.DeepClone(),
                ["categories"] = Top("categories", 8), ["loop_bpms"] = Top("loop_bpms", 5), ["keys"] = Top("keys", 5),
                ["genres"] = genres, ["review_items"] = p.review,
            });
        }
        return new JsonObject { ["total"] = total, ["offset"] = offset, ["packs"] = packs };
    }

    // SQLite authorizer action codes that a plain SELECT needs.
    static readonly HashSet<int> AllowedSql = [raw.SQLITE_SELECT, raw.SQLITE_READ, raw.SQLITE_FUNCTION, raw.SQLITE_RECURSIVE];

    [McpServerTool(Name = "run_sql", ReadOnly = true, Idempotent = true)]
    [Description("Read-only SQL on the index. samples.path is relative to the library root; samples.json holds the full record.")]
    public JsonObject RunSql(
        [Description("One SELECT (or WITH ... SELECT) statement. Tables: samples, packs, review_queue, duplicates, midi_files, embeddings, samples_fts, library")] string sql,
        [Description("1-500")] int max_rows = 100)
    {
        if (max_rows is < 1 or > 500) throw new McpException("max_rows must be 1-500");
        using var db = store.Open();
        raw.sqlite3_set_authorizer(db.Handle, (strdelegate_authorizer)((_, action, _, _, _, _) =>
            AllowedSql.Contains(action) ? raw.SQLITE_OK : raw.SQLITE_DENY), null);
        try
        {
            using var c = db.CreateCommand();
            c.CommandText = sql;
            using var r = c.ExecuteReader();
            var cols = new JsonArray();
            for (int i = 0; i < r.FieldCount; i++) cols.Add(r.GetName(i));
            var rows = new JsonArray();
            bool truncated = false;
            while (r.Read())
            {
                if (rows.Count == max_rows) { truncated = true; break; }
                var row = new JsonArray();
                for (int i = 0; i < r.FieldCount; i++)
                    row.Add(r.IsDBNull(i) ? null : r.GetValue(i) switch
                    {
                        byte[] b => JsonValue.Create($"<{b.Length} bytes>"),
                        string s => JsonValue.Create(s.Length > 2000 ? s[..2000] : s),
                        var v => Node(v),
                    });
                rows.Add(row);
            }
            return new JsonObject { ["columns"] = cols, ["rows"] = rows, ["truncated"] = truncated };
        }
        catch (SqliteException e)
        {
            throw new McpException($"SQL error: {e.Message} (only single read-only SELECT statements are allowed)");
        }
    }

    // ------------------------------------------------------------ helpers

    (string id, long packId, string? md5) FindSample(SqliteConnection db, string sample)
    {
        foreach (var (sql, arg) in new[] { ("select id, pack_id, audio_md5 from samples where id = $p0", sample.Trim()),
                                           ("select id, pack_id, audio_md5 from samples where path = $p0 collate nocase", store.RelPath(sample)) })
        {
            using var c = Store.Command(db, sql, [arg]);
            using var r = c.ExecuteReader();
            if (r.Read()) return (r.GetString(0), r.GetInt64(1), r.IsDBNull(2) ? null : r.GetString(2));
        }
        throw new McpException($"sample not found: {sample}");
    }

    static HashSet<string>? AllowedIds(SqliteConnection db, Filters f, long? excludePack)
    {
        var (where, args) = f.Build();
        if (excludePack is { } ep) { where.Add($"s.pack_id <> $p{args.Count}"); args.Add(ep); }
        if (where.Count == 1) return null;
        var set = new HashSet<string>();
        using var c = Store.Command(db, $"select s.id from samples s join packs p on p.id = s.pack_id where {string.Join(" and ", where)}", args);
        using var r = c.ExecuteReader();
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    }

    JsonArray Results(SqliteConnection db, List<(string id, float score)> top)
    {
        var rows = store.RowsById(db, top.Select(t => t.id).ToList());
        var arr = new JsonArray();
        foreach (var (id, score) in top)
            if (rows.TryGetValue(id, out var o)) { o["score"] = Math.Round(score, 4); arr.Add(o); }
        return arr;
    }

    static JsonArray Rows(SqliteConnection db, string sql, params object?[] args)
    {
        var arr = new JsonArray();
        using var c = Store.Command(db, sql, args);
        using var r = c.ExecuteReader();
        while (r.Read())
        {
            var o = new JsonObject();
            for (int i = 0; i < r.FieldCount; i++) o[r.GetName(i)] = r.IsDBNull(i) ? null : Node(r.GetValue(i));
            arr.Add(o);
        }
        return arr;
    }

    static JsonNode? Node(object v) => v switch
    {
        long l => JsonValue.Create(l),
        double d => JsonValue.Create(d),
        string s => JsonValue.Create(s),
        byte[] b => JsonValue.Create($"<{b.Length} bytes>"),
        _ => JsonValue.Create(v.ToString()),
    };
}
