using System.Text.Encodings.Web;
using System.Text.Json;

namespace SampleIndex;

internal static class Program
{
    const string Usage = """
        SampleIndex - sample library tools

        Usage:
          SampleIndex rex   [--root J:\Wav] [--pack NAME]... [--force]
              Decode RX2 files with the REX library into <root>\_analysis\rex\ (needed before analysis).
          SampleIndex run   [--root J:\Wav] [--pack NAME]... [--stage2] [--redo] [--workers N]
              Decode RX2, run the WSL analyzer on every pack (or the named ones), then build the index.
          SampleIndex index [--root J:\Wav] [--db PATH]
              Build the SQLite index (default <root>\samples.db) from every pack's metadata.json.
          SampleIndex serve [--root J:\Wav] [--db PATH] [--selftest]
              MCP server (stdio) for searching the index. --selftest checks the CLAP text model and exits.

        Options:
          --distro NAME     WSL distribution (default Ubuntu-26.04)
          --analyzer PATH   analyzer folder inside WSL (default ~/sample-analyzer)
          --rex-dll PATH    REX Shared Library (default: Propellerhead common files)
        """;

    static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 1 : 0;
        }
        try
        {
            var o = Options.Parse(args.Skip(1).ToArray());
            return args[0].ToLowerInvariant() switch
            {
                "rex" => RexCommand.Run(o),
                "index" => Indexer.Run(o),
                "run" => Runner.Run(o),
                "serve" => o.SelfTest ? Serve.Server.SelfTest() : Serve.Server.Run(o),
                _ => Fail($"unknown command '{args[0]}'\n\n{Usage}"),
            };
        }
        catch (Exception e)
        {
            return Fail(e.Message);
        }
    }

    static int Fail(string msg)
    {
        Console.Error.WriteLine("error: " + msg);
        return 1;
    }
}

internal sealed class Options
{
    public string Root = @"J:\Wav";
    public string? Db;
    public List<string> Packs = [];
    public bool Force, Stage2, Redo, SelfTest;
    public int Workers = 16;
    public string Distro = "Ubuntu-26.04";
    public string Analyzer = "~/sample-analyzer";
    public string RexDll = RexLib.DefaultDll;

    public string DbPath => Db ?? Path.Combine(Root, "samples.db");

    public static Options Parse(string[] a)
    {
        var o = new Options();
        for (int i = 0; i < a.Length; i++)
        {
            string Next() => i + 1 < a.Length ? a[++i] : throw new ArgumentException($"{a[i]} needs a value");
            switch (a[i])
            {
                case "--root": o.Root = Path.GetFullPath(Next()); break;
                case "--db": o.Db = Path.GetFullPath(Next()); break;
                case "--pack": o.Packs.Add(Next().TrimEnd('\\', '/')); break;
                case "--force": o.Force = true; break;
                case "--stage2": o.Stage2 = true; break;
                case "--redo": o.Redo = true; break;
                case "--selftest": o.SelfTest = true; break;
                case "--workers": o.Workers = int.Parse(Next()); break;
                case "--distro": o.Distro = Next(); break;
                case "--analyzer": o.Analyzer = Next(); break;
                case "--rex-dll": o.RexDll = Next(); break;
                default: throw new ArgumentException($"unknown option '{a[i]}'");
            }
        }
        if (!Directory.Exists(o.Root)) throw new DirectoryNotFoundException($"library root not found: {o.Root}");
        foreach (var p in o.Packs)
            if (!Directory.Exists(Path.Combine(o.Root, Path.GetFileName(p))))
                throw new DirectoryNotFoundException($"pack not found: {p}");
        o.Packs = o.Packs.Select(Path.GetFileName).ToList()!;
        return o;
    }
}

internal static class Library
{
    public const string AnalysisDir = "_analysis";

    public static IEnumerable<string> PackDirs(string root, IReadOnlyCollection<string>? only = null) =>
        Directory.EnumerateDirectories(root)
            .Where(d => !Path.GetFileName(d).Equals(AnalysisDir, StringComparison.OrdinalIgnoreCase)
                        && !Path.GetFileName(d).StartsWith('.')
                        && (only is null || only.Count == 0 || only.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)))
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase);

    /// <summary>Files with the given extensions in the selected packs; skips unreadable folders instead of failing.</summary>
    public static IEnumerable<string> EnumerateFiles(string root, IReadOnlyCollection<string>? packs, string[] exts)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };
        foreach (var pack in PackDirs(root, packs))
            foreach (var f in Directory.EnumerateFiles(pack, "*", opts))
                if (exts.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase) && !Path.GetFileName(f).StartsWith("._"))
                    yield return f;
    }

    /// <summary>J:\Wav\x -> /mnt/j/Wav/x</summary>
    public static string ToWsl(string winPath)
    {
        var full = Path.GetFullPath(winPath);
        if (full.Length < 2 || full[1] != ':') throw new ArgumentException($"not a drive path: {winPath}");
        return "/mnt/" + char.ToLowerInvariant(full[0]) + full[2..].Replace('\\', '/');
    }
}

internal static class Json
{
    public static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
