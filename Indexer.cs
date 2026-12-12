using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace SampleIndex;

/// <summary>
/// The 'index' command: read every pack's metadata.json (+ embedding sidecars) and build one SQLite file.
/// The database is built under a temporary name and swapped in at the end, so readers never see a half-built index.
/// </summary>
internal static partial class Indexer
{
    public const int SchemaVersion = 3;

    readonly record struct Col(string Name, string Type, Func<Rec, object?> Get);

    // Flattened, query-friendly columns. Everything else (and every field's source/alternatives) stays in 'json'.
    static readonly Col[] Cols =
    [
        new("id", "TEXT PRIMARY KEY", r => r.Str("id")),
        new("path", "TEXT NOT NULL", r => r.Str("path")),
        new("folder", "TEXT", r => r.Str("folder")),
        new("filename", "TEXT", r => r.Str("filename")),
        new("format", "TEXT", r => r.Sub("file", "format")),
        new("size_bytes", "INTEGER", r => r.Sub("file", "size_bytes")),
        new("audio_md5", "TEXT", r => r.Sub("file", "audio_md5")),
        new("decoded_from_rx2", "INTEGER", r => r.Sub("file", "decoded_from_rx2")),
        new("error", "TEXT", r => r.Str("error")),
        new("duration_s", "REAL", r => r.V("technical", "duration_s")),
        new("sample_rate", "INTEGER", r => r.V("technical", "sample_rate")),
        new("bit_depth", "TEXT", r => r.V("technical", "bit_depth")?.ToString()),
        new("channels", "INTEGER", r => r.V("technical", "channels")),
        new("type", "TEXT", r => r.V("metadata", "type")),
        new("type_conf", "REAL", r => r.C("metadata", "type")),
        new("category", "TEXT", r => r.V("metadata", "category")),
        new("category_conf", "REAL", r => r.C("metadata", "category")),
        new("role", "TEXT", r => r.V("metadata", "role")),
        new("variant", "TEXT", r => r.V("metadata", "variant")),
        // genre: the genre in the names, else a usable audio-model style (see Genre.Pick); one spelling per genre.
        new("genre", "TEXT", r => Genre.Pick(r)?.Value),
        new("genre_parent", "TEXT", r => Genre.Pick(r)?.Parent),
        new("genre_conf", "REAL", r => Genre.Pick(r)?.Confidence),
        new("genre_source", "TEXT", r => Genre.Pick(r)?.Source),
        // genre_styles: the audio model's raw top 3, unfiltered, for anyone who wants its view.
        new("genre_styles", "TEXT", r => r.ArrayJoin("ml", "genre", "style", 3)),
        new("genre_from_names", "TEXT", r => Genre.Canon(r.V("metadata", "genre_from_names") as string)),
        new("mood", "TEXT", r => r.V("ml", "mood")),
        new("mood_theme", "TEXT", r => r.ArrayJoin("ml", "mood_theme", "tag", 3)),
        new("instruments", "TEXT", r => r.ArrayJoin("ml", "instruments", "instrument", 3)),
        new("tags", "TEXT", r => r.Tags()),
        new("lyrics", "TEXT", r => r.V("vocal", "lyrics")),
        new("has_words", "INTEGER", r => r.Attr("vocal", "lyrics", "has_words")),
        new("vocables", "INTEGER", r => r.Attr("vocal", "lyrics", "vocables")),
        new("vocal_language", "TEXT", r => r.Attr("vocal", "lyrics", "language")),
        new("bpm", "REAL", r => r.V("metadata", "bpm")),
        new("bpm_conf", "REAL", r => r.C("metadata", "bpm")),
        new("bars", "REAL", r => r.V("loop", "bar_count")),
        new("bars_fit", "INTEGER", r => r.Attr("loop", "bar_count", "fits")),
        new("swing_percent", "REAL", r => r.V("loop", "swing_percent")),
        new("key", "TEXT", r => r.V("pitch", "key")),
        new("key_conf", "REAL", r => r.C("pitch", "key")),
        new("camelot", "TEXT", r => r.Attr("pitch", "key", "camelot")),
        new("root_note", "TEXT", r => r.Obj("pitch", "root_note", "note") ?? r.Obj("pitch", "root_note", "pc")),
        new("root_pc", "TEXT", r => r.Obj("pitch", "root_note", "pc")),
        new("root_midi", "INTEGER", r => r.Obj("pitch", "root_note", "midi")),
        new("root_cents", "REAL", r => r.Obj("pitch", "root_note", "cents")),
        new("root_hz", "REAL", r => r.Obj("pitch", "root_note", "hz")),
        new("root_conf", "REAL", r => r.C("pitch", "root_note")),
        new("lufs", "REAL", r => r.V("technical", "lufs")),
        new("true_peak_dbtp", "REAL", r => r.V("technical", "true_peak_dbtp")),
        new("sample_peak_dbfs", "REAL", r => r.V("technical", "sample_peak_dbfs")),
        new("rms_dbfs", "REAL", r => r.V("technical", "rms_dbfs")),
        new("crest_factor_db", "REAL", r => r.V("technical", "crest_factor_db")),
        new("leading_silence_ms", "REAL", r => r.V("technical", "leading_silence_ms")),
        new("trailing_silence_ms", "REAL", r => r.V("technical", "trailing_silence_ms")),
        new("clipping", "INTEGER", r => r.V("technical", "clipping")),
        new("dc_offset", "REAL", r => r.V("technical", "dc_offset")),
        new("stereo", "INTEGER", r => r.V("technical", "stereo")),
        new("stereo_width", "REAL", r => r.V("technical", "stereo_width")),
        new("stereo_correlation", "REAL", r => r.V("technical", "stereo_correlation")),
        new("mono_compatibility", "TEXT", r => r.V("technical", "mono_compatibility")),
        new("bandwidth_hz", "REAL", r => r.V("technical", "bandwidth_cutoff_hz")),
        new("lowpassed", "INTEGER", r => r.Attr("technical", "bandwidth_cutoff_hz", "lowpassed")),
        new("loop_point_click", "INTEGER", r => r.V("technical", "loop_point_click")),
        new("attack_ms", "REAL", r => r.V("envelope", "attack_ms")),
        new("decay_ms", "REAL", r => r.V("envelope", "decay_ms")),
        new("tail_ms", "REAL", r => r.V("envelope", "tail_ms")),
        new("sustain_level_db", "REAL", r => r.V("envelope", "sustain_level_db")),
        new("onset_count", "INTEGER", r => r.V("envelope", "onset_count")),
        new("percussive_ratio", "REAL", r => r.V("envelope", "percussive_ratio")),
        new("tonal_ratio", "REAL", r => r.V("envelope", "tonal_ratio")),
        new("brightness", "REAL", r => r.V("timbre", "brightness")),
        new("noisiness", "REAL", r => r.V("timbre", "noisiness")),
        new("rolloff_hz", "REAL", r => r.V("timbre", "rolloff_85_hz")),
        new("band_sub", "REAL", r => r.Obj("timbre", "band_energy", "sub")),
        new("band_low", "REAL", r => r.Obj("timbre", "band_energy", "low")),
        new("band_low_mid", "REAL", r => r.Obj("timbre", "band_energy", "low_mid")),
        new("band_mid", "REAL", r => r.Obj("timbre", "band_energy", "mid")),
        new("band_presence", "REAL", r => r.Obj("timbre", "band_energy", "presence")),
        new("band_air", "REAL", r => r.Obj("timbre", "band_energy", "air")),
        new("reverb", "TEXT", r => r.V("timbre", "reverb")),
        new("saturation", "TEXT", r => r.V("timbre", "saturation")),
        new("midi_path", "TEXT", r => r.Obj("loop", "pack_midi", "path")),
        // Stage 2 audio-to-MIDI (files under _analysis\midi\).
        new("notes_midi_path", "TEXT", r => r.Obj("pitch", "transcription", "midi")),
        new("note_count", "INTEGER", r => r.Obj("pitch", "transcription", "note_count")),
        new("note_lowest", "TEXT", r => r.Obj("pitch", "transcription", "lowest")),
        new("note_highest", "TEXT", r => r.Obj("pitch", "transcription", "highest")),
        new("max_polyphony", "INTEGER", r => r.Obj("pitch", "transcription", "max_polyphony")),
        new("key_from_notes", "TEXT", r => r.V("pitch", "key_from_transcription")),
        new("drum_midi_path", "TEXT", r => r.Obj("loop", "drum_transcription", "midi")),
        new("four_on_the_floor", "INTEGER", r => r.Obj("loop", "drum_transcription", "four_on_the_floor")),
        new("kick_pattern", "TEXT", r => r.Pattern("kick")),
        new("snare_pattern", "TEXT", r => r.Pattern("snare")),
        new("hihat_pattern", "TEXT", r => r.Pattern("hihat")),
        new("duplicate_count", "INTEGER", r => r.ArrayLen("ml", "duplicates")),
        new("review_count", "INTEGER", r => r.E.TryGetProperty("review", out var v) && v.ValueKind == JsonValueKind.Array ? v.GetArrayLength() : 0),
        new("json", "TEXT", r => r.E.GetRawText()),
    ];

