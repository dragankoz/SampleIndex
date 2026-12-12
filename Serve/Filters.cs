using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace SampleIndex.Serve;

/// <summary>The filter parameters shared by the search tools, turned into SQL conditions on samples s / packs p.</summary>
internal sealed record Filters(
    string? Type = null, string? Category = null, string? Role = null, string? Genre = null, string? Pack = null,
    double? Bpm = null, double BpmTolerance = 2.0, bool HalfDouble = false,
    string? Key = null, bool CompatibleKeys = false, string? RootNote = null,
    double? MinDuration = null, double? MaxDuration = null, double? Bars = null,
    bool? HasLyrics = null, bool? FourOnTheFloor = null, bool? HasMidi = null)
{
    public (List<string> where, List<object?> args) Build()
    {
        var w = new List<string> { "s.error is null" };
        var a = new List<object?>();
        string P(object? v) { a.Add(v); return "$p" + (a.Count - 1); }

        if (Type is { } t)
        {
            if (t is not ("loop" or "one-shot")) throw new McpException("type must be 'loop' or 'one-shot'");
            w.Add($"s.type = {P(t)}");
        }
        if (Category is { } c) w.Add($"s.category = {P(c)} collate nocase");
        if (Role is { } r) w.Add($"s.role = {P(r)} collate nocase");
        if (Genre is { } g) w.Add($"s.genre = {P(g)} collate nocase");
        if (Pack is { } pk) w.Add($"p.name like {P($"%{pk}%")}");
        if (Bpm is { } bpm)
        {
            var targets = HalfDouble ? new[] { bpm, bpm / 2, bpm * 2 } : [bpm];
            w.Add("(" + string.Join(" or ", targets.Select(x => $"s.bpm between {P(x - BpmTolerance)} and {P(x + BpmTolerance)}")) + ")");
        }
        if (Key is { } k)
        {
            var code = Keys.ParseKey(k) ?? throw new McpException($"can't read key '{k}'; use e.g. 'Am', 'F# minor', 'Eb major' or '8A'");
            var codes = CompatibleKeys ? Keys.Compatible(code) : [code];
            w.Add($"s.camelot in ({string.Join(",", codes.Select(x => P(x)))})");
        }
        if (RootNote is { } rn)
        {
            var pc = Keys.PitchClass(rn.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', '-'))
                     ?? throw new McpException($"can't read root note '{rn}'");
            w.Add($"s.root_pc = {P(pc)}");
        }
        if (MinDuration is { } mn) w.Add($"s.duration_s >= {P(mn)}");
        if (MaxDuration is { } mx) w.Add($"s.duration_s <= {P(mx)}");
        if (Bars is { } b) w.Add($"abs(s.bars - {P(b)}) < 0.01");
        if (HasLyrics is { } hl) w.Add($"coalesce(s.has_words, 0) = {P(hl ? 1 : 0)}");
        if (FourOnTheFloor is { } f4) w.Add($"coalesce(s.four_on_the_floor, 0) = {P(f4 ? 1 : 0)}");
        if (HasMidi is { } hm)
            w.Add($"(s.notes_midi_path is not null or s.drum_midi_path is not null or s.midi_path is not null) = {P(hm ? 1 : 0)}");
        return (w, a);
    }

    public bool IsEmpty => Build().where.Count == 1;
}

internal static partial class Keys
{
    static readonly string[] Pcs = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
    static readonly Dictionary<string, string> Enharmonic = new()
        { ["DB"] = "C#", ["EB"] = "D#", ["GB"] = "F#", ["AB"] = "G#", ["BB"] = "A#", ["CB"] = "B", ["FB"] = "E", ["E#"] = "F", ["B#"] = "C" };
    static readonly Dictionary<string, int> CamMinor = new()
        { ["G#"] = 1, ["D#"] = 2, ["A#"] = 3, ["F"] = 4, ["C"] = 5, ["G"] = 6, ["D"] = 7, ["A"] = 8, ["E"] = 9, ["B"] = 10, ["F#"] = 11, ["C#"] = 12 };
    static readonly Dictionary<string, int> CamMajor = new()
        { ["B"] = 1, ["F#"] = 2, ["C#"] = 3, ["G#"] = 4, ["D#"] = 5, ["A#"] = 6, ["F"] = 7, ["C"] = 8, ["G"] = 9, ["D"] = 10, ["A"] = 11, ["E"] = 12 };

    public static string? PitchClass(string s)
    {
        s = s.Trim().ToUpperInvariant().Replace("♯", "#").Replace("♭", "B");
        if (Enharmonic.TryGetValue(s, out var e)) s = e;
        return Pcs.Contains(s) ? s : null;
    }

    /// <summary>'Am', 'A minor', 'a min', 'F#m', 'Gb major', 'C', '8A' -> Camelot code like '8A'.</summary>
    public static string? ParseKey(string k)
    {
        k = k.Trim();
        var m = CamelotRe().Match(k);
        if (m.Success && int.Parse(m.Groups[1].Value) is >= 1 and <= 12)
            return $"{int.Parse(m.Groups[1].Value)}{m.Groups[2].Value.ToUpperInvariant()}";
        m = KeyRe().Match(k);
        if (!m.Success) return null;
        var pc = PitchClass(m.Groups[1].Value + m.Groups[2].Value);
        if (pc is null) return null;
        var minor = m.Groups[3].Value is "m" or "min" or "minor";
        return minor ? $"{CamMinor[pc]}A" : $"{CamMajor[pc]}B";
    }

    public static string[] Compatible(string code)
    {
        int n = int.Parse(code[..^1]);
        char l = code[^1];
        int up = n % 12 + 1, down = (n + 10) % 12 + 1;
        return [code, $"{up}{l}", $"{down}{l}", $"{n}{(l == 'A' ? 'B' : 'A')}"];
    }

    [GeneratedRegex(@"^(\d{1,2})\s*([ABab])$")] private static partial Regex CamelotRe();
    [GeneratedRegex(@"^([A-Ga-g])\s*([#b♯♭]?)\s*(m|min|minor|maj|major|M)?$")] private static partial Regex KeyRe();
}
