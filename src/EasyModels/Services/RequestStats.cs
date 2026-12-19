using System.Text;
using System.Text.Json;

namespace EasyModels.Services;

/// <summary>One request seen by the proxy or reported in the engine's log (PLAN 6.2).</summary>
public sealed class RequestRecord
{
    public DateTime Time { get; init; } = DateTime.Now;
    public string Method { get; init; } = "POST";
    public string Path { get; init; } = "";
    public string Client { get; init; } = "";
    public bool Stream { get; set; }
    public int? PromptTokens { get; set; }
    public int? GeneratedTokens { get; set; }
    public double? PromptPerSecond { get; set; }
    public double? GenPerSecond { get; set; }
    /// <summary>True when the speeds were worked out by the app from chunk times, not reported by the engine.</summary>
    public bool Approximate { get; set; }
    public double? TimeToFirstTokenMs { get; set; }
    public double? TotalMs { get; set; }
    public int? Status { get; set; }
    public bool InProgress { get; set; } = true;
    /// <summary>"proxy" or "log": where the numbers came from.</summary>
    public string Source { get; init; } = "proxy";
}

/// <summary>
/// Reads an OpenAI-style response as it passes through and fills in a <see cref="RequestRecord"/>.
/// llama.cpp's "timings" object is used when present; otherwise "usage" and the chunk times.
/// </summary>
public sealed class ResponseStats
{
    /// <summary>Paths whose requests are listed (PLAN 6.2); other paths are forwarded but not listed.</summary>
    public static bool IsTracked(string path) =>
        path.StartsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/v1/completions", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/completion", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/completions", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/chat/completions", StringComparison.OrdinalIgnoreCase);

    const int MaxBodyBytes = 64 * 1024 * 1024;

    readonly RequestRecord _r;
    readonly DateTime _start;
    readonly Func<DateTime> _now;
    readonly StringBuilder _pending = new();      // streaming: text after the last full line
    readonly MemoryStream _body = new();          // not streaming: the whole body
    readonly Decoder _utf8 = Encoding.UTF8.GetDecoder();
    DateTime? _firstToken, _lastToken;
    int _contentChunks;
    JsonElement? _timings, _usage;

    public ResponseStats(RequestRecord record, DateTime start, Func<DateTime>? now = null)
    {
        _r = record;
        _start = start;
        _now = now ?? (() => DateTime.Now);
    }

    /// <summary>Reads "stream": true from the request body.</summary>
    public static bool RequestWantsStream(ReadOnlySpan<byte> body)
    {
        try
        {
            var reader = new Utf8JsonReader(body);
            if (!JsonDocument.TryParseValue(ref reader, out var doc)) return false;
            using (doc)
                return doc.RootElement.ValueKind == JsonValueKind.Object
                       && doc.RootElement.TryGetProperty("stream", out var s) && s.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Reads the "model" string from a JSON request body, or null if absent.</summary>
    public static string? RequestModelName(ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty) return null;
        try
        {
            var reader = new Utf8JsonReader(body);
            if (!JsonDocument.TryParseValue(ref reader, out var doc)) return null;
            using (doc)
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("model", out var m)
                    && m.ValueKind == JsonValueKind.String)
                {
                    var s = m.GetString()?.Trim();
                    return string.IsNullOrEmpty(s) ? null : s;
                }
            }
        }
        catch (JsonException) { }
        return null;
    }

    /// <summary>Called with each chunk of the response body, in order, as it is forwarded.</summary>
    public void OnChunk(ReadOnlySpan<byte> chunk, bool isEventStream)
    {
        if (!isEventStream)
        {
            if (_body.Length + chunk.Length <= MaxBodyBytes) _body.Write(chunk);
            _firstToken ??= _now();
            return;
        }
        var chars = new char[_utf8.GetCharCount(chunk, flush: false)];
        _utf8.GetChars(chunk, chars, flush: false);
        _pending.Append(chars);
        int nl;
        while ((nl = IndexOf(_pending, '\n')) >= 0)
        {
            var line = _pending.ToString(0, nl).TrimEnd('\r');
            _pending.Remove(0, nl + 1);
            OnSseLine(line);
        }
    }

    static int IndexOf(StringBuilder sb, char c)
    {
        for (int i = 0; i < sb.Length; i++) if (sb[i] == c) return i;
        return -1;
    }

    void OnSseLine(string line)
    {
        if (!line.StartsWith("data:", StringComparison.Ordinal)) return;
        var data = line[5..].Trim();
        if (data.Length == 0 || data == "[DONE]") return;
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (HasContent(root))
            {
                var t = _now();
                _firstToken ??= t;
                _lastToken = t;
                _contentChunks++;
            }
            if (root.TryGetProperty("timings", out var tm) && tm.ValueKind == JsonValueKind.Object) _timings = tm.Clone();
            if (root.TryGetProperty("usage", out var us) && us.ValueKind == JsonValueKind.Object) _usage = us.Clone();
        }
        catch (JsonException) { /* not JSON: ignore the line */ }
    }

    /// <summary>A chunk that carries generated text (content, reasoning or a /completion "content").</summary>
    static bool HasContent(JsonElement root)
    {
        if (root.TryGetProperty("choices", out var ch) && ch.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in ch.EnumerateArray())
            {
                if (c.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.Object)
                {
                    if (NonEmpty(d, "content") || NonEmpty(d, "reasoning_content") || NonEmpty(d, "reasoning")) return true;
                    if (d.TryGetProperty("tool_calls", out var tc) && tc.ValueKind == JsonValueKind.Array) return true;
                }
                if (NonEmpty(c, "text")) return true;
            }
            return false;
        }
        return NonEmpty(root, "content");
    }

    static bool NonEmpty(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Length > 0;

    /// <summary>Called once the response has ended. Fills the record's tokens, speeds and times.</summary>
    public void Complete(int status)
    {
        var end = _now();
        _r.Status = status;
        _r.TotalMs = (end - _start).TotalMilliseconds;
        if (_firstToken is { } ft) _r.TimeToFirstTokenMs = (ft - _start).TotalMilliseconds;

        if (_body.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(_body.ToArray());
                var root = doc.RootElement;
                if (root.TryGetProperty("timings", out var tm) && tm.ValueKind == JsonValueKind.Object) _timings = tm.Clone();
                if (root.TryGetProperty("usage", out var us) && us.ValueKind == JsonValueKind.Object) _usage = us.Clone();
            }
            catch (JsonException) { }
        }

        if (_timings is { } t)
        {
            _r.PromptTokens = Int(t, "prompt_n");
            _r.GeneratedTokens = Int(t, "predicted_n");
            _r.PromptPerSecond = Dbl(t, "prompt_per_second");
            _r.GenPerSecond = Dbl(t, "predicted_per_second");
            _r.Approximate = false;
        }
        else
        {
            if (_usage is { } u)
            {
                _r.PromptTokens = Int(u, "prompt_tokens");
                _r.GeneratedTokens = Int(u, "completion_tokens");
            }
            else if (_contentChunks > 0)
            {
                _r.GeneratedTokens = _contentChunks; // about one token per chunk
            }
            // generated tokens ÷ (last chunk time − first chunk time), marked approximate (PLAN 6.2)
            if (_r.GeneratedTokens is > 1 && _firstToken is { } f && _lastToken is { } l && l > f)
            {
                _r.GenPerSecond = (_r.GeneratedTokens.Value - 1) / (l - f).TotalSeconds;
                _r.Approximate = true;
            }
        }
        _r.InProgress = false;
    }

    static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    static double? Dbl(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}
