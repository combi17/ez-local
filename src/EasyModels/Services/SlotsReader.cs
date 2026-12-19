using System.Text.Json;

namespace EasyModels.Services;

/// <summary>
/// Reads llama-server's GET /slots (PLAN 6.4): tokens in use ÷ n_ctx for the busiest slot. Field names vary between
/// versions, so every field is optional. Build 13171: n_ctx, n_prompt_tokens, next_token[0].n_decoded.
/// </summary>
public static class SlotsReader
{
    /// <param name="Busy">A slot is generating now. When idle, its decoded count is reset, so only the prompt shows.</param>
    public sealed record Fill(int Used, int Total, bool Busy = false);

    public static Fill? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            Fill? best = null;
            foreach (var s in doc.RootElement.EnumerateArray())
            {
                var total = Int(s, "n_ctx");
                if (total is not > 0) continue;
                var prompt = Int(s, "n_prompt_tokens") ?? Int(s, "n_past") ?? 0;
                var decoded = Int(s, "n_decoded") ?? 0;
                if (s.TryGetProperty("next_token", out var nt))
                {
                    if (nt.ValueKind == JsonValueKind.Array && nt.GetArrayLength() > 0) decoded = Int(nt[0], "n_decoded") ?? decoded;
                    else if (nt.ValueKind == JsonValueKind.Object) decoded = Int(nt, "n_decoded") ?? decoded;
                }
                var busy = s.TryGetProperty("is_processing", out var ip) && ip.ValueKind == JsonValueKind.True;
                var f = new Fill(prompt + decoded, total.Value, busy);
                if (best is null || (double)f.Used / f.Total > (double)best.Used / best.Total) best = f;
            }
            return best;
        }
        catch (JsonException) { return null; }
    }

    static int? Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
}
