using System.Text.Json;
using System.Text.Json.Serialization;

namespace EasyModels.Services;

/// <summary>One line of history.jsonl (PLAN 6.6). Kept on this PC only.</summary>
public sealed class HistoryEntry
{
    /// <summary>"request" for a finished request, "launch" when a preset was started.</summary>
    [JsonPropertyName("event")] public string Event { get; set; } = "request";
    [JsonPropertyName("preset")] public string PresetId { get; set; } = "";
    [JsonPropertyName("model")] public string ModelFile { get; set; } = "";
    [JsonPropertyName("time")] public DateTime Time { get; set; }
    [JsonPropertyName("prompt_tokens")] public int? PromptTokens { get; set; }
    [JsonPropertyName("gen_tokens")] public int? GenTokens { get; set; }
    [JsonPropertyName("gen_tps")] public double? GenPerSecond { get; set; }
    [JsonPropertyName("approx")] public bool Approximate { get; set; }
}

/// <summary>
/// Appends to history.jsonl and answers "average tokens/s" and "last run" for the Models screen.
/// Average = mean generation speed over a preset's last 200 requests with at least 32 generated tokens (PLAN 6.6).
/// </summary>
public sealed class HistoryStore
{
    public const int AverageOver = 200;
    public const int MinTokens = 32;

    static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    readonly string _path;
    readonly object _lock = new();
    readonly Dictionary<string, List<double>> _speeds = [];
    readonly Dictionary<string, DateTime> _lastRun = [];

    public HistoryStore(string? path = null)
    {
        _path = path ?? AppPaths.File("history.jsonl");
        Load();
    }

    public string FilePath => _path;

    /// <summary>Raised after an entry is added, so the Models screen can refresh its numbers.</summary>
    public event Action<string>? Changed;

    void Load()
    {
        if (!File.Exists(_path)) return;
        foreach (var line in File.ReadLines(_path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                if (JsonSerializer.Deserialize<HistoryEntry>(line, Json) is { } e) Index(e);
            }
            catch (JsonException) { /* a damaged line is skipped, the rest still counts */ }
        }
    }

    void Index(HistoryEntry e)
    {
        if (string.IsNullOrEmpty(e.PresetId)) return;
        if (!_lastRun.TryGetValue(e.PresetId, out var t) || e.Time > t) _lastRun[e.PresetId] = e.Time;
        if (e.Event != "request" || e.GenTokens is not >= MinTokens || e.GenPerSecond is not { } tps || tps <= 0) return;
        if (!_speeds.TryGetValue(e.PresetId, out var list)) _speeds[e.PresetId] = list = [];
        list.Add(tps);
        if (list.Count > AverageOver) list.RemoveRange(0, list.Count - AverageOver);
    }

    public void Add(HistoryEntry e)
    {
        lock (_lock)
        {
            Index(e);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.AppendAllText(_path, JsonSerializer.Serialize(e, Json) + "\n");
            }
            catch (IOException) { /* history is a nice-to-have: never stop a run over it */ }
        }
        Changed?.Invoke(e.PresetId);
    }

    /// <summary>Mean generation speed, or null ("n/a") when the preset has no long enough requests yet.</summary>
    public double? Average(string presetId)
    {
        lock (_lock)
            return _speeds.TryGetValue(presetId, out var l) && l.Count > 0 ? l.Average() : null;
    }

    public DateTime? LastRun(string presetId)
    {
        lock (_lock) return _lastRun.TryGetValue(presetId, out var t) ? t : null;
    }

    /// <summary>"just now", "5 minutes ago", "2 days ago".</summary>
    public static string Ago(DateTime t, DateTime now)
    {
        var d = now - t;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return Plural((int)d.TotalMinutes, "minute");
        if (d.TotalDays < 1) return Plural((int)d.TotalHours, "hour");
        if (d.TotalDays < 60) return Plural((int)d.TotalDays, "day");
        return t.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
    }

    static string Plural(int n, string unit) => $"{n} {unit}{(n == 1 ? "" : "s")} ago";
}
