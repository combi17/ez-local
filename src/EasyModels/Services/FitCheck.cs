using System.Diagnostics;
using System.Globalization;
using EasyModels.Models;

namespace EasyModels.Services;

public enum FitLevel { Unknown, Fits, Close, WontFit }

/// <summary>The outcome shown as a tag: level, a short label and a one-line explanation (PLAN step 11).</summary>
public sealed record FitResult(FitLevel Level, string Label, string Detail, double? NeedMiB = null, double? AvailableMiB = null)
{
    public static FitResult Unknown(string why) => new(FitLevel.Unknown, "fit unknown", why);
}

/// <summary>
/// "Will it fit?" for llama.cpp presets (PLAN step 11).
/// - Estimate: llama.cpp's own `llama-fit-params --fit-print on` when it sits next to llama-server.exe (build 13171 has
///   it; it prints "CUDA0 model context compute" in MiB and takes about 1 s). Otherwise a rough estimate from the GGUF
///   header: file size + KV cache + a fixed compute allowance.
/// - Plus <see cref="CudaOverheadMiB"/>. Measured on 18 Dec 2026 (RTX 4070 SUPER, VRAM over the idle baseline):
///   Qwen3.5-9B-Q6_K at 64K used 8180 MiB against an estimate of 8027 (+153); Ministral-3-14B at 32K used 10665
///   against 10662 (+3). The allowance is the larger difference.
/// - Available = total VRAM minus what other programs used before the model started.
/// Tags: Fits if need ≤ 90 % of available; Close if ≤ 110 %; above that Won't fit, unless the preset lets llama.cpp put
/// part of the model on the CPU (GPU offload "default" or "fit"), which then shows as Close ("part on CPU").
/// The 90/110 % thresholds are assumptions to tune.
/// </summary>
public static class FitCheck
{
    public const double CudaOverheadMiB = 150;
    public const double FitsBelow = 0.90, CloseBelow = 1.10;

