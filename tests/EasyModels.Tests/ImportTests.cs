using EasyModels.Models;
using EasyModels.Services;

namespace EasyModels.Tests;

/// <summary>PLAN 4.3 and Appendix A: every owner command imports and rebuilds to the same flags.</summary>
public class ImportTests
{
    static string[] A => StarterPresets.Commands;

    public static TheoryData<string> AppendixA => new(StarterPresets.Commands);

    static readonly List<Engine> Engines =
    [
        new() { Id = "b9992", Kind = EngineKind.LlamaCpp, Name = "llama.cpp b9992", ExePath = @"C:\llama-b9992\llama-server.exe" },
        new() { Id = "main", Kind = EngineKind.LlamaCpp, Name = "llama.cpp", ExePath = @"C:\llama\llama-server.exe" },
        new() { Id = "strata", Kind = EngineKind.Strata, Name = "Strata", ExePath = @"C:\Strata\bin\strata.cmd" },
    ];

    static readonly CommandBuilder.Options NoMetrics = new() { AddMetrics = false, GetEnv = _ => "secret" };

    /// <summary>Flags with their values, sorted, so two commands compare equal whatever the flag order.</summary>
    static List<string> Groups(IEnumerable<string> args)
    {
        var groups = new List<string>();
        foreach (var a in args)
        {
            if (groups.Count == 0 || (a.StartsWith('-') && !double.TryParse(a, out _))) groups.Add(a);
            else groups[^1] += " " + a;
        }
        groups.Sort(StringComparer.Ordinal);
        return groups;
    }

    [Theory]
    [MemberData(nameof(AppendixA))]
    public void Appendix_A_round_trips_to_the_same_flags(string command)
    {
        var r = CommandImporter.Import(command, Engines);
        Assert.Equal("", r.Preset.Kind == EngineKind.Strata ? r.Preset.Strata.Extra : r.Preset.Llama.Extra); // every flag understood
        Assert.NotNull(r.Engine);

        var built = CommandBuilder.Build(r.Preset, r.Engine, NoMetrics);
        Assert.Equal(Groups(CommandLine.Split(command).Skip(1)), Groups(built.Args));
        Assert.Empty(built.Warnings);
    }

    [Fact]
    public void Qwen_chat_command_fills_the_form()
    {
        var p = CommandImporter.Import(A[0], Engines).Preset;
        Assert.Equal(EngineKind.LlamaCpp, p.Kind);
        Assert.Equal(@"C:\llama\models\qwen3.5-9b\Qwen3.5-9B-Q6_K.gguf", p.ModelPath);
        Assert.Equal("Qwen3.5-9B-Q6_K", p.Name);
        var s = p.Llama;
        Assert.Equal(65536, s.Context);
        Assert.Equal(GpuMode.All, s.GpuMode);
        Assert.Equal("on", s.FlashAttn);
        Assert.Equal(("q8_0", "q8_0"), (s.CacheK, s.CacheV));
        Assert.Equal((2048, 512), (s.Batch, s.UBatch));
        Assert.True(s.Jinja);
        Assert.Equal("off", s.Reasoning);
        Assert.Equal(("127.0.0.1", 8080), (s.Host, s.Port));
        Assert.Null(s.Parallel);
        Assert.Null(s.Temp);
    }

    [Fact]
    public void Judge_command_uses_fit_and_matches_engine_by_path()
    {
        var r = CommandImporter.Import(A[4], Engines);
        Assert.Equal("main", r.Engine!.Id); // C:/llama/llama-server.exe is the C:\llama engine
        Assert.Equal(GpuMode.Fit, r.Preset.Llama.GpuMode);
        Assert.Equal("0", r.Preset.Llama.Temp);
        Assert.Equal(1, r.Preset.Llama.Parallel);
        Assert.Equal(8081, r.Preset.Llama.Port);
        Assert.Empty(r.Notes);
    }

