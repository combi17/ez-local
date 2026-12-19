using EasyModels.Models;
using EasyModels.Services;

namespace EasyModels.Tests;

/// <summary>Runs the real engines on this PC. Each test passes quietly when its engine is not installed.</summary>
public class EngineProbeLiveTests
{
    [Fact]
    public async Task Llama_server_reports_its_version()
    {
        const string exe = @"C:\llama\llama-server.exe";
        if (!File.Exists(exe)) return;
        var r = await EngineProbe.TestAsync(new Engine { Kind = EngineKind.LlamaCpp, ExePath = exe });
        Assert.True(r.Ok, r.Message);
        Assert.StartsWith("version:", r.Message);
    }

    [Fact]
    public async Task Strata_cmd_runs_through_cmd_exe()
    {
        if (!File.Exists(EngineProbe.DefaultStrataPath)) return;
        var r = await EngineProbe.TestAsync(new Engine { Kind = EngineKind.Strata, ExePath = EngineProbe.DefaultStrataPath });
        Assert.True(r.Ok, r.Message);
        Assert.StartsWith("strata ", r.Message);
    }

    [Fact]
    public async Task Missing_file_fails_in_plain_words()
    {
        var r = await EngineProbe.TestAsync(new Engine { ExePath = @"C:\nope\llama-server.exe" });
        Assert.False(r.Ok);
        Assert.StartsWith("File not found", r.Message);
    }
}
