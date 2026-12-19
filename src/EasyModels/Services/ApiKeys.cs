using System.Security.Cryptography;
using EasyModels.Models;

namespace EasyModels.Services;

/// <summary>
/// Server API keys. Presets store only the name of an environment variable; the key itself lives in that variable.
/// When a preset names a variable that is not set, the app offers once to create a random key there (owner's decision,
/// 18 Dec 2026). An existing variable is never overwritten.
/// </summary>
public static class ApiKeys
{
    /// <summary>Variables named by presets that are not set for this user, in first-use order.</summary>
    public static List<string> Missing(IEnumerable<Preset> presets) => presets
        .Select(p => (p.Kind == EngineKind.LlamaCpp ? p.Llama.ApiKeyEnv : p.Strata.ApiKeyEnv)?.Trim())
        .Where(n => !string.IsNullOrEmpty(n))
        .Select(n => n!)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Where(n => EnvVars.Get(n) is null)
        .ToList();

    /// <summary>All variables named by presets.</summary>
    public static List<string> Named(IEnumerable<Preset> presets) => presets
        .Select(p => (p.Kind == EngineKind.LlamaCpp ? p.Llama.ApiKeyEnv : p.Strata.ApiKeyEnv)?.Trim())
        .Where(n => !string.IsNullOrEmpty(n)).Select(n => n!)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>32 random bytes from the OS generator, as URL-safe base64 (43 characters), prefixed "ez-".</summary>
    public static string NewKey() =>
        "ez-" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Saves a new key as a user environment variable, unless one is already set. Returns whether it created one.</summary>
    public static bool CreateIfMissing(string name)
    {
        if (EnvVars.Get(name) is not null) return false;
        var key = NewKey();
        Environment.SetEnvironmentVariable(name, key, EnvironmentVariableTarget.User); // persists for new programs
        Environment.SetEnvironmentVariable(name, key);                                  // and for this app now
        return true;
    }
}