    static string Schema()
    {
        var sb = new StringBuilder();
        sb.AppendLine("""
            CREATE TABLE library(key TEXT PRIMARY KEY, value TEXT);
            CREATE TABLE packs(
              id INTEGER PRIMARY KEY, name TEXT NOT NULL, path TEXT NOT NULL UNIQUE, analyzed TEXT, generator TEXT,
              schema TEXT, stages TEXT, file_count INTEGER, review_items INTEGER, summary TEXT);
            """);
        sb.Append("CREATE TABLE samples(\n  pack_id INTEGER NOT NULL REFERENCES packs(id),\n");
        sb.AppendJoin(",\n", Cols.Select(c => $"  {c.Name} {c.Type}"));
        sb.AppendLine(");");
        sb.AppendLine("""
            CREATE TABLE review_queue(sample_id TEXT NOT NULL, field TEXT, reason TEXT);
            CREATE TABLE duplicates(sample_id TEXT NOT NULL, other_path TEXT, how TEXT);
            CREATE TABLE midi_files(
              path TEXT PRIMARY KEY, pack_id INTEGER, sample_id TEXT, match TEXT, match_confidence REAL,
              note_count INTEGER, length_beats REAL, lowest TEXT, highest TEXT, max_polyphony INTEGER,
              key TEXT, key_conf REAL, tempo_bpm REAL, error TEXT);
            CREATE TABLE embeddings(sample_id TEXT NOT NULL, model TEXT NOT NULL, dim INTEGER, dtype TEXT, vector BLOB,
              PRIMARY KEY(sample_id, model)) WITHOUT ROWID;
            CREATE VIRTUAL TABLE samples_fts USING fts5(id UNINDEXED, text, tokenize = "unicode61 tokenchars '#'");
            CREATE INDEX ix_samples_pack ON samples(pack_id);
            CREATE INDEX ix_samples_path ON samples(path);
            CREATE INDEX ix_samples_category ON samples(category, type);
            CREATE INDEX ix_samples_role ON samples(role, type);
            CREATE INDEX ix_samples_bpm ON samples(bpm);
            CREATE INDEX ix_samples_key ON samples(key);
            CREATE INDEX ix_samples_root ON samples(root_pc);
            CREATE INDEX ix_samples_md5 ON samples(audio_md5);
            CREATE INDEX ix_samples_genre ON samples(genre);
            CREATE INDEX ix_review_sample ON review_queue(sample_id);
            CREATE INDEX ix_dup_sample ON duplicates(sample_id);
            CREATE VIEW review AS
              SELECT r.field, r.reason, s.path, s.id AS sample_id, p.name AS pack
              FROM review_queue r JOIN samples s ON s.id = r.sample_id JOIN packs p ON p.id = s.pack_id;
            """);
        return sb.ToString();
    }

