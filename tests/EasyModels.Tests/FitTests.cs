using EasyModels.Models;
using EasyModels.Services;

namespace EasyModels.Tests;

/// <summary>PLAN step 11.</summary>
public class FitTests
{
    [Fact]
    public void Fit_print_output_is_summed_over_gpus_only()
    {
        Assert.Equal(8027, FitCheck.ParseFitPrint("CUDA0 6306 1140 581 \nHost 795 0 96 \n"));
        Assert.Equal(300, FitCheck.ParseFitPrint("CUDA0 100 0 0\nCUDA1 100 50 50\nHost 9 9 9"));
        Assert.Null(FitCheck.ParseFitPrint("error: failed to load model"));
    }

    [Theory]
    [InlineData(5000, 11000, false, FitLevel.Fits)]
    [InlineData(9800, 11000, false, FitLevel.Close)]
    [InlineData(20000, 11000, false, FitLevel.WontFit)]
    [InlineData(20000, 11000, true, FitLevel.Close)]
    public void Tags_follow_the_thresholds(double estimate, double available, bool cpuAllowed, FitLevel expected) =>
        Assert.Equal(expected, FitCheck.Judge(estimate, false, available, cpuAllowed).Level);

    [Fact]
    public void Kv_bytes_per_element_match_ggml_block_sizes()
    {
        Assert.Equal(1.0625, FitCheck.BytesPer("q8_0"));
        Assert.Equal(2, FitCheck.BytesPer(null));
        Assert.Equal(0.5625, FitCheck.BytesPer("q4_0"));
    }

    /// <summary>Compares llama.cpp's estimate with the header estimate for the starter presets (EASYMODELS_LIVE=1).</summary>
    [Fact]
    public async Task Calibration_report_for_this_pc()
    {
        if (Environment.GetEnvironmentVariable("EASYMODELS_LIVE") != "1") return;
        var engines = EngineProbe.Detect();
        var lines = new List<string>();
        var gpu = await FitCheck.QueryGpuAsync();
        lines.Add($"GPU total {gpu?.Total} MiB, used now {gpu?.Used} MiB");
        foreach (var p in StarterPresets.ForThisPc(engines).Where(p => p.Kind == EngineKind.LlamaCpp))
        {
            var engine = engines.First(e => e.Id == p.EngineId);
            var exact = await FitCheck.EstimateAsync(p, engine);
            var rough = FitCheck.FromHeader(p);
            var kv = FitCheck.KvMiB(GgufReader.Read(p.ModelPath.Replace('/', '\\')), p.Llama.Context ?? 4096, p.Llama.CacheK, p.Llama.CacheV);
            var tag = await FitCheck.CheckAsync(p, engine, gpu is { } g ? g.Total - g.Used : null);
            lines.Add($"{p.Name}: llama {exact?.MiB:0} (rough={exact?.Rough}) | header {rough:0} (kv {kv:0}) | {tag.Label}: {tag.Detail}");
        }
        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "ez-fit-report.txt"), lines);
    }
}

public class BenchmarkTests
{
    [Fact]
    public void Mean_and_sample_standard_deviation()
    {
        Assert.Equal("4.0 ± 1.0", EasyModels.ViewModels.BenchResult.MeanSd([3, 4, 5], "0.0"));
        Assert.Equal("7.0 ± 0.0", EasyModels.ViewModels.BenchResult.MeanSd([7], "0.0"));
        Assert.Equal("n/a", EasyModels.ViewModels.BenchResult.MeanSd([], "0.0"));
    }
}
