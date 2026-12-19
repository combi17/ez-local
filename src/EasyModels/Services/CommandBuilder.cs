using System.Globalization;
using EasyModels.Models;

namespace EasyModels.Services;

/// <summary>
/// Turns a preset into the engine's command line (PLAN 4.1, 4.2). One method per engine kind;
/// fields that are null are left out so the engine's default applies.
/// </summary>
public static class CommandBuilder
{
    public const string Mask = "********";

    public sealed class Options
    {
        /// <summary>llama.cpp: add --metrics (the stats panel reads /metrics).</summary>
        public bool AddMetrics { get; init; } = true;
        /// <summary>Put the real API key in the command (launch) instead of a mask (preview).</summary>
        public bool RevealSecrets { get; init; }
        /// <summary>When the proxy is on, the engine listens here instead of the preset's host and port.</summary>
        public string? HostOverride { get; init; }
        public int? PortOverride { get; init; }
        /// <summary>Reads environment variables; replaceable in tests.</summary>
        public Func<string, string?> GetEnv { get; init; } = EnvVars.Get;
        /// <summary>Strata behind the app's proxy: the engine stays on this PC, the proxy faces the network.</summary>
        public string? AccessOverride { get; init; }
    }

    public sealed record Result(string FileName, List<string> Args, List<string> Warnings)
    {
        /// <summary>The whole command on one line, for the preview box and Copy.</summary>
        public string Display => CommandLine.Join([FileName, .. Args]);
    }

    public static Result Build(Preset p, Engine? engine, Options? o = null)
    {
        o ??= new Options();
        var exe = engine?.ExePath ?? (p.Kind == EngineKind.Strata ? "strata" : "llama-server");
        var warnings = new List<string>();
        var args = p.Kind == EngineKind.Strata ? BuildStrata(p, o, warnings) : BuildLlama(p, o, warnings);
        if (engine is null) warnings.Add("No engine is set up for this preset on this PC.");
        else if (engine.Kind != p.Kind) warnings.Add($"The engine \"{engine.Name}\" is {engine.Kind.Display()}, but the form is {p.Kind.Display()}.");
        return new Result(exe, args, warnings);
    }

    static List<string> BuildLlama(Preset p, Options o, List<string> warnings)
    {
        var s = p.Llama;
        var a = new List<string>();
        if (!string.IsNullOrWhiteSpace(p.ModelPath)) a.AddRange(["-m", p.ModelPath]);
        else warnings.Add("No model file chosen.");
        Add(a, "-c", s.Context);
        switch (s.GpuMode)
        {
            case GpuMode.All: a.AddRange(["-ngl", "99"]); break;
            case GpuMode.Fit: a.AddRange(["--fit", "on"]); break;
            case GpuMode.Custom when !string.IsNullOrWhiteSpace(s.GpuLayers): a.AddRange(["-ngl", s.GpuLayers.Trim()]); break;
        }
        Add(a, "-np", s.Parallel);
        Add(a, "-fa", s.FlashAttn);
        Add(a, "-ctk", s.CacheK);
        Add(a, "-ctv", s.CacheV);
        Add(a, "-b", s.Batch);
        Add(a, "-ub", s.UBatch);
        if (s.Jinja == true) a.Add("--jinja");
        else if (s.Jinja == false) a.Add("--no-jinja");
        Add(a, "--reasoning", s.Reasoning);
        if (!string.IsNullOrWhiteSpace(s.Temp))
        {
            if (!double.TryParse(s.Temp, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                warnings.Add($"Temperature \"{s.Temp}\" is not a number.");
            a.AddRange(["--temp", s.Temp.Trim()]);
        }
        Add(a, "--host", o.HostOverride ?? s.Host);
        Add(a, "--port", o.PortOverride ?? s.Port);
        AddApiKey(a, "--api-key", s.ApiKeyEnv, o, warnings);
        if (o.AddMetrics) a.Add("--metrics");
        a.AddRange(CommandLine.Split(s.Extra ?? ""));
        return a;
    }

    static List<string> BuildStrata(Preset p, Options o, List<string> warnings)
    {
        var s = p.Strata;
        var a = new List<string> { "launch" };
        if (!string.IsNullOrWhiteSpace(p.ModelPath)) a.AddRange(["--model-path", p.ModelPath]);
        Add(a, "--model", s.Model);
        Add(a, "--family", s.Family);
        Add(a, "--custom-label", s.CustomLabel);
        if (string.IsNullOrWhiteSpace(p.ModelPath) && string.IsNullOrWhiteSpace(s.Model))
            warnings.Add("Choose a model pack or name a model.");
        Add(a, "--context", s.Context);
        Add(a, "--vision", s.Vision);
        Add(a, "--parallel", s.Parallel);
        Add(a, "--tune", s.Tune);
        Add(a, "--mtp", s.Mtp);
        Add(a, "--thinking", s.Thinking);
        Add(a, "--effort", s.Effort);
        Add(a, "--access", o.AccessOverride ?? s.Access);
        Add(a, "--port", o.PortOverride ?? s.Port);
        // Strata reads the key from the variable itself, so only the variable's name goes in the command.
        Add(a, "--api-key-env", s.ApiKeyEnv);
        if (!string.IsNullOrWhiteSpace(s.ApiKeyEnv) && string.IsNullOrEmpty(o.GetEnv(s.ApiKeyEnv.Trim())))
            warnings.Add($"The environment variable {s.ApiKeyEnv.Trim()} is not set.");
        a.AddRange(CommandLine.Split(s.Extra ?? ""));
        // Nobody can answer a prompt or see a TUI inside the app.
        a.AddRange(["--yes", "--no-tui"]);
        return a;
    }

    static void AddApiKey(List<string> a, string flag, string? envName, Options o, List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(envName)) return;
        var value = o.GetEnv(envName.Trim());
        if (string.IsNullOrEmpty(value))
        {
            warnings.Add($"The environment variable {envName.Trim()} is not set, so no API key is passed.");
            return;
        }
        a.AddRange([flag, o.RevealSecrets ? value : Mask]);
    }

    static void Add(List<string> a, string flag, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) a.AddRange([flag, value.Trim()]);
    }

    static void Add(List<string> a, string flag, int? value)
    {
        if (value is { } v) a.AddRange([flag, v.ToString(CultureInfo.InvariantCulture)]);
    }
}
