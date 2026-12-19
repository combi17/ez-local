using System.Text.Json.Serialization;

namespace EasyModels.Models;

[JsonConverter(typeof(JsonStringEnumConverter<GpuMode>))]
public enum GpuMode
{
    /// <summary>Leave GPU offload to the engine's default (no flag).</summary>
    Default,
    /// <summary>-ngl 99</summary>
    All,
    /// <summary>--fit on</summary>
    Fit,
    /// <summary>-ngl N (or auto / all)</summary>
    Custom,
}

/// <summary>
/// A model plus an engine plus that engine kind's settings, with a name (PLAN section 4).
/// Null fields are left out of the command, so the engine's default applies.
/// </summary>
public sealed class Preset
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string EngineId { get; set; } = "";
    public EngineKind Kind { get; set; }
    public string ModelPath { get; set; } = "";
    public LlamaSettings Llama { get; set; } = new();
    public StrataSettings Strata { get; set; } = new();
    public DateTime Created { get; set; } = DateTime.UtcNow;
    public DateTime Updated { get; set; } = DateTime.UtcNow;
    /// <summary>Pinned for quick launch in the tray icon menu (PLAN step 15).</summary>
    public bool IsFavorite { get; set; }

    public Preset Clone()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(this);
        return System.Text.Json.JsonSerializer.Deserialize<Preset>(json)!;
    }

    /// <summary>The context size in tokens, when the preset sets one.</summary>
    public int? ContextTokens => Kind == EngineKind.LlamaCpp ? Llama.Context : StrataSettings.ParseContext(Strata.Context);
}

/// <summary>llama-server flags (PLAN 4.1), checked against build 13171's --help.</summary>
public sealed class LlamaSettings
{
    public int? Context { get; set; }
    public GpuMode GpuMode { get; set; }
    /// <summary>For <see cref="GpuMode.Custom"/>: a number, "auto" or "all".</summary>
    public string? GpuLayers { get; set; }
    /// <summary>on / off / auto</summary>
    public string? FlashAttn { get; set; }
    public string? CacheK { get; set; }
    public string? CacheV { get; set; }
    public int? Batch { get; set; }
    public int? UBatch { get; set; }
    public int? Parallel { get; set; }
    /// <summary>true: --jinja, false: --no-jinja, null: default (enabled in current builds).</summary>
    public bool? Jinja { get; set; }
    /// <summary>on / off / auto</summary>
    public string? Reasoning { get; set; }
    /// <summary>Kept as typed ("0", "0.7") so the command matches what the owner wrote.</summary>
    public string? Temp { get; set; }
    public string? Host { get; set; }
    public int? Port { get; set; }
    /// <summary>Name of an environment variable whose value becomes --api-key at launch. Never the key itself.</summary>
    public string? ApiKeyEnv { get; set; }
    public string Extra { get; set; } = "";
}

/// <summary>strata launch flags (PLAN 4.2), checked against Strata 0.2.30's --help.</summary>
public sealed class StrataSettings
{
    public string? Model { get; set; }
    public string? Family { get; set; }
    public string? CustomLabel { get; set; }
    /// <summary>32k, 64k, 128k, 256k or a number of tokens.</summary>
    public string? Context { get; set; }
    /// <summary>off / on / gpu / cpu</summary>
    public string? Vision { get; set; }
    public int? Parallel { get; set; }
    /// <summary>quick / thorough / skip</summary>
    public string? Tune { get; set; }
    /// <summary>on / off / auto</summary>
    public string? Mtp { get; set; }
    /// <summary>on / off (Ling; for Qwen4 it means --effort high / off)</summary>
    public string? Thinking { get; set; }
    /// <summary>off / low / high / xhigh (Qwen4 only)</summary>
    public string? Effort { get; set; }
    /// <summary>local / lan / address / cloudflare / tailscale</summary>
    public string? Access { get; set; }
    public int? Port { get; set; }
    public string? ApiKeyEnv { get; set; }
    public string Extra { get; set; } = "";

    /// <summary>"32k" gives 32768, "65536" gives 65536, anything else null.</summary>
    public static int? ParseContext(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim().ToLowerInvariant();
        if (s.EndsWith('k') && int.TryParse(s[..^1], out var k)) return k * 1024;
        return int.TryParse(s, out var n) ? n : null;
    }
}