    public static int Run(Options o)
    {
        var sw = Stopwatch.StartNew();
        var packDirs = Library.PackDirs(o.Root).ToList();
        var tmp = o.DbPath + ".building";
        if (File.Exists(tmp)) File.Delete(tmp);
        int nPacks = 0, nSamples = 0, nEmb = 0;
        var pending = new List<string>();
        var badPacks = new List<string>();

        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = tmp, Pooling = false }.ToString()))
        {
            db.Open();
            Exec(db, "PRAGMA page_size = 8192; PRAGMA journal_mode = OFF; PRAGMA synchronous = OFF;");
            Exec(db, Schema());
            using var tx = db.BeginTransaction();

            var insPack = Cmd(db, tx, "INSERT INTO packs(name, path, analyzed, generator, schema, stages, file_count, review_items, summary) " +
                                      "VALUES($name, $path, $analyzed, $generator, $schema, $stages, $files, $reviews, $summary) RETURNING id");
            var insSample = Cmd(db, tx, $"INSERT INTO samples(pack_id, {string.Join(", ", Cols.Select(c => c.Name))}) " +
                                        $"VALUES($pack_id, {string.Join(", ", Cols.Select(c => "$" + c.Name))})");
            var insReview = Cmd(db, tx, "INSERT INTO review_queue VALUES($id, $field, $reason)");
            var insDup = Cmd(db, tx, "INSERT INTO duplicates VALUES($id, $other, $how)");
            var insFts = Cmd(db, tx, "INSERT INTO samples_fts(id, text) VALUES($id, $text)");
            var insMidi = Cmd(db, tx, "INSERT OR REPLACE INTO midi_files VALUES($path, $pack, $sid, $match, $mconf, $notes, $beats, $low, $high, $poly, $key, $kconf, $tempo, $error)");
            var insEmb = Cmd(db, tx, "INSERT OR REPLACE INTO embeddings VALUES($id, $model, $dim, $dtype, $vec)");

            foreach (var dir in packDirs)
            {
                var metaPath = Path.Combine(dir, "metadata.json");
                if (!File.Exists(metaPath)) { pending.Add(Path.GetFileName(dir)); continue; }
                JsonDocument doc;
                try { doc = JsonDocument.Parse(File.ReadAllBytes(metaPath)); }
                catch (Exception e) { badPacks.Add($"{Path.GetFileName(dir)}: {e.Message}"); continue; }
                using (doc)
                {
                    var m = doc.RootElement;
                    var summary = m.TryGetProperty("summary", out var s) ? s : default;
                    Bind(insPack, "$name", Prop(m, "pack") ?? Path.GetFileName(dir));
                    Bind(insPack, "$path", Prop(m, "path") ?? Path.GetFileName(dir));
                    Bind(insPack, "$analyzed", Prop(m, "created"));
                    Bind(insPack, "$generator", Prop(m, "generator"));
                    Bind(insPack, "$schema", Prop(m, "schema"));
                    Bind(insPack, "$stages", m.TryGetProperty("stages_completed", out var st) ? st.GetRawText() : null);
                    Bind(insPack, "$files", summary.ValueKind == JsonValueKind.Object && summary.TryGetProperty("file_count", out var fc) ? fc.GetInt32() : null);
                    Bind(insPack, "$reviews", m.TryGetProperty("review_queue", out var rq) ? rq.GetArrayLength() : 0);
                    Bind(insPack, "$summary", summary.ValueKind == JsonValueKind.Object ? summary.GetRawText() : null);
                    long packId = (long)insPack.ExecuteScalar()!;
                    nPacks++;

                    foreach (var e in m.GetProperty("samples").EnumerateArray())
                    {
                        var r = new Rec(e);
                        Bind(insSample, "$pack_id", packId);
                        foreach (var c in Cols) Bind(insSample, "$" + c.Name, c.Get(r));
                        insSample.ExecuteNonQuery();
                        nSamples++;
                        var id = r.Str("id")!;

                        if (e.TryGetProperty("review", out var rv) && rv.ValueKind == JsonValueKind.Array)
                            foreach (var item in rv.EnumerateArray())
                            {
                                Bind(insReview, "$id", id); Bind(insReview, "$field", Prop(item, "field")); Bind(insReview, "$reason", Prop(item, "reason"));
                                insReview.ExecuteNonQuery();
                            }
                        if (r.Raw("ml", "duplicates") is { ValueKind: JsonValueKind.Array } dups)
                            foreach (var d in dups.EnumerateArray())
                            {
                                Bind(insDup, "$id", id); Bind(insDup, "$other", Prop(d, "path")); Bind(insDup, "$how", Prop(d, "how"));
                                insDup.ExecuteNonQuery();
                            }
                        Bind(insFts, "$id", id); Bind(insFts, "$text", SearchText(r));
                        insFts.ExecuteNonQuery();
                    }

                    if (m.TryGetProperty("midi_files", out var midis) && midis.ValueKind == JsonValueKind.Array)
                        foreach (var mf in midis.EnumerateArray())
                        {
                            var key = mf.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.Object ? k : default;
                            Bind(insMidi, "$path", Prop(mf, "path")); Bind(insMidi, "$pack", packId);
                            Bind(insMidi, "$sid", Prop(mf, "sample_id")); Bind(insMidi, "$match", Prop(mf, "match"));
                            Bind(insMidi, "$mconf", Num(mf, "match_confidence")); Bind(insMidi, "$notes", Num(mf, "note_count"));
                            Bind(insMidi, "$beats", Num(mf, "length_beats")); Bind(insMidi, "$low", Prop(mf, "lowest"));
                            Bind(insMidi, "$high", Prop(mf, "highest")); Bind(insMidi, "$poly", Num(mf, "max_polyphony"));
                            Bind(insMidi, "$key", key.ValueKind == JsonValueKind.Object ? Prop(key, "value") : null);
                            Bind(insMidi, "$kconf", key.ValueKind == JsonValueKind.Object ? Num(key, "confidence") : null);
                            Bind(insMidi, "$tempo", Num(mf, "tempo_bpm")); Bind(insMidi, "$error", Prop(mf, "error"));
                            insMidi.ExecuteNonQuery();
                        }
                }

                nEmb += LoadEmbeddings(Path.Combine(o.Root, Library.AnalysisDir, "embeddings", Path.GetFileName(dir)), insEmb);
                if (nPacks % 25 == 0) Console.WriteLine($"  {nPacks} packs, {nSamples} samples  {sw.Elapsed:mm\\:ss}");
            }

            void Lib(string k, object? v)
            {
                using var c = Cmd(db, tx, "INSERT OR REPLACE INTO library VALUES($k, $v)");
                Bind(c, "$k", k); Bind(c, "$v", v); c.ExecuteNonQuery();
            }
            Lib("root", o.Root);
            Lib("root_wsl", Library.ToWsl(o.Root));
            Lib("built", DateTime.Now.ToString("s"));
            Lib("index_schema_version", SchemaVersion);
            Lib("paths", "samples.path is relative to 'root' (backslashes, no drive letter)");
            Lib("notes", "MIDI 60 = C4 (Ableton calls it C3). Keys use sharps. Each field in samples.json is {value, confidence, source}.");
            Lib("packs_indexed", nPacks);
            Lib("packs_pending", JsonSerializer.Serialize(pending));
            if (badPacks.Count > 0) Lib("packs_failed", JsonSerializer.Serialize(badPacks));
            tx.Commit();

            Exec(db, "INSERT INTO samples_fts(samples_fts) VALUES('optimize'); ANALYZE; PRAGMA journal_mode = DELETE;");
        }

        Replace(tmp, o.DbPath);
        Console.WriteLine($"index: {nPacks} packs, {nSamples} samples, {nEmb} embeddings -> {o.DbPath} " +
                          $"({new FileInfo(o.DbPath).Length / 1e6:F1} MB) in {sw.Elapsed:mm\\:ss}");
        if (pending.Count > 0) Console.WriteLine($"  {pending.Count} packs not analyzed yet");
        foreach (var b in badPacks) Console.WriteLine($"  unreadable metadata.json: {b}");
        return 0;
    }

    static void Replace(string tmp, string dest)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { File.Move(tmp, dest, overwrite: true); return; }
            catch (IOException) when (attempt < 5) { Thread.Sleep(1000); }
            catch (IOException e)
            {
                throw new IOException($"could not replace {dest} (is it open in another program?). The new index is at {tmp}. {e.Message}");
            }
        }
    }

    /// <summary>Read &lt;model&gt;.npy + &lt;model&gt;.ids.json pairs (float16/float32 matrices) into the embeddings table.</summary>
    static int LoadEmbeddings(string dir, SqliteCommand ins)
    {
        if (!Directory.Exists(dir)) return 0;
        int n = 0;
        foreach (var idsFile in Directory.EnumerateFiles(dir, "*.ids.json"))
        {
            var model = Path.GetFileName(idsFile)[..^".ids.json".Length];
            var npy = Path.Combine(dir, model + ".npy");
            if (!File.Exists(npy)) continue;
            using var ids = JsonDocument.Parse(File.ReadAllBytes(idsFile));
            var idList = ids.RootElement.GetProperty("ids").EnumerateArray().Select(x => x.GetString()!).ToList();
            var (rows, dim, dtype, data, offset) = ReadNpy(npy);
            if (rows != idList.Count) throw new InvalidDataException($"{npy}: {rows} rows but {idList.Count} ids");
            int item = dtype == "float16" ? 2 : 4;
            for (int i = 0; i < rows; i++)
            {
                Bind(ins, "$id", idList[i]); Bind(ins, "$model", model); Bind(ins, "$dim", dim); Bind(ins, "$dtype", dtype);
                Bind(ins, "$vec", data.AsSpan(offset + i * dim * item, dim * item).ToArray());
                ins.ExecuteNonQuery();
                n++;
            }
        }
        return n;
    }

    static (int rows, int dim, string dtype, byte[] data, int offset) ReadNpy(string path)
    {
        var b = File.ReadAllBytes(path);
        if (b.Length < 10 || b[0] != 0x93 || Encoding.ASCII.GetString(b, 1, 5) != "NUMPY") throw new InvalidDataException($"{path}: not a .npy file");
        int major = b[6];
        int hlen = major == 1 ? BitConverter.ToUInt16(b, 8) : BitConverter.ToInt32(b, 8);
        int hstart = major == 1 ? 10 : 12;
        var header = Encoding.ASCII.GetString(b, hstart, hlen);
        var descr = DescrRe().Match(header).Groups[1].Value;
        var shape = ShapeRe().Match(header);
        if (!shape.Success || header.Contains("'fortran_order': True")) throw new InvalidDataException($"{path}: unsupported header {header}");
        var dtype = descr switch { "<f2" => "float16", "<f4" => "float32", _ => throw new InvalidDataException($"{path}: dtype {descr}") };
        return (int.Parse(shape.Groups[1].Value), int.Parse(shape.Groups[2].Value), dtype, b, hstart + hlen);
    }

    [GeneratedRegex(@"'descr':\s*'([^']+)'")] private static partial Regex DescrRe();
    [GeneratedRegex(@"'shape':\s*\((\d+),\s*(\d+)\)")] private static partial Regex ShapeRe();
    [GeneratedRegex(@"[^A-Za-z0-9#]+|(?<=[a-z])(?=[A-Z])|(?<=[A-Za-z])(?=\d)|(?<=\d)(?=[A-Za-z])")] private static partial Regex WordSplit();

    /// <summary>Words for full-text search: file and folder names split into words, plus the decided labels.</summary>
    static string SearchText(Rec r)
    {
        var words = new List<string>();
        foreach (var part in (r.Str("path") ?? "").Split('\\'))
            words.AddRange(WordSplit().Split(Path.GetFileNameWithoutExtension(part)).Where(w => w.Length > 0));
        foreach (var v in new[] { r.V("metadata", "type"), r.V("metadata", "category"), r.V("metadata", "role"), r.V("metadata", "variant"),
                                  Genre.Pick(r)?.Value, r.ArrayJoin("ml", "genre", "style", 3), r.V("ml", "mood"), r.Tags(),
                                  r.ArrayJoin("ml", "mood_theme", "tag", 3), r.ArrayJoin("ml", "instruments", "instrument", 3),
                                  r.V("vocal", "lyrics"), r.V("pitch", "key"), r.Obj("pitch", "root_note", "pc") })
            if (v is string s && s.Length > 0) words.Add(s.Replace(",", " "));
        return string.Join(' ', words);
    }

    static void Exec(SqliteConnection db, string sql)
    {
        using var c = db.CreateCommand();
        c.CommandText = sql;
        c.ExecuteNonQuery();
    }

    static SqliteCommand Cmd(SqliteConnection db, SqliteTransaction tx, string sql)
    {
        var c = db.CreateCommand();
        c.Transaction = tx;
        c.CommandText = sql;
        foreach (Match p in Regex.Matches(sql, @"\$[a-z_0-9]+"))
            if (!c.Parameters.Contains(p.Value)) c.Parameters.Add(new SqliteParameter(p.Value, null));
        c.Prepare();
        return c;
    }

    static void Bind(SqliteCommand c, string name, object? v) => c.Parameters[name].Value = v ?? DBNull.Value;

    static string? Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static double? Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}

