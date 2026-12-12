using System.Globalization;
using System.Text.Json;

namespace SampleIndex;

/// <summary>
/// Chooses the one genre a sample is indexed under, and spells every genre the same way.
///
/// Pack, folder and file names say what genre a pack was made for, so they win when they name one.
/// The audio model (Discogs-EffNet, trained on full tracks) is used only when the names say nothing.
/// It hears isolated stems and effects as "Experimental"/"Abstract", so those catch-all styles and the
/// non-music styles are skipped, and effects categories get no genre from the model at all.
/// </summary>
internal static class Genre
{
    public readonly record struct Choice(string Value, string? Parent, double? Confidence, string Source);

    /// <summary>Lower-case spelling → canonical name. Canonical names follow the Discogs style names where one exists.</summary>
    static readonly Dictionary<string, string> Alias = new(StringComparer.OrdinalIgnoreCase)
    {
        ["drum and bass"] = "Drum n Bass", ["drum & bass"] = "Drum n Bass", ["dnb"] = "Drum n Bass",
        ["breaks"] = "Breakbeat",
        ["hip hop"] = "Hip Hop", ["hip-hop"] = "Hip Hop",
        ["r&b"] = "R&B", ["rnb/swing"] = "R&B", ["rnb"] = "R&B", ["contemporary r&b"] = "R&B",
        ["uk garage"] = "UK Garage",
        ["lofi"] = "Lo-Fi", ["lo-fi"] = "Lo-Fi",
        ["edm"] = "EDM", ["idm"] = "IDM", ["ebm"] = "EBM",
        ["psy-trance"] = "Psytrance", ["psytrance"] = "Psytrance",
        ["bossanova"] = "Bossa Nova",
        ["avantgarde"] = "Avant-garde",
        ["afro house"] = "Afro House", ["big room"] = "Big Room",
    };

    /// <summary>Model styles that describe texture or a non-music recording rather than a genre.</summary>
    static readonly HashSet<string> CatchAll = new(StringComparer.OrdinalIgnoreCase)
    {
        "Experimental", "Abstract", "Musique Concrète", "Sound Collage", "Noise",
    };

    static readonly HashSet<string> NonGenreParents = new(StringComparer.OrdinalIgnoreCase) { "Non-Music", "Children's" };

    /// <summary>Categories whose sounds carry no genre an audio model could hear.</summary>
    static readonly HashSet<string> EffectsCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "riser", "downlifter", "fx", "impact", "sweep", "foley",
    };

    const double MinStyleProbability = 0.15;

    public static string? Canon(string? g)
    {
        if (string.IsNullOrWhiteSpace(g)) return null;
        g = g.Trim();
        if (Alias.TryGetValue(g, out var a)) return a;
        // Names-derived genres are lower case; model styles are already Discogs-cased ("Deep House").
        return g.Any(char.IsUpper) ? g : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(g);
    }

    public static Choice? Pick(Rec r)
    {
        if (Canon(r.V("metadata", "genre_from_names") as string) is { } names)
            return new(names, null, r.C("metadata", "genre_from_names"), "names");

        if (r.V("metadata", "category") is string cat && EffectsCategories.Contains(cat)) return null;
        if (r.Raw("ml", "genre") is not { ValueKind: JsonValueKind.Array } arr) return null;

        var first = true;
        foreach (var t in arr.EnumerateArray())
        {
            if (t.ValueKind != JsonValueKind.Object) continue;
            var style = t.TryGetProperty("style", out var s) ? s.GetString() : null;
            var parent = t.TryGetProperty("genre", out var p) ? p.GetString() : null;
            var prob = t.TryGetProperty("probability", out var pr) && pr.ValueKind == JsonValueKind.Number ? pr.GetDouble() : 0;
            if (prob < MinStyleProbability) break;   // sorted by probability: nothing usable below this
            if (style is null || CatchAll.Contains(style) || (parent is not null && NonGenreParents.Contains(parent))) { first = false; continue; }
            var conf = r.C("ml", "genre");
            // A lower-ranked style is only as sure as its own probability (same scale stage 2 uses: 0.15 + p).
            if (!first) conf = Math.Min(conf ?? 1, Math.Round(0.15 + prob, 3));
            return new(Canon(style)!, parent, conf, "audio");
        }
        return null;
    }
}
