using System.Text.Json.Serialization;

namespace EasyModels.Models;

[JsonConverter(typeof(JsonStringEnumConverter<EngineKind>))]
public enum EngineKind { LlamaCpp, Strata }

/// <summary>
/// An engine on this PC: a kind, an executable and a name (PLAN section 2).
/// Presets point at engines by <see cref="Id"/>, so a preset never stores another PC's paths.
/// </summary>
public sealed class Engine
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public EngineKind Kind { get; set; }
    public string Name { get; set; } = "";
    public string ExePath { get; set; } = "";
}

/// <summary>Contents of %LOCALAPPDATA%\EZLocal\settings.json. Local to this PC.</summary>
public sealed class AppSettings
{
    public const string DefaultModelsFolder = @"C:\llama\models";
    public const string DefaultFixedHost = "127.0.0.1";
    public const int DefaultFixedPort = 8080;

    public List<Engine> Engines { get; set; } = [];
    public string? DefaultEngineId { get; set; }
    public string ModelsFolder { get; set; } = DefaultModelsFolder;
    public bool ProxyEnabled { get; set; } = true;
    /// <summary>Step 13: keep the proxy listening on one fixed address and forward to whichever preset runs.</summary>
    public bool FixedAddressEnabled { get; set; } = true;
    public string FixedHost { get; set; } = DefaultFixedHost;
    public int FixedPort { get; set; } = DefaultFixedPort;
    /// <summary>Step 13: auto-start or switch to a matching preset when a request names "model".</summary>
    public bool AutoStartModel { get; set; } = true;
    /// <summary>Step 13: unload the running model after this many idle minutes (0 = off).</summary>
    public int IdleUnloadMinutes { get; set; }
    /// <summary>Step 15: show an icon in the Windows notification area.</summary>
    public bool TrayIconEnabled { get; set; } = true;
    /// <summary>Step 15: closing the window hides to the tray instead of quitting.</summary>
    public bool MinimizeToTrayOnClose { get; set; }
    public bool SetupCompleted { get; set; }
}

public static class EngineKindText
{
    public static string Display(this EngineKind k) => k switch
    {
        EngineKind.LlamaCpp => "llama.cpp",
        EngineKind.Strata => "strata",
        _ => k.ToString(),
    };
}
