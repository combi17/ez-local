using EasyModels.Models;
using EasyModels.Services;

namespace EasyModels.Tests;

public class SettingsTests
{
    static string TempFile() => Path.Combine(Path.GetTempPath(), "easymodels-test-" + Guid.NewGuid().ToString("N"), "settings.json");

    [Fact]
    public void Missing_file_gives_defaults()
    {
        var s = new SettingsStore(TempFile()).Load();
        Assert.Empty(s.Engines);
        Assert.Equal(@"C:\llama\models", s.ModelsFolder);
        Assert.True(s.ProxyEnabled);
    }

    [Fact]
    public void Save_then_load_round_trips()
    {
        var store = new SettingsStore(TempFile());
        var e = new Engine { Kind = EngineKind.Strata, Name = "Strata", ExePath = @"C:\x\strata.cmd" };
        store.Save(new AppSettings { Engines = [e], ModelsFolder = @"D:\models", ProxyEnabled = false });

        var back = store.Load();
        Assert.Single(back.Engines);
        Assert.Equal(e.Id, back.Engines[0].Id);
        Assert.Equal(EngineKind.Strata, back.Engines[0].Kind);
        Assert.Equal(@"D:\models", back.ModelsFolder);
        Assert.False(back.ProxyEnabled);
        Assert.Contains("\"Strata\"", File.ReadAllText(store.FilePath)); // kind stored as text, not a number
    }

    [Fact]
    public void Broken_file_is_kept_aside_and_gives_defaults()
    {
        var path = TempFile();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ not json");
        var s = new SettingsStore(path).Load();
        Assert.Empty(s.Engines);
        Assert.True(File.Exists(path + ".bad"));
    }

    [Theory]
    [InlineData(@"C:\llama\llama-server.exe", "llama.cpp")]
    [InlineData(@"C:\llama-b9992\llama-server.exe", "llama.cpp b9992")]
    [InlineData(@"C:\llama-staging-b13171\llama-server.exe", "llama.cpp staging b13171")]
    [InlineData(@"D:\llamampere\llama-server.exe", "llama.cpp mpere")]
    [InlineData(@"D:\ampere-fork\llama-server.exe", "ampere fork")]
    public void Suggested_names(string path, string expected) =>
        Assert.Equal(expected, EngineProbe.SuggestName(EngineKind.LlamaCpp, path));

    [Fact]
    public void Version_line_skips_gpu_lines()
    {
        var text = "ggml_cuda_init: found 1 CUDA devices:\n  Device 0: NVIDIA GeForce RTX 4070 SUPER\nversion: 13171 (88405c1af)\nbuilt with Clang\n";
        Assert.Equal("version: 13171 (88405c1af)", EngineProbe.PickVersionLine(text));
        Assert.StartsWith("strata 0.2.30", EngineProbe.PickVersionLine("strata 0.2.30 (build 0.1.79; python 3.12)\n"));
    }
}
