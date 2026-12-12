using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace SampleIndex.Serve;

/// <summary>The 'serve' command: an MCP server (stdio) over samples.db.</summary>
internal static class Server
{
    const string Instructions = """
        Search a local sample library (~137k WAV/AIFF/RX2/MP3 samples in 250 packs) analysed for type,
        category, role, genre, tempo, key, root note, loudness, timbre, lyrics and transcribed MIDI.

        - search_samples: filters plus optional words from file/folder names, tags, genres and lyrics.
        - describe_sound: find sounds matching a description ("dusty vinyl Rhodes chord", "metallic reese bass").
        - similar_samples: sounds like a given sample (clap = overall sound, effnet = style, mert = musical content).
        - get_sample: everything known about one sample, including review flags and duplicates.
        - library_overview, list_packs: what is in the library and which values the filters accept.
        - run_sql: read-only SQL on the index for anything the other tools don't cover.

        'file' values are Windows paths, ready to load in a DAW (e.g. Ableton's live_sample_import).
        'midi.notes' / 'midi.drums' are MIDI files transcribed from the audio. Note names use MIDI 60 = C4
        (Ableton calls it C3). Keys use sharps. Every analysed value has a confidence; low-confidence values
        may be wrong. drum_pattern_16ths: 'x' = hit on that 16th in at least half the bars.
        """;

    public static string ModelsDir => Path.Combine(AppContext.BaseDirectory, "models");

    public static int Run(Options o)
    {
        var store = new Store(o.DbPath, o.Root, ModelsDir);
        var builder = Host.CreateEmptyApplicationBuilder(settings: null);
        // stdout carries the protocol: all logging goes to stderr.
        builder.Logging.AddConsole(c => c.LogToStandardErrorThreshold = LogLevel.Trace).SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddSingleton(store);
        builder.Services
            .AddMcpServer(s =>
            {
                s.ServerInfo = new Implementation { Name = "sample-library", Version = typeof(Server).Assembly.GetName().Version?.ToString(3) ?? "1.0.0" };
                s.ServerInstructions = Instructions;
            })
            .WithStdioServerTransport()
            .WithTools<SampleTools>();
        builder.Build().Run();
        return 0;
    }

    /// <summary>'serve --selftest': check the C# tokenizer and CLAP runner against Python's export-time cases.</summary>
    public static int SelfTest()
    {
        var dir = Path.Combine(ModelsDir, "clap-text");
        using var clap = new ClapText(dir);
        var (bad, report) = clap.SelfTest(Path.Combine(dir, "tokenizer_cases.json"));
        Console.WriteLine(report);
        Console.WriteLine(bad == 0 ? "selftest passed" : $"selftest FAILED: {bad} case(s)");
        return bad == 0 ? 0 : 1;
    }
}