/// <summary>Accessors for one sample record: fields are {value, confidence, source, ...} objects inside sections.</summary>
internal readonly struct Rec(JsonElement e)
{
    public JsonElement E => e;

    public string? Str(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public object? Sub(string obj, string name) =>
        e.TryGetProperty(obj, out var o) && o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) ? Scalar(v) : null;

    JsonElement? Field(string sec, string name) =>
        e.TryGetProperty(sec, out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty(name, out var f) && f.ValueKind == JsonValueKind.Object
            ? f : null;

    public JsonElement? Raw(string sec, string name) => Field(sec, name) is { } f && f.TryGetProperty("value", out var v) ? v : null;

    public object? V(string sec, string name) => Raw(sec, name) is { } v ? Scalar(v) : null;

    public double? C(string sec, string name) =>
        Field(sec, name) is { } f && f.TryGetProperty("confidence", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDouble() : null;

    /// <summary>An extra attribute stored next to value/confidence (e.g. bar_count.fits, key.camelot).</summary>
    public object? Attr(string sec, string name, string attr) =>
        Field(sec, name) is { } f && f.TryGetProperty(attr, out var v) ? Scalar(v) : null;

    /// <summary>A member of an object-valued field (e.g. root_note.value.midi).</summary>
    public object? Obj(string sec, string name, string member) =>
        Raw(sec, name) is { ValueKind: JsonValueKind.Object } v && v.TryGetProperty(member, out var m) ? Scalar(m) : null;

    public int? ArrayLen(string sec, string name) => Raw(sec, name) is { ValueKind: JsonValueKind.Array } v ? v.GetArrayLength() : null;

    /// <summary>A member of the i-th object in an array-valued field (e.g. ml.genre.value[0].style).</summary>
    public object? ArrayMember(string sec, string name, int i, string member) =>
        Raw(sec, name) is { ValueKind: JsonValueKind.Array } v && v.GetArrayLength() > i && v[i].ValueKind == JsonValueKind.Object
        && v[i].TryGetProperty(member, out var m) ? Scalar(m) : null;

    /// <summary>The first n values of one member of an array-of-objects field, comma-separated, without repeats.</summary>
    public string? ArrayJoin(string sec, string name, string member, int n) =>
        Raw(sec, name) is { ValueKind: JsonValueKind.Array } v && v.GetArrayLength() > 0
            ? string.Join(", ", v.EnumerateArray().Take(n)
                .Select(t => t.ValueKind == JsonValueKind.Object && t.TryGetProperty(member, out var m) ? m.GetString() : null)
                .Where(s => !string.IsNullOrEmpty(s)).Distinct())
            : null;

    /// <summary>One instrument's 16-step drum pattern from the stage-2 drum transcription.</summary>
    public string? Pattern(string drum) =>
        Raw("loop", "drum_transcription") is { ValueKind: JsonValueKind.Object } v && v.TryGetProperty("pattern_16ths", out var p)
        && p.ValueKind == JsonValueKind.Object && p.TryGetProperty(drum, out var s) ? s.GetString() : null;

    public string? Tags() =>
        Raw("ml", "tags") is { ValueKind: JsonValueKind.Array } v
            ? string.Join(", ", v.EnumerateArray().Select(t => t.ValueKind == JsonValueKind.Object && t.TryGetProperty("tag", out var n) ? n.GetString() : t.ToString()))
            : null;

    static object? Scalar(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => v.TryGetInt64(out var l) ? l : v.GetDouble(),
        JsonValueKind.String => v.GetString(),
        JsonValueKind.True => 1L,
        JsonValueKind.False => 0L,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => v.GetRawText(),
    };
}
