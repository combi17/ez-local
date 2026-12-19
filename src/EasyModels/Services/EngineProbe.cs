using System.Diagnostics;
using System.Text.RegularExpressions;
using EasyModels.Models;

namespace EasyModels.Services;

/// <summary>Finds engines on this PC and runs an engine's --version to check that it starts.</summary>
public static class EngineProbe
{
    public static string DefaultStrataPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        @"Strata\terminal\current\bin\strata.cmd");

    /// <summary>llama-server.exe in C:\llama* folders, and Strata's launcher if installed.</summary>
    public static List<Engine> Detect()
    {
        var found = new List<Engine>();
        try
        {
            foreach (var dir in Directory.GetDirectories(@"C:\", "llama*").Order())
            {
                var exe = Path.Combine(dir, "llama-server.exe");
                if (File.Exists(exe))
                    found.Add(new Engine { Kind = EngineKind.LlamaCpp, Name = SuggestName(EngineKind.LlamaCpp, exe), ExePath = exe });
            }
        }
        catch (Exception) { /* no access to C:\ is fine: nothing found */ }

        if (File.Exists(DefaultStrataPath))
            found.Add(new Engine { Kind = EngineKind.Strata, Name = "Strata", ExePath = DefaultStrataPath });
        return found;
    }

    /// <summary>
    /// A readable name from the engine's folder: C:\llama gives "llama.cpp", C:\llama-b9992 gives "llama.cpp b9992",
    /// C:\llama-staging-b13171 gives "llama.cpp staging b13171". Other folders keep their own name.
    /// </summary>
    public static string SuggestName(EngineKind kind, string exePath)
    {
        if (kind == EngineKind.Strata) return "Strata";
        var folder = Path.GetFileName(Path.GetDirectoryName(exePath) ?? "") ?? "";
        var isLlama = folder.StartsWith("llama", StringComparison.OrdinalIgnoreCase);
        var rest = isLlama ? folder[5..] : folder;
        if (rest.StartsWith(".cpp", StringComparison.OrdinalIgnoreCase)) rest = rest[4..];
        rest = string.Join(' ', rest.Split(['-', '_', ' '], StringSplitOptions.RemoveEmptyEntries));
        if (rest.Length == 0) return "llama.cpp";
        return isLlama ? "llama.cpp " + rest : rest;
    }

    /// <summary>Builds a start info for an engine executable. .cmd/.bat files run through cmd.exe.</summary>
    public static ProcessStartInfo StartInfo(string exePath, IEnumerable<string> args)
    {
        var ext = Path.GetExtension(exePath).ToLowerInvariant();
        ProcessStartInfo psi;
        if (ext is ".cmd" or ".bat")
        {
            psi = new ProcessStartInfo("cmd.exe");
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(exePath);
        }
        else
        {
            psi = new ProcessStartInfo(exePath);
        }
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.WorkingDirectory = Path.GetDirectoryName(exePath) ?? "";
        return psi;
    }

    public sealed record TestResult(bool Ok, string Message);

    /// <summary>Runs "--version" and returns its first useful line. Gives up after 20 seconds.</summary>
    public static async Task<TestResult> TestAsync(Engine e, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(e.ExePath)) return new(false, "No executable set.");
        if (!File.Exists(e.ExePath)) return new(false, "File not found: " + e.ExePath);

        try
        {
            using var p = Process.Start(StartInfo(e.ExePath, ["--version"]))!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var outTask = p.StandardOutput.ReadToEndAsync(timeout.Token);
            var errTask = p.StandardError.ReadToEndAsync(timeout.Token);
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch (Exception) { }
                return new(false, "No answer to --version after 20 s.");
            }
            var text = (await outTask) + "\n" + (await errTask);
            var line = PickVersionLine(text);
            return p.ExitCode == 0
                ? new(true, line ?? "Started and exited cleanly.")
                : new(false, $"Exit code {p.ExitCode}" + (line is null ? "" : ": " + line));
        }
        catch (Exception ex)
        {
            return new(false, ex.Message);
        }
    }

    /// <summary>The line that names a version (llama.cpp prints GPU lines first), else the first non-empty line.</summary>
    public static string? PickVersionLine(string text)
    {
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        return lines.FirstOrDefault(l => l.StartsWith("version", StringComparison.OrdinalIgnoreCase)
                                         || Regex.IsMatch(l, @"^[A-Za-z][\w.-]* \d+\.\d+"))
               ?? lines.FirstOrDefault();
    }
}