    [Fact]
    public void Bare_llama_server_prefers_the_C_llama_build()
    {
        var r = CommandImporter.Import(A[0], Engines);
        Assert.Equal("main", r.Engine!.Id);
    }

    [Fact]
    public void Strata_custom_label_becomes_the_name()
    {
        var r = CommandImporter.Import(A[7], Engines);
        Assert.Equal(EngineKind.Strata, r.Preset.Kind);
        Assert.Equal("qwen4-compact-custom", r.Preset.Name);
        Assert.Equal("strata", r.Engine!.Id);
        Assert.Equal("LLAMA_API_KEY", r.Preset.Strata.ApiKeyEnv);
        Assert.Equal(32768, r.Preset.ContextTokens);
    }

    [Fact]
    public void Unknown_flags_are_kept_with_their_values()
    {
        var r = CommandImporter.Import(
            @"llama-server -m ""C:\my models\a.gguf"" --mlock --rope-scale 2 -sm row --no-mmap -c 4096 --seed -1", Engines);
        Assert.Equal(@"C:\my models\a.gguf", r.Preset.ModelPath);
        Assert.Equal("--mlock --rope-scale 2 -sm row --no-mmap --seed -1", r.Preset.Llama.Extra);
        Assert.Equal(4096, r.Preset.Llama.Context);
        var built = CommandBuilder.Build(r.Preset, r.Engine, NoMetrics);
        Assert.Equal(Groups(CommandLine.Split("-m x --mlock --rope-scale 2 -sm row --no-mmap -c 4096 --seed -1")).Count, Groups(built.Args).Count);
    }

    [Fact]
    public void Api_key_in_a_pasted_command_is_never_stored()
    {
        var r = CommandImporter.Import("llama-server -m a.gguf --api-key sk-very-secret --port 8080", Engines);
        Assert.DoesNotContain("sk-very-secret", System.Text.Json.JsonSerializer.Serialize(r.Preset));
        Assert.Contains(r.Notes, n => n.Contains("API key"));
    }

    [Fact]
    public void Preview_masks_the_key_and_launch_reveals_it()
    {
        var p = new Preset { Kind = EngineKind.LlamaCpp, ModelPath = "a.gguf" };
        p.Llama.ApiKeyEnv = "MY_KEY";
        var env = (string n) => n == "MY_KEY" ? "abc123" : null;
        var preview = CommandBuilder.Build(p, Engines[1], new() { GetEnv = env });
        Assert.Contains("--api-key " + CommandBuilder.Mask, preview.Display);
        Assert.DoesNotContain("abc123", preview.Display);
        var launch = CommandBuilder.Build(p, Engines[1], new() { GetEnv = env, RevealSecrets = true });
        Assert.Contains("abc123", launch.Args);
    }

    [Fact]
    public void Metrics_and_strata_switches_are_added()
    {
        var p = new Preset { Kind = EngineKind.LlamaCpp, ModelPath = "a.gguf" };
        Assert.Contains("--metrics", CommandBuilder.Build(p, Engines[1]).Args);
        var s = new Preset { Kind = EngineKind.Strata, ModelPath = "x.strata" };
        var args = CommandBuilder.Build(s, Engines[2]).Args;
        Assert.Equal("launch", args[0]);
        Assert.Equal(["--yes", "--no-tui"], args[^2..]);
    }

