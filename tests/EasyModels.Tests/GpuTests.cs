using EasyModels.Services;

namespace EasyModels.Tests;

public class GpuTests
{
    [Fact]
    public void Parses_this_pcs_line()
    {
        var s = GpuMonitor.Parse("0, NVIDIA GeForce RTX 4070 SUPER, 1195, 12282, 41, 12, 17.58, 220.00, 0")!;
        Assert.Equal(0, s.Index);
        Assert.Equal("NVIDIA GeForce RTX 4070 SUPER", s.Name);
        Assert.Equal((1195d, 12282d), (s.MemUsedMiB, s.MemTotalMiB));
        Assert.Equal(41, s.TempC);
        Assert.Equal(12, s.UtilPct);
        Assert.Equal((17.58, 220d), (s.PowerW, s.PowerLimitW));
        Assert.Equal(0, s.FanPct);
    }

    [Fact]
    public void Not_supported_fields_become_null_and_commas_in_names_survive()
    {
        var s = GpuMonitor.Parse("1, Tesla, Inc. X, 100, 24576, 30, [N/A], [Not Supported], 300.00, [N/A]")!;
        Assert.Equal(1, s.Index);
        Assert.Equal("Tesla, Inc. X", s.Name);
        Assert.Null(s.UtilPct);
        Assert.Null(s.PowerW);
        Assert.Equal(300, s.PowerLimitW);
        Assert.Null(s.FanPct);
    }

    [Theory]
    [InlineData("")]
    [InlineData("No devices were found")]
    [InlineData("x, a, 1, 2, 3, 4, 5, 6, 7")]
    public void Junk_lines_are_ignored(string line) => Assert.Null(GpuMonitor.Parse(line));

    [Fact]
    public async Task Live_nvidia_smi_reports_within_three_seconds()
    {
        using var m = new GpuMonitor();
        var got = new TaskCompletionSource<IReadOnlyList<GpuSample>>();
        m.Sampled += s => got.TrySetResult(s);
        if (!m.Start(500)) return; // no NVIDIA GPU on this machine
        var done = await Task.WhenAny(got.Task, Task.Delay(3000));
        Assert.Same(got.Task, done);
        var first = got.Task.Result[0];
        Assert.True(first.MemTotalMiB > 1000);
    }
}
