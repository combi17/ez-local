using EasyModels.Models;
using EasyModels.Services;

namespace EasyModels.Tests;

/// <summary>
/// Starts a real llama-server on this PC (PLAN step 4: "test with a small model"). Slow (loads a 7 GB model),
/// so it only runs when EASYMODELS_LIVE=1; otherwise it passes without doing anything.
/// </summary>
public class ServerProcessLiveTests
{
    const string Exe = @"C:\llama\llama-server.exe";
    const string Model = @"C:\llama\models\gemma-4-12b\gemma-4-12b-it-UD-Q4_K_XL.gguf";

    static bool Enabled => Environment.GetEnvironmentVariable("EASYMODELS_LIVE") == "1" && File.Exists(Exe) && File.Exists(Model);

    [Fact]
    public async Task Starts_becomes_ready_and_stops_cleanly_with_ctrl_c()
    {
        if (!Enabled) return;
        var preset = new Preset { Kind = EngineKind.LlamaCpp, ModelPath = Model, Name = "live test" };
        preset.Llama.Context = 4096;
        preset.Llama.GpuMode = GpuMode.All;
        preset.Llama.Host = "127.0.0.1";
        preset.Llama.Port = 18123;
        var engine = new Engine { Kind = EngineKind.LlamaCpp, Name = "llama.cpp", ExePath = Exe };

        Assert.Null(ServerProcess.PortProblem("127.0.0.1", 18123));
        var statuses = new List<ServerStatus>();
        await using var s = new ServerProcess(preset, engine);
        s.StatusChanged += st => { lock (statuses) statuses.Add(st); };
        s.Start();

        var deadline = DateTime.Now.AddMinutes(3);
        while (s.Status != ServerStatus.Ready && s.Status != ServerStatus.Crashed && DateTime.Now < deadline)
            await Task.Delay(250);
        Assert.True(s.Status == ServerStatus.Ready, "Status " + s.Status + "\n" + string.Join("\n", s.LogSnapshot().TakeLast(30)));

        // While it runs, the port is reported as taken, with the process named.
        var problem = ServerProcess.PortProblem("127.0.0.1", 18123);
        Assert.NotNull(problem);
        Assert.Contains("llama-server", problem);

        var t0 = DateTime.Now;
        await s.StopAsync();
        while (s.Status == ServerStatus.Stopping && DateTime.Now - t0 < TimeSpan.FromSeconds(15)) await Task.Delay(100);
        var took = DateTime.Now - t0;
        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "easymodels-live-log.txt"), s.LogSnapshot());

        Assert.Equal(ServerStatus.Stopped, s.Status);
        Assert.True(took < TimeSpan.FromSeconds(5), $"Stop took {took.TotalSeconds:0.0} s, so Ctrl+C did not work");
        Assert.DoesNotContain(s.LogSnapshot(), l => l.Contains("Did not stop within"));
        lock (statuses) Assert.Contains(ServerStatus.Ready, statuses);
        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "easymodels-live-log.txt"), s.LogSnapshot());
    }
}
