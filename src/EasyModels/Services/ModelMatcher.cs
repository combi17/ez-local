using EasyModels.Models;

namespace EasyModels.Services;

/// <summary>
/// Matches an incoming OpenAI request's "model" field to a saved preset (PLAN step 13).
/// </summary>
public static class ModelMatcher
{
    /// <summary>Returns true if <paramref name="preset"/> matches the requested <paramref name="modelName"/>.</summary>
    public static bool Matches(Preset preset, string modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName)) return false;
        var target = modelName.Trim();

        if (EqualsIgnoreCase(preset.Name, target)) return true;

        if (!string.IsNullOrWhiteSpace(preset.ModelPath))
        {
            var normalized = preset.ModelPath.Replace('/', '\\');
            var fileName = Path.GetFileName(normalized);
            var stem = Path.GetFileNameWithoutExtension(normalized);
            if (EqualsIgnoreCase(fileName, target) || EqualsIgnoreCase(stem, target))
                return true;
        }

        if (preset.Kind == EngineKind.Strata)
        {
            if (EqualsIgnoreCase(preset.Strata.CustomLabel, target)) return true;
            if (EqualsIgnoreCase(preset.Strata.Model, target)) return true;
            if (!string.IsNullOrWhiteSpace(preset.Strata.Family) && !string.IsNullOrWhiteSpace(preset.Strata.Model))
            {
                var combined = $"{preset.Strata.Family.Trim()}-{preset.Strata.Model.Trim()}";
                if (EqualsIgnoreCase(combined, target)) return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Finds the best matching preset for <paramref name="modelName"/>.
    /// Prefers an exact preset Name match before falling back to model filename / Strata label.
    /// If <paramref name="current"/> already matches, returns it directly to avoid unnecessary restarts.
    /// </summary>
    public static Preset? Find(string? modelName, IReadOnlyList<Preset> presets, Preset? current = null)
    {
        if (string.IsNullOrWhiteSpace(modelName)) return null;
        var target = modelName.Trim();

        if (current is not null && Matches(current, target))
            return current;

        // 1. Exact preset name match first
        var byName = presets.FirstOrDefault(p => EqualsIgnoreCase(p.Name, target));
        if (byName is not null) return byName;

        // 2. Model file name, stem, or Strata identifiers
        return presets.FirstOrDefault(p => Matches(p, target));
    }

    static bool EqualsIgnoreCase(string? a, string b) =>
        !string.IsNullOrWhiteSpace(a) && string.Equals(a.Trim(), b, StringComparison.OrdinalIgnoreCase);
}
