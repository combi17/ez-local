using System.Globalization;
using System.Text.RegularExpressions;
using EasyModels.Models;

namespace EasyModels.Services;

/// <summary>A model file or pack discovered inside the models folder (PLAN step 12a).</summary>
public sealed record ScannedModel(
    string FullPath,
    string FileName,
    string DisplayName,
    EngineKind Kind,
    long SizeBytes,
    int? ModelContextLength)
{
    public string SizeText => FormatBytes(SizeBytes);

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
            return (bytes / (1024.0 * 1024 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
        if (bytes >= 1024L * 1024)
            return (bytes / (1024.0 * 1024)).ToString("0", CultureInfo.InvariantCulture) + " MB";
        return Math.Max(1, bytes / 1024) + " KB";
    }
}

/// <summary>
/// Scans a models folder for .gguf files (skipping mmproj and secondary shards) and .strata packs,
/// and builds sensible starter presets from them (PLAN step 12a).
/// </summary>
public static partial class ModelScanner
{
    [GeneratedRegex(@"-(\d{5})-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase)]
    private static partial Regex ShardSuffix();

    /// <summary>Splits "name-00001-of-00003.gguf" into its parts; null for a model in one file.</summary>
    public static (string Stem, int Index, int Count)? ParseShard(string path)
    {
        var m = ShardSuffix().Match(path);
        return m.Success ? (path[..m.Index], int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : null;
    }

    /// <summary>Size of the whole model on disk, including the other parts when it is split into several files.</summary>
    public static long TotalBytes(string path)
    {
        if (ParseShard(path) is not { } s) return SafeFileLength(path);
        return Enumerable.Range(1, s.Count).Sum(i => SafeFileLength($"{s.Stem}-{i:00000}-of-{s.Count:00000}.gguf"));
    }

    static readonly int[] ContextCandidates = [131072, 65536, 32768, 16384, 8192, 4096];

    /// <summary>Suggests an existing models folder on this PC, or the default path if none exists.</summary>
    public static string DetectModelsFolder(IReadOnlyList<Engine> engines)
    {
        if (Directory.Exists(AppSettings.DefaultModelsFolder)) return AppSettings.DefaultModelsFolder;
        foreach (var e in engines.Where(x => x.Kind == EngineKind.LlamaCpp))
        {
            var dir = Path.GetDirectoryName(e.ExePath);
            if (!string.IsNullOrEmpty(dir))
            {
                var candidate = Path.Combine(dir, "models");
                if (Directory.Exists(candidate)) return candidate;
            }
        }
        var profileModels = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "models");
        if (Directory.Exists(profileModels)) return profileModels;
        return AppSettings.DefaultModelsFolder;
    }

    /// <summary>Recursively scans <paramref name="folder"/> for model files and packs.</summary>
    public static List<ScannedModel> Scan(string? folder, bool includeGguf = true, bool includeStrata = true)
    {
        var results = new List<ScannedModel>();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return results;

        var dirs = new Queue<string>();
        dirs.Enqueue(folder);

        // Collect all files first so split GGUF shards in a folder can be grouped cleanly.
        var ggufFiles = new List<string>();
        var strataPaths = new List<(string Path, long Bytes)>();

        while (dirs.Count > 0)
        {
            var cur = dirs.Dequeue();
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(cur))
                {
                    if (includeStrata && sub.EndsWith(".strata", StringComparison.OrdinalIgnoreCase))
                        strataPaths.Add((sub, DirectorySize(sub)));
                    else
                        dirs.Enqueue(sub);
                }
            }
            catch (Exception) { /* skip unreadable directories */ }

            try
            {
                foreach (var file in Directory.EnumerateFiles(cur))
                {
                    var name = Path.GetFileName(file);
                    if (includeGguf && name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
                    {
                        if (IsMmproj(name)) continue;
                        ggufFiles.Add(file);
                    }
                    else if (includeStrata && name.EndsWith(".strata", StringComparison.OrdinalIgnoreCase))
                    {
                        strataPaths.Add((file, SafeFileLength(file)));
                    }
                }
            }
            catch (Exception) { /* skip unreadable directories */ }
        }

        // Group GGUFs: single files directly; multi-part shards emit only shard 00001 with combined size.
        var shardTotals = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var shardCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in ggufFiles)
        {
            var m = ShardSuffix().Match(file);
            if (!m.Success) continue;
            var stem = file[..m.Index];
            shardTotals[stem] = shardTotals.GetValueOrDefault(stem) + SafeFileLength(file);
            shardCounts[stem] = shardCounts.GetValueOrDefault(stem) + 1;
        }

        foreach (var file in ggufFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var m = ShardSuffix().Match(file);
            long size;
            string displayName;
            if (m.Success)
            {
                if (m.Groups[1].Value != "00001") continue; // only list the first shard
                var stem = file[..m.Index];
                if (shardCounts.GetValueOrDefault(stem) < int.Parse(m.Groups[2].Value)) continue; // still downloading
                size = shardTotals.GetValueOrDefault(stem, SafeFileLength(file));
                displayName = Path.GetFileName(stem);
            }
            else
            {
                size = SafeFileLength(file);
                displayName = Path.GetFileNameWithoutExtension(file);
            }

            int? ctx = null;
            try
            {
                var info = GgufReader.Read(file);
                if (info.Arch("context_length") is { } cl and > 0)
                    ctx = (int)Math.Min(cl, int.MaxValue);
            }
            catch (Exception) { /* unreadable or truncated header: still list the file */ }

            results.Add(new ScannedModel(file, Path.GetFileName(file), displayName, EngineKind.LlamaCpp, size, ctx));
        }

        foreach (var (path, size) in strataPaths.OrderBy(s => s.Path, StringComparer.OrdinalIgnoreCase))
        {
            var fileName = Path.GetFileName(path);
            var displayName = Path.GetFileNameWithoutExtension(path);
            results.Add(new ScannedModel(path, fileName, displayName, EngineKind.Strata, size, null));
        }

        return results;
    }

    /// <summary>Models in <paramref name="folder"/> that do not yet have any preset pointing to them.</summary>
    public static List<ScannedModel> FindUnconfigured(string? folder, IReadOnlyList<Preset> existingPresets,
                                                      bool includeGguf = true, bool includeStrata = true)
    {
        var configured = existingPresets
            .Select(p => NormalizePath(p.ModelPath))
            .Where(p => p.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return Scan(folder, includeGguf, includeStrata)
            .Where(m => !configured.Contains(NormalizePath(m.FullPath)))
            .ToList();
    }

    public static bool IsMmproj(string fileName) =>
        fileName.Contains("mmproj", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Picks a context size for a GGUF model: starts from the model's own context length (capped at 64K for
    /// sensible defaults unless smaller) and steps down until the estimated VRAM fits within 90% of free VRAM.
    /// </summary>
    public static int ChooseContext(GgufReader.Info? info, long totalBytes, double? availableVramMiB,
                                    string cacheK = "q8_0", string cacheV = "q8_0")
    {
        var fileMax = info?.Arch("context_length") is { } cl and > 0 ? (int)Math.Min(cl, 131072) : 32768;
        // Cap auto-default at 64K (even if a model supports 256K) so KV cache doesn't swallow all VRAM needlessly.
        var maxDefault = Math.Min(fileMax, 65536);

        if (availableVramMiB is null)
            return Math.Min(maxDefault, 32768);

        var budgetMiB = availableVramMiB.Value * FitCheck.FitsBelow;
        var baseMiB = totalBytes / 1048576.0 + 600 + FitCheck.CudaOverheadMiB;

        // Try standard stops from maxDefault downward.
        var stops = new List<int>();
        if (maxDefault > 0 && !ContextCandidates.Contains(maxDefault)) stops.Add(maxDefault);
        foreach (var c in ContextCandidates)
            if (c <= maxDefault) stops.Add(c);
        if (stops.Count == 0) stops.Add(Math.Max(4096, maxDefault));

        foreach (var ctx in stops)
        {
            var kv = info is not null ? FitCheck.KvMiB(info, ctx, cacheK, cacheV) : 0;
            if (baseMiB + kv <= budgetMiB) return ctx;
        }

        // Model itself is larger than free VRAM (will partially offload with --fit on): pick a modest 16K (capped by fileMax).
        return Math.Min(fileMax, 16384);
    }

    /// <summary>Builds a preset with PLAN 12a defaults: context capped at what fits, Fit automatically, flash attention on.</summary>
    public static Preset BuildPreset(ScannedModel model, Engine? engine, double? availableVramMiB,
                                     IEnumerable<string>? existingNames = null)
    {
        var name = UniqueName(model.DisplayName, existingNames);
        if (model.Kind == EngineKind.Strata)
        {
            return new Preset
            {
                Name = name,
                Kind = EngineKind.Strata,
                EngineId = engine?.Id ?? "",
                ModelPath = model.FullPath,
                Strata = new StrataSettings
                {
                    Context = "32k",
                    Vision = "off",
                    Parallel = 1,
                    Tune = "skip",
                    Mtp = "off",
                    Thinking = "off",
                    Access = "local",
                    Port = 8080,
                },
            };
        }

        GgufReader.Info? info = null;
        try { info = GgufReader.Read(model.FullPath); } catch (Exception) { }
        var ctx = ChooseContext(info, model.SizeBytes, availableVramMiB, "q8_0", "q8_0");

        return new Preset
        {
            Name = name,
            Kind = EngineKind.LlamaCpp,
            EngineId = engine?.Id ?? "",
            ModelPath = model.FullPath,
            Llama = new LlamaSettings
            {
                Context = ctx,
                GpuMode = GpuMode.Fit,
                FlashAttn = "on",
                CacheK = "q8_0",
                CacheV = "q8_0",
                Batch = 2048,
                UBatch = 512,
                Jinja = true,
                Host = "127.0.0.1",
                Port = 8080,
            },
        };
    }

    public static string UniqueName(string baseName, IEnumerable<string>? existing)
    {
        if (existing is null) return baseName;
        var set = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        if (!set.Contains(baseName)) return baseName;
        for (int i = 2; i < 1000; i++)
        {
            var candidate = $"{baseName} ({i})";
            if (!set.Contains(candidate)) return candidate;
        }
        return baseName + " " + Guid.NewGuid().ToString("N")[..4];
    }

    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return Path.GetFullPath(path.Trim().Trim('"').Replace('/', '\\')); }
        catch (Exception) { return path.Trim().Trim('"').Replace('/', '\\'); }
    }

    static long SafeFileLength(string file)
    {
        try { return new FileInfo(file).Length; } catch (Exception) { return 0; }
    }

    static long DirectorySize(string dir)
    {
        long total = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                total += SafeFileLength(f);
        }
        catch (Exception) { }
        return total;
    }
}