    /// <summary>Total and free-for-models VRAM of the first GPU, in MiB, from one nvidia-smi call; null without NVIDIA.</summary>
    public static async Task<(double Total, double Used)?> QueryGpuAsync()
    {
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi", "--query-gpu=memory.total,memory.used --format=csv,noheader,nounits")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            var line = (await p.StandardOutput.ReadLineAsync()) ?? "";
            await p.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
            var parts = line.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length >= 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var total)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var used))
                return (total, used);
        }
        catch (Exception) { }
        return null;
    }

    /// <summary>The arguments that decide memory use, taken from the preset (the same values the command uses).</summary>
    public static List<string> MemoryArgs(Preset p)
    {
        var s = p.Llama;
        var a = new List<string> { "-m", p.ModelPath };
        if (s.Context is { } c) a.AddRange(["-c", c.ToString(CultureInfo.InvariantCulture)]);
        // Always ask what the whole model needs on the GPU; whether part may go to the CPU is decided afterwards.
        a.AddRange(["-ngl", s.GpuMode == GpuMode.Custom && s.GpuLayers is { } n ? n.ToString(CultureInfo.InvariantCulture) : "999"]);
        if (!string.IsNullOrWhiteSpace(s.FlashAttn)) a.AddRange(["-fa", s.FlashAttn!]);
        if (!string.IsNullOrWhiteSpace(s.CacheK)) a.AddRange(["-ctk", s.CacheK!]);
        if (!string.IsNullOrWhiteSpace(s.CacheV)) a.AddRange(["-ctv", s.CacheV!]);
        if (s.Batch is { } b) a.AddRange(["-b", b.ToString(CultureInfo.InvariantCulture)]);
        if (s.UBatch is { } ub) a.AddRange(["-ub", ub.ToString(CultureInfo.InvariantCulture)]);
        if (s.Parallel is { } np) a.AddRange(["-np", np.ToString(CultureInfo.InvariantCulture)]);
        return a;
    }

    /// <summary>Memory the model needs on the GPU in MiB, and whether the number is llama.cpp's own ("exact") or rough.</summary>
    public static async Task<(double MiB, bool Rough)?> EstimateAsync(Preset p, Engine engine)
    {
        var tool = Path.Combine(Path.GetDirectoryName(engine.ExePath) ?? "", "llama-fit-params.exe");
        if (File.Exists(tool) && await FromLlamaAsync(tool, MemoryArgs(p)) is { } exact) return (exact, false);
        return FromHeader(p) is { } rough ? (rough, true) : null;
    }

    static async Task<double?> FromLlamaAsync(string tool, List<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var x in args) psi.ArgumentList.Add(x);
            psi.ArgumentList.Add("-fitp");
            psi.ArgumentList.Add("on");
            using var proc = Process.Start(psi)!;
            var errTask = proc.StandardError.ReadToEndAsync(); // keep the pipe drained
            var output = await proc.StandardOutput.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await proc.WaitForExitAsync(cts.Token);
            await errTask;
            return ParseFitPrint(output);
        }
        catch (Exception) { return null; }
    }

    /// <summary>Sums model + context + compute over the GPU lines ("CUDA0 6306 1140 581"); host lines are ignored.</summary>
    public static double? ParseFitPrint(string output)
    {
        double sum = 0;
        var any = false;
        foreach (var line in output.Split('\n'))
        {
            var t = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (t.Length < 4 || t[0].StartsWith("Host", StringComparison.OrdinalIgnoreCase) || !t[0].Any(char.IsDigit)) continue;
            double row = 0;
            var ok = true;
            for (int i = 1; i <= 3; i++) ok &= double.TryParse(t[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && (row += v) >= 0;
            if (!ok) continue;
            sum += row;
            any = true;
        }
        return any ? sum : null;
    }

    /// <summary>
    /// Rough fallback from the GGUF header: file size + KV cache + 600 MiB of compute buffers (an assumption based on
    /// the 293–581 MiB llama.cpp reported for the models on this PC at -ub 512).
    /// </summary>
    public static double? FromHeader(Preset p)
    {
        try
        {
            var path = p.ModelPath.Replace('/', '\\');
            var info = GgufReader.Read(path);
            var ctx = p.Llama.Context ?? (int)Math.Min(info.Arch("context_length") ?? 4096, 4096);
            return ModelScanner.TotalBytes(path) / 1048576.0 + KvMiB(info, ctx, p.Llama.CacheK, p.Llama.CacheV) + 600;
        }
        catch (Exception) { return null; }
    }

    /// <summary>KV cache in MiB: per attention layer, context × KV heads × (key + value length) × bytes per element.</summary>
    public static double KvMiB(GgufReader.Info info, int ctx, string? cacheK, string? cacheV)
    {
        var layers = (int)(info.Arch("block_count") ?? 0);
        var kLen = info.Arch("attention.key_length") ?? 128;
        var vLen = info.Arch("attention.value_length") ?? kLen;
        var heads = info.Array($"{info.Architecture}.attention.head_count_kv");
        var headsAll = info.Arch("attention.head_count_kv") ?? 1;
        var recurrent = info.Array($"{info.Architecture}.attention.recurrent_layers");
        var interval = info.Arch("full_attention_interval");
        var swaPattern = info.Array($"{info.Architecture}.attention.sliding_window_pattern");
        var window = info.Arch("attention.sliding_window");
        var kSwa = info.Arch("attention.key_length_swa") ?? kLen;
        var vSwa = info.Arch("attention.value_length_swa") ?? vLen;
        if (info.Arch("attention.kv_lora_rank") is not null) vLen = 0; // MLA: one compressed cache per layer

        double bytes = 0;
        for (int l = 0; l < layers; l++)
        {
            if (recurrent is not null && l < recurrent.Length && recurrent[l] != 0) continue;
            if (recurrent is null && interval is > 1 && (l + 1) % interval != 0) continue; // e.g. qwen35: 1 in 4 layers
            var h = heads is not null && l < heads.Length ? heads[l] : headsAll;
            if (h == 0) continue; // SSM layers in hybrid models
            var swa = swaPattern is not null && l < swaPattern.Length && swaPattern[l] != 0 && window is > 0;
            var tokens = swa ? Math.Min(ctx, window!.Value + 512) : ctx;
            bytes += tokens * h * ((swa ? kSwa : kLen) * BytesPer(cacheK) + (swa ? vSwa : vLen) * BytesPer(cacheV));
        }
        return bytes / 1048576.0;
    }

    /// <summary>Bytes per element of a KV cache type (ggml block sizes: q8_0 = 34 bytes per 32 values, and so on).</summary>
    public static double BytesPer(string? type) => (type ?? "f16").ToLowerInvariant() switch
    {
        "f32" => 4, "f16" or "bf16" => 2, "f8_e4m3" => 1,
        "q8_0" => 34 / 32.0, "q5_1" => 24 / 32.0, "q5_0" => 22 / 32.0, "q4_1" => 20 / 32.0, "q4_0" or "iq4_nl" => 18 / 32.0,
        _ => 2,
    };

    /// <summary>Turns need and availability into a tag.</summary>
    public static FitResult Judge(double estimateMiB, bool rough, double availableMiB, bool cpuAllowed)
    {
        var need = estimateMiB + CudaOverheadMiB;
        var ratio = need / availableMiB;
        var gb = (need / 1024).ToString("0.0", CultureInfo.InvariantCulture);
        var free = (availableMiB / 1024).ToString("0.0", CultureInfo.InvariantCulture);
        var how = rough ? "rough estimate from the file" : "llama.cpp's estimate";
        var detail = $"Needs about {gb} GB of {free} GB free VRAM ({how}).";
        if (ratio <= FitsBelow) return new(FitLevel.Fits, "fits", detail, need, availableMiB);
        if (ratio <= CloseBelow) return new(FitLevel.Close, "close fit", detail + " It may not load, or may spill to RAM.", need, availableMiB);
        if (cpuAllowed)
            return new(FitLevel.Close, "part on CPU", detail + " llama.cpp will keep part of it on the CPU, which is slower.", need, availableMiB);
        return new(FitLevel.WontFit, "won't fit", detail + " Set GPU offload to \"Fit automatically\" to let part of it run on the CPU.", need, availableMiB);
    }

    /// <summary>The whole check for one preset. <paramref name="availableMiB"/> null = no NVIDIA GPU.</summary>
    public static async Task<FitResult> CheckAsync(Preset p, Engine? engine, double? availableMiB)
    {
        if (p.Kind != EngineKind.LlamaCpp) return FitResult.Unknown("The fit check covers llama.cpp presets; Strata manages its own memory.");
        if (availableMiB is null) return FitResult.Unknown("No NVIDIA GPU found (nvidia-smi).");
        if (engine is null) return FitResult.Unknown("No engine set up.");
        if (!File.Exists(p.ModelPath.Replace('/', '\\'))) return FitResult.Unknown("The model file is missing.");
        var est = await EstimateAsync(p, engine);
        if (est is null) return FitResult.Unknown("Could not read the model file.");
        // llama.cpp's default offload is "fit", which moves layers to the CPU when the GPU is full.
        var cpuAllowed = p.Llama.GpuMode is GpuMode.Fit or GpuMode.Default;
        return Judge(est.Value.MiB, est.Value.Rough, availableMiB.Value, cpuAllowed);
    }

    /// <summary>
    /// Fit tag for a remote Hugging Face GGUF file (PLAN step 14).
    /// Uses layer count and KV width from the HTTP Range GGUF header when available; otherwise falls back to file size
    /// alone and clearly marks the result as a rough guess.
    /// </summary>
    public static FitResult EstimateRemote(long fileBytes, GgufReader.Info? header, int contextTokens, double? availableMiB,
                                           string cacheK = "q8_0", string cacheV = "q8_0")
    {
        if (availableMiB is null) return FitResult.Unknown("No NVIDIA GPU found (nvidia-smi).");
        var ctxLabel = contextTokens % 1024 == 0 ? $"{contextTokens / 1024}K" : contextTokens.ToString(CultureInfo.InvariantCulture);
        var hasHeader = header is not null && !string.IsNullOrEmpty(header.Architecture) && (header.Arch("block_count") ?? 0) > 0;
        var kvMiB = hasHeader ? KvMiB(header!, contextTokens, cacheK, cacheV) : 0;
        var estimateMiB = fileBytes / 1048576.0 + kvMiB + 600;

        var need = estimateMiB + CudaOverheadMiB;
        var ratio = need / availableMiB.Value;
        var gb = (need / 1024).ToString("0.0", CultureInfo.InvariantCulture);
        var free = (availableMiB.Value / 1024).ToString("0.0", CultureInfo.InvariantCulture);
        var source = hasHeader
            ? $"at {ctxLabel} ctx, {cacheK} KV (from GGUF header)"
            : $"at {ctxLabel} ctx (rough guess from file size alone)";
        var detail = $"Needs about {gb} GB of {free} GB free VRAM {source}.";

        if (ratio <= FitsBelow) return new(FitLevel.Fits, hasHeader ? "fits" : "fits (guess)", detail, need, availableMiB);
        if (ratio <= CloseBelow) return new(FitLevel.Close, hasHeader ? "close fit" : "close (guess)", detail, need, availableMiB);
        return new(FitLevel.WontFit, hasHeader ? "won't fit" : "won't fit (guess)", detail, need, availableMiB);
    }
}

/// <summary>
/// VRAM free for a model: total minus what other programs use. Measured while no model from this app runs; while one
/// runs, the last such measurement is kept, so the running model is not counted against the others.
/// </summary>
public static class VramBudget
{
    static double? _available;
    static DateTime _at;
    static bool _checked;

    /// <summary>Set by the Running screen.</summary>
    public static volatile bool ServerActive;

    public static async Task<double?> AvailableAsync()
    {
        if (_checked && (ServerActive || DateTime.Now - _at < TimeSpan.FromSeconds(30))) return _available;
        var g = await FitCheck.QueryGpuAsync();
        _checked = true;
        _at = DateTime.Now;
        if (g is { } v) _available = v.Total - v.Used;
        return _available;
    }
}
