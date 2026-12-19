using EasyModels.Models;
using EasyModels.Services;

namespace EasyModels.Tests;

/// <summary>Step 8, against output captured from Strata 0.2.30 on this PC.</summary>
public class StrataTests
{
    static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public void Log_parser_reads_strata_request_lines()
    {
        var p = new LogTimingParser();
        var rows = Fixture("strata-0.2.30-timing.log").Split('\n').Select(l => p.Feed(l.Trim('\uFEFF', '\r'))).Where(r => r is not null).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal((29, 7), (rows[0]!.PromptTokens, rows[0]!.GeneratedTokens));
        Assert.Equal(34.1, rows[0]!.GenPerSecond!.Value, 2);
        Assert.Equal(49.3, rows[1]!.GenPerSecond!.Value, 2);
        Assert.Equal(143.7, rows[1]!.PromptPerSecond!.Value, 2);
    }

    [Fact]
    public void Slots_reader_reads_strata_slots() =>
        Assert.Equal(new SlotsReader.Fill(27, 32768), SlotsReader.Parse(Fixture("strata-0.2.30-slots.json")));

    [Fact]
    public void Behind_the_proxy_a_lan_strata_engine_stays_local_on_the_private_port()
    {
        var engine = new Engine { Kind = EngineKind.Strata, Name = "Strata", ExePath = @"C:\x\strata.cmd" };
        var preset = new Preset { Kind = EngineKind.Strata, EngineId = engine.Id, ModelPath = @"C:\m\x.strata" };
        preset.Strata.Access = "lan";
        preset.Strata.Port = 8080;

        var direct = new ServerProcess(preset, engine);
        Assert.Equal("0.0.0.0", direct.DisplayHost);
        Assert.Contains("--access lan", direct.DisplayCommand);
        Assert.Contains("--port 8080", direct.DisplayCommand);

        var proxied = new ServerProcess(preset, engine, enginePort: 18080);
        Assert.Equal(8080, proxied.Port);
        Assert.Contains("--access local", proxied.DisplayCommand);
        Assert.Contains("--port 18080", proxied.DisplayCommand);
        Assert.EndsWith("--yes --no-tui", proxied.DisplayCommand);
    }
}

public class LaunchCheckTests
{
    [Fact]
    public async Task A_missing_api_key_variable_is_reported_before_anything_starts()
    {
        var exe = Path.Combine(Path.GetTempPath(), "ez-fake-strata.cmd");
        File.WriteAllText(exe, "@echo off\r\n");
        try
        {
            var engine = new Engine { Kind = EngineKind.Strata, Name = "Strata", ExePath = exe };
            var preset = new Preset { Kind = EngineKind.Strata, EngineId = engine.Id, Name = "x" };
            preset.Strata.ApiKeyEnv = "EZ_TEST_KEY_THAT_IS_NOT_SET_" + Guid.NewGuid().ToString("N")[..6];
            preset.Strata.Port = 18999;
            var vm = new EasyModels.ViewModels.RunningViewModel();
            var problem = await vm.LaunchAsync(preset, engine, useProxy: false);
            Assert.NotNull(problem);
            Assert.Contains(preset.Strata.ApiKeyEnv, problem);
            Assert.Contains("not set", problem);
            Assert.Null(vm.Server);
        }
        finally { File.Delete(exe); }
    }
}