    [Theory]
    [InlineData("& \"C:\\llama\\llama-server.exe\" -m a.gguf `\n  -c 4096", 5)]
    [InlineData("llama-server -m a.gguf ^\r\n -c 4096", 5)]
    [InlineData("PS C:\\Users\\me> llama-server -m 'C:\\x y\\a.gguf'", 3)]
    public void Pasted_shell_noise_is_ignored(string text, int count)
    {
        var t = CommandLine.Split(text);
        Assert.Equal(count, t.Count);
        Assert.EndsWith("llama-server" + (t[0].EndsWith(".exe") ? ".exe" : ""), t[0]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("python serve.py --port 8080")]
    [InlineData("strata connect opencode")]
    public void Other_commands_are_refused_in_plain_words(string text) =>
        Assert.Throws<CommandImporter.ImportException>(() => CommandImporter.Import(text, Engines));

    [Fact]
    public void Starter_presets_only_for_models_on_this_pc()
    {
        var some = StarterPresets.ForThisPc(Engines, f => f.Contains("glm") || f.Contains("qwen4-strata"));
        Assert.Equal(["GLM-4.7-Flash-UD-Q4_K_XL (judge)", "Qwen4-35B-A3B-Compact"], some.Select(p => p.Name));
        Assert.Empty(StarterPresets.ForThisPc(Engines, _ => false));
    }

    [Fact]
    public void Presets_save_and_load()
    {
        var path = Path.Combine(Path.GetTempPath(), "easymodels-test-" + Guid.NewGuid().ToString("N"), "presets.json");
        var store = new PresetStore(path);
        var p = CommandImporter.Import(A[6], Engines).Preset;
        store.Save([p]);
        var back = Assert.Single(store.Load());
        Assert.Equal(p.Id, back.Id);
        Assert.Equal(p.Strata.Context, back.Strata.Context);
        Assert.Equal(EngineKind.Strata, back.Kind);
    }
}

public class EditorTests
{
    static readonly List<Engine> Engines =
    [
        new() { Id = "main", Kind = EngineKind.LlamaCpp, Name = "llama.cpp", ExePath = @"C:\llama\llama-server.exe" },
        new() { Id = "strata", Kind = EngineKind.Strata, Name = "Strata", ExePath = @"C:\Strata\bin\strata.cmd" },
    ];

    [Fact]
    public void Editor_preview_matches_the_builder_and_unusual_values_stay_selectable()
    {
        var r = CommandImporter.Import(@"strata launch --model compact --context 48k --vision off", Engines);
        var ed = new EasyModels.ViewModels.PresetEditorViewModel(r.Preset, true, Engines, @"C:\llama\models");
        Assert.Contains("48k", ed.StrataContextChoices);
        Assert.Equal("48k", ed.StrataContext);
        Assert.Contains("--context 48k", ed.Preview);
        Assert.True(ed.CanSave);
    }

    [Fact]
    public void Editor_rejects_bad_numbers_and_switches_form_with_engine()
    {
        var r = CommandImporter.Import(StarterPresets.Commands[0], Engines);
        var ed = new EasyModels.ViewModels.PresetEditorViewModel(r.Preset, true, Engines, @"C:\llama\models");
        ed.ContextText = "lots";
        Assert.False(ed.CanSave);
        ed.ContextText = "131072";
        Assert.Equal(5, ed.ContextStop); // the 128K stop
        Assert.True(ed.CanSave);
        ed.ContextStop = 2;
        Assert.Equal("16384", ed.ContextText);

        ed.SelectedEngine = Engines[1];
        Assert.True(ed.IsStrata);
        Assert.StartsWith(@"C:\Strata\bin\strata.cmd launch", ed.Preview);
        ed.LlamaPortText = "not a port"; // the hidden llama form does not block saving
        Assert.True(ed.CanSave);
    }

    [Fact]
    public void Save_as_new_gets_a_new_id_and_save_keeps_it()
    {
        var p = CommandImporter.Import(StarterPresets.Commands[0], Engines).Preset;
        var ed = new EasyModels.ViewModels.PresetEditorViewModel(p, false, Engines, @"C:\llama\models");
        (Preset, bool)? got = null;
        ed.Saved += (x, n) => got = (x, n);
        ed.SaveCommand.Execute(null);
        Assert.Equal(p.Id, got!.Value.Item1.Id);
        Assert.False(got.Value.Item2);
        ed.SaveAsNewCommand.Execute(null);
        Assert.NotEqual(p.Id, got!.Value.Item1.Id);
        Assert.True(got.Value.Item2);
    }
}
