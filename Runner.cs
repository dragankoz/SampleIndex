using System.Diagnostics;

namespace SampleIndex;

/// <summary>
/// The 'run' command: decode RX2, run stage 1 in WSL (output streams to this console), optionally stage 2
/// (its own Python environment, .venv-s2), then rebuild the index.
/// </summary>
internal static class Runner
{
    public static int Run(Options o)
    {
        if (Library.EnumerateFiles(o.Root, o.Packs, [".rx2"]).Any())
        {
            Console.WriteLine("== RX2 decoding");
            RexCommand.Run(o);
        }

        var home = Capture(o.Distro, "sh", "-c", "echo $HOME").Trim();
        if (home.Length == 0) throw new InvalidOperationException($"could not start WSL distribution '{o.Distro}'");
        var analyzer = o.Analyzer.StartsWith('~') ? home + o.Analyzer[1..] : o.Analyzer;
        var root = Library.ToWsl(o.Root);
        int failures = 0;

        Console.WriteLine("== analysis, stage 1 (WSL)");
        var stage1 = new List<List<string>>();
        if (o.Packs.Count > 0)
            foreach (var p in o.Packs)
                stage1.Add(["pack", $"{root}/{p}", "--root", root, "--workers", o.Workers.ToString()]);
        else
            stage1.Add(["library", "--root", root, "--workers", o.Workers.ToString(), .. o.Redo ? new[] { "--redo" } : []]);
        foreach (var c in stage1)
            failures += Wsl(o.Distro, analyzer, [analyzer + "/.venv/bin/sa", .. c]);

        if (o.Stage2)
        {
            Console.WriteLine("== analysis, stage 2 (WSL)");
            List<string> c = [analyzer + "/.venv-s2/bin/python", "-m", "sa.ml.stage2", "--root", root];
            if (o.Redo) c.Add("--redo");
            if (o.Packs.Count > 0) { c.Add("--only"); c.AddRange(o.Packs); }
            failures += Wsl(o.Distro, analyzer, c);
        }

        Console.WriteLine("== index");
        int rc = Indexer.Run(o);
        return failures > 0 ? 2 : rc;
    }

    static int Wsl(string distro, string cwd, List<string> cmd)
    {
        var psi = new ProcessStartInfo("wsl.exe") { UseShellExecute = false };
        foreach (var a in new[] { "-d", distro, "--cd", cwd, "-e", "env", "PYTHONUNBUFFERED=1", "HF_HUB_DISABLE_TELEMETRY=1", "TF_CPP_MIN_LOG_LEVEL=3" })
            psi.ArgumentList.Add(a);
        foreach (var a in cmd) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        if (p.ExitCode == 0) return 0;
        Console.Error.WriteLine($"analyzer exited with code {p.ExitCode}: {string.Join(' ', cmd)}");
        return 1;
    }

    static string Capture(string distro, params string[] cmd)
    {
        var psi = new ProcessStartInfo("wsl.exe") { UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var a in new[] { "-d", distro, "-e" }.Concat(cmd)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var s = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0 ? s : "";
    }
}
