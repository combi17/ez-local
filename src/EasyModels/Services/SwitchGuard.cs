using System.Net;
using System.Security.Cryptography;
using System.Text;
using EasyModels.Models;

namespace EasyModels.Services;

/// <summary>Decides whether a request may start or replace a model (PLAN step 13). The engine still checks its own key.</summary>
public static class SwitchGuard
{
    /// <summary>Null when allowed, otherwise the refusal.</summary>
    public static ModelSwitchResult? Refuse(ModelRequest request, Preset target, Preset? running)
    {
        // A preset without a key must not be a way to stop one that has a key.
        var keyVar = KeyVariable(target) ?? (running is null ? null : KeyVariable(running));
        if (keyVar is not null)
        {
            if (EnvVars.Get(keyVar) is not { } key)
                return new(false, null, 503, $"\"{target.Name}\" takes its API key from {keyVar}, which is not set on this PC.");
            return request.ApiKey is { } given && SameText(given, key)
                ? null
                : new(false, null, 401, "Invalid API key.");
        }
        // Without a key, a web page open in a browser on this PC could otherwise start models. Browsers send Origin.
        return IsForeignOrigin(request.Origin)
            ? new(false, null, 403, "Web pages can only start a model that has an API key set in its preset.")
            : null;
    }

    static string? KeyVariable(Preset p)
    {
        var name = (p.Kind == EngineKind.LlamaCpp ? p.Llama.ApiKeyEnv : p.Strata.ApiKeyEnv)?.Trim();
        return string.IsNullOrEmpty(name) ? null : name;
    }

    static bool SameText(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    public static bool IsForeignOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin)) return false; // not a browser request from another page
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return true; // includes "null"
        var host = uri.Host.Trim('[', ']');
        return !host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
               && !(IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
    }
}
