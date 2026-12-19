using EasyModels.Models;
using EasyModels.Services;

namespace EasyModels.Tests;

/// <summary>PLAN step 12a: first-start setup, folder scanning and smart preset defaults.</summary>
public class SetupTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "ezlocal-setup-" + Guid.NewGuid().ToString("N"));

    public SetupTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (Exception) { }
    }

    string Touch(string relativePath, int bytes)
    {
        var full = Path.Combine(_dir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, new byte[bytes]);
        return full;
    }

    [Fact]
    public void Scan_finds_gguf_and_strata_skips_mmproj_and_combines_shards()
    {
        var single = Touch(@"qwen\Qwen3.5-9B-Q6_K.gguf", 4096);
        Touch(@"qwen\mmproj-BF16.gguf", 1024);
        Touch(@"qwen\Qwen-MMPROJ-f16.gguf", 1024);
        var shard1 = Touch(@"big\BigModel-00001-of-00003.gguf", 2000);
        Touch(@"big\BigModel-00002-of-00003.gguf", 2000);
        Touch(@"big\BigModel-00003-of-00003.gguf", 1500);
        var strata = Touch(@"strata\Qwen4-Compact.strata", 3000);
        Touch(@"notes\readme.txt", 100);

        var all = ModelScanner.Scan(_dir, includeGguf: true, includeStrata: true);
        Assert.Equal(3, all.Count);

        var q = Assert.Single(all, m => m.FullPath == single);
        Assert.Equal("Qwen3.5-9B-Q6_K", q.DisplayName);
        Assert.Equal(EngineKind.LlamaCpp, q.Kind);
        Assert.Equal(4096, q.SizeBytes);

        var b = Assert.Single(all, m => m.FullPath == shard1);
        Assert.Equal("BigModel", b.DisplayName);
        Assert.Equal(5500, b.SizeBytes); // sum of all 3 shards

        var s = Assert.Single(all, m => m.FullPath == strata);
        Assert.Equal("Qwen4-Compact", s.DisplayName);
        Assert.Equal(EngineKind.Strata, s.Kind);
        Assert.Equal(3000, s.SizeBytes);

        // Filtering by kind
        Assert.Equal(2, ModelScanner.Scan(_dir, includeGguf: true, includeStrata: false).Count);
        Assert.Single(ModelScanner.Scan(_dir, includeGguf: false, includeStrata: true));
    }

    [Fact]
    public void FindUnconfigured_excludes_already_configured_presets()
    {
        var a = Touch(@"a\ModelA.gguf", 2048);
        var b = Touch(@"b\ModelB.gguf", 2048);

        var existing = new List<Preset>
        {
            new() { Name = "A", Kind = EngineKind.LlamaCpp, ModelPath = a.Replace('\\', '/') },
        };

        var unconfigured = ModelScanner.FindUnconfigured(_dir, existing);
        var only = Assert.Single(unconfigured);
        Assert.Equal(b, only.FullPath);
    }

    [Fact]
    public void ChooseContext_caps_by_file_context_and_vram_budget()
    {
        // Synthetic 32-layer model, 8 KV heads, 128 head dim (~64 MiB per 1K ctx at q8_0 -> ~2 GiB at 32K, ~4 GiB at 64K)
        var info = new GgufReader.Info { Architecture = "llama", FileBytes = 6L * 1024 * 1024 * 1024 };
        info.Values["llama.context_length"] = 131072L;
        info.Values["llama.block_count"] = 32L;
        info.Values["llama.attention.head_count_kv"] = 8L;
        info.Values["llama.attention.key_length"] = 128L;
        info.Values["llama.attention.value_length"] = 128L;

        // With 16 GB free VRAM (budget ~14.4 GB): 6 GB model + ~4.4 GB KV at 64K + 0.75 GB overhead ≈ 11.2 GB -> 65536 fits!
        Assert.Equal(65536, ModelScanner.ChooseContext(info, info.FileBytes, availableVramMiB: 16384));

        // With 10 GB free VRAM (budget ~9 GB): 6 GB model + 0.75 GB overhead leaves ~2.25 GB -> 32768 fits, 65536 does not.
        Assert.Equal(32768, ModelScanner.ChooseContext(info, info.FileBytes, availableVramMiB: 10240));

        // Model whose own context_length is 8192 is never given more than 8192.
        info.Values["llama.context_length"] = 8192L;
        Assert.Equal(8192, ModelScanner.ChooseContext(info, info.FileBytes, availableVramMiB: 24576));
    }

    [Fact]
    public void BuildPreset_uses_plan_12a_defaults_and_unique_names()
    {
        var file = Touch(@"test\MyModel.gguf", 1024);
        var scanned = new ScannedModel(file, "MyModel.gguf", "MyModel", EngineKind.LlamaCpp, 1024, 32768);
        var engine = new Engine { Id = "eng1", Kind = EngineKind.LlamaCpp, Name = "llama.cpp", ExePath = @"C:\llama\llama-server.exe" };

        var p = ModelScanner.BuildPreset(scanned, engine, availableVramMiB: 12000, existingNames: ["MyModel"]);
        Assert.Equal("MyModel (2)", p.Name);
        Assert.Equal("eng1", p.EngineId);
        Assert.Equal(GpuMode.Fit, p.Llama.GpuMode);
        Assert.Equal("on", p.Llama.FlashAttn);
        Assert.NotNull(p.Llama.Context);
    }

    [Fact]
    public void Settings_round_trips_default_engine_and_setup_completed()
    {
        var path = Path.Combine(_dir, "settings.json");
        var store = new SettingsStore(path);
        var e = new Engine { Kind = EngineKind.LlamaCpp, Name = "llama.cpp", ExePath = @"C:\llama\llama-server.exe" };
        store.Save(new AppSettings
        {
            Engines = [e],
            DefaultEngineId = e.Id,
            SetupCompleted = true,
        });

        var back = store.Load();
        Assert.Equal(e.Id, back.DefaultEngineId);
        Assert.True(back.SetupCompleted);
    }
}
