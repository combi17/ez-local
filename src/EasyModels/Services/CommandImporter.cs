using System.Globalization;
using EasyModels.Models;

namespace EasyModels.Services;

/// <summary>
/// "Import from command" (PLAN 4.3): turns a pasted llama-server or strata launch command into a preset.
/// Known flags go into fields; anything else goes into Extra arguments unchanged.
/// </summary>
public static class CommandImporter
{
    public sealed record Result(Preset Preset, Engine? Engine, List<string> Notes);

    public sealed class ImportException(string message) : Exception(message);

    public static Result Import(string command, IReadOnlyList<Engine> engines)
    {
        var tokens = CommandLine.Split(command);
        if (tokens.Count == 0) throw new ImportException("The command is empty.");

        var exe = tokens[0];
        var exeName = Path.GetFileNameWithoutExtension(exe.Replace('/', '\\')).ToLowerInvariant();
        var notes = new List<string>();
        Preset preset;
        if (exeName == "strata")
        {
            var rest = tokens.Skip(1).ToList();
            if (rest.Count == 0 || rest[0] != "launch")
                throw new ImportException("Only \"strata launch ...\" commands can be imported.");
            preset = ParseStrata(rest.Skip(1).ToList(), notes);
        }
        else if (exeName.Contains("llama") || exeName.Contains("server"))
        {
            preset = ParseLlama(tokens.Skip(1).ToList(), notes);
        }
        else
        {
            throw new ImportException($"\"{tokens[0]}\" is not llama-server or strata. Paste a command that starts with one of them.");
        }

        var engine = PickEngine(exe, preset.Kind, engines, notes);
        preset.EngineId = engine?.Id ?? "";
        preset.Name = SuggestName(preset);
        return new Result(preset, engine, notes);
    }

    // ---------------------------------------------------------------- llama.cpp

    static Preset ParseLlama(List<string> t, List<string> notes)
    {
        var p = new Preset { Kind = EngineKind.LlamaCpp };
        var s = p.Llama;
        var extra = new List<string>();
        for (int i = 0; i < t.Count; i++)
        {
            var f = t[i];
            string? Next() => i + 1 < t.Count ? t[++i] : null;
            string? NextIfOneOf(params string[] allowed) =>
                i + 1 < t.Count && allowed.Contains(t[i + 1], StringComparer.OrdinalIgnoreCase) ? t[++i] : null;

            switch (f)
            {
                case "-m": case "--model": p.ModelPath = Next() ?? ""; break;
                case "-c": case "--ctx-size": s.Context = Int(Next(), f, extra); break;
                case "-ngl": case "--gpu-layers": case "--n-gpu-layers":
                    var n = Next();
                    if (n == "99") s.GpuMode = GpuMode.All;
                    else { s.GpuMode = GpuMode.Custom; s.GpuLayers = n; }
                    break;
                case "-fit": case "--fit":
                    var fit = NextIfOneOf("on", "off") ?? "on";
                    if (fit == "on" && s.GpuMode == GpuMode.Default) s.GpuMode = GpuMode.Fit;
                    else extra.AddRange([f, fit]);
                    break;
                case "-fa": case "--flash-attn": s.FlashAttn = NextIfOneOf("on", "off", "auto") ?? "on"; break;
                case "-ctk": case "--cache-type-k": s.CacheK = Next(); break;
                case "-ctv": case "--cache-type-v": s.CacheV = Next(); break;
                case "-b": case "--batch-size": s.Batch = Int(Next(), f, extra); break;
                case "-ub": case "--ubatch-size": s.UBatch = Int(Next(), f, extra); break;
                case "-np": case "--parallel": s.Parallel = Int(Next(), f, extra); break;
                case "--jinja": s.Jinja = true; break;
                case "--no-jinja": s.Jinja = false; break;
                case "-rea": case "--reasoning": s.Reasoning = NextIfOneOf("on", "off", "auto") ?? "on"; break;
                case "--temp": case "--temperature": s.Temp = Next(); break;
                case "--host": s.Host = Next(); break;
                case "--port": s.Port = Int(Next(), f, extra); break;
                case "--metrics": break; // the app always adds it
                case "--api-key":
                    Next();
                    notes.Add("The API key in the command was not saved. Put it in an environment variable and name that variable in the form.");
                    break;
                default:
                    extra.Add(f);
                    // An unknown flag takes the next token as its value unless that token is another flag.
                    if (f.StartsWith('-') && i + 1 < t.Count && !IsFlag(t[i + 1])) extra.Add(t[++i]);
                    break;
            }
        }
        s.Extra = CommandLine.Join(extra);
        if (extra.Count > 0) notes.Add("Kept as extra arguments: " + s.Extra);
        return p;
    }

    // ---------------------------------------------------------------- strata

    /// <summary>strata launch flags that take no value (from strata launch --help, 0.2.30).</summary>
    static readonly HashSet<string> StrataSwitches =
    [
        "--resident-experts", "--no-resident-experts", "--move-data", "--turbo-ssd", "--tune-allow-small", "--turbo",
        "--turbo-max", "--fast-kernels", "--deterministic", "--new-key", "--no-api-key", "--retune", "--restart",
        "--no-tui", "--open", "--yes", "--plan", "--list-presets", "--status", "--stop", "--show-key",
    ];

    static Preset ParseStrata(List<string> t, List<string> notes)
    {
        var p = new Preset { Kind = EngineKind.Strata };
        var s = p.Strata;
        var extra = new List<string>();
        for (int i = 0; i < t.Count; i++)
        {
            var f = t[i];
            string? Next() => i + 1 < t.Count ? t[++i] : null;
            switch (f)
            {
                case "--model-path": p.ModelPath = Next() ?? ""; break;
                case "--model": s.Model = Next(); break;
                case "--family": s.Family = Next(); break;
                case "--custom-label": s.CustomLabel = Next(); break;
                case "--context": s.Context = Next(); break;
                case "--vision": s.Vision = Next(); break;
                case "--parallel": s.Parallel = Int(Next(), f, extra); break;
                case "--tune": s.Tune = Next(); break;
                case "--mtp": s.Mtp = Next(); break;
                case "--thinking": s.Thinking = Next(); break;
                case "--effort": s.Effort = Next(); break;
                case "--access": s.Access = Next(); break;
                case "--port": s.Port = Int(Next(), f, extra); break;
                case "--api-key-env": s.ApiKeyEnv = Next(); break;
                case "--yes": case "--no-tui": break; // the app always adds them
                case "--api-key":
                    Next();
                    notes.Add("The API key in the command was not saved. Use \"API key variable\" instead.");
                    break;
                default:
                    extra.Add(f);
                    if (f.StartsWith("--") && !StrataSwitches.Contains(f) && i + 1 < t.Count && !IsFlag(t[i + 1]))
                        extra.Add(t[++i]);
                    break;
            }
        }
        s.Extra = CommandLine.Join(extra);
        if (extra.Count > 0) notes.Add("Kept as extra arguments: " + s.Extra);
        return p;
    }

    // ---------------------------------------------------------------- helpers

    static bool IsFlag(string s) => s.StartsWith('-') && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    static int? Int(string? v, string flag, List<string> extra)
    {
        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return n;
        // Not a number: keep it as typed so nothing is lost.
        extra.Add(flag);
        if (v is not null) extra.Add(v);
        return null;
    }

    /// <summary>The engine with the same path; else for a bare name the C:\llama build or the first of that kind.</summary>
    static Engine? PickEngine(string exe, EngineKind kind, IReadOnlyList<Engine> engines, List<string> notes)
    {
        var ofKind = engines.Where(e => e.Kind == kind).ToList();
        var hasPath = exe.Contains('\\') || exe.Contains('/');
        if (hasPath)
        {
            var full = Normalize(exe);
            var same = ofKind.FirstOrDefault(e => Normalize(e.ExePath) == full);
            if (same is not null) return same;
        }
        var pick = ofKind.FirstOrDefault(e => Normalize(e.ExePath) == Normalize(@"C:\llama\llama-server.exe")) ?? ofKind.FirstOrDefault();
        if (pick is null)
            notes.Add($"No {kind.Display()} engine is set up on this PC. Add one in Settings, then pick it here.");
        else if (hasPath)
            notes.Add($"No engine in Settings has the path {exe}. Using \"{pick.Name}\".");
        return pick;
    }

    static string Normalize(string path)
    {
        try { return Path.GetFullPath(path.Replace('/', '\\')).ToLowerInvariant(); }
        catch (Exception) { return path.ToLowerInvariant(); }
    }

    /// <summary>Model file name without extension, or the Strata label / model name.</summary>
    static string SuggestName(Preset p)
    {
        if (p.Kind == EngineKind.Strata && !string.IsNullOrWhiteSpace(p.Strata.CustomLabel)) return p.Strata.CustomLabel!;
        if (!string.IsNullOrWhiteSpace(p.ModelPath))
            return Path.GetFileNameWithoutExtension(p.ModelPath.Replace('/', '\\'));
        return p.Kind == EngineKind.Strata ? "Strata " + (p.Strata.Model ?? "model") : "New preset";
    }
}
