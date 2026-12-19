using System.ComponentModel;
using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyModels.Models;
using EasyModels.Services;
using Microsoft.Win32;

namespace EasyModels.ViewModels;

/// <summary>
/// Preset editor (PLAN 7.2): engine picker, the form for that engine kind, and a live command preview.
/// Works on a copy; nothing is stored until Save.
/// </summary>
public partial class PresetEditorViewModel : ObservableObject
{
    public const string Default = "default";

    // Choices, checked against llama-server b13171 and strata launch 0.2.30 --help.
    public static IReadOnlyList<string> OnOffAuto { get; } = [Default, "on", "off", "auto"];
    public static IReadOnlyList<string> OnOff { get; } = [Default, "on", "off"];
    public static IReadOnlyList<string> CacheTypes { get; } = [Default, "f16", "q8_0", "q4_0", "bf16", "q4_1", "q5_0", "q5_1", "iq4_nl", "f32"];
    public static IReadOnlyList<GpuMode> GpuModes { get; } = [GpuMode.Default, GpuMode.All, GpuMode.Fit, GpuMode.Custom];
    public static IReadOnlyList<string> StrataContexts { get; } = [Default, "8k", "16k", "32k", "64k", "128k", "256k"];
    public static IReadOnlyList<string> Visions { get; } = [Default, "off", "on", "gpu", "cpu"];
    public static IReadOnlyList<string> Tunes { get; } = [Default, "skip", "quick", "thorough"];
    public static IReadOnlyList<string> Efforts { get; } = [Default, "off", "low", "high", "xhigh"];
    public static IReadOnlyList<string> Accesses { get; } = [Default, "local", "lan", "address", "cloudflare", "tailscale"];

    /// <summary>Slider stops for the context size: 4K … 256K.</summary>
    static readonly int[] ContextStops = [4096, 8192, 16384, 32768, 65536, 131072, 262144];

    readonly Preset _preset;
    readonly string _modelsFolder;
    bool _syncing;

    // Each dropdown offers its usual values plus the preset's own value if it is something else (e.g. --context 48k).
    public IReadOnlyList<string> FlashAttnChoices { get; }
    public IReadOnlyList<string> CacheKChoices { get; }
    public IReadOnlyList<string> CacheVChoices { get; }
    public IReadOnlyList<string> JinjaChoices { get; }
    public IReadOnlyList<string> ReasoningChoices { get; }
    public IReadOnlyList<string> StrataContextChoices { get; }
    public IReadOnlyList<string> VisionChoices { get; }
    public IReadOnlyList<string> TuneChoices { get; }
    public IReadOnlyList<string> MtpChoices { get; }
    public IReadOnlyList<string> ThinkingChoices { get; }
    public IReadOnlyList<string> EffortChoices { get; }
    public IReadOnlyList<string> AccessChoices { get; }

    public bool IsNew { get; }
    public string Title => IsNew ? "New preset" : "Edit preset";
    public IReadOnlyList<Engine> Engines { get; }
    public IReadOnlyList<string> Notes { get; }
    public bool HasNotes => Notes.Count > 0;

    /// <summary>Raised with the edited preset and whether it should be stored as a new one.</summary>
    public event Action<Preset, bool>? Saved;
    public event Action? Closed;

    public PresetEditorViewModel(Preset preset, bool isNew, IReadOnlyList<Engine> engines, string modelsFolder,
                                 IReadOnlyList<string>? notes = null)
    {
        _preset = preset.Clone();
        IsNew = isNew;
        Engines = engines;
        _modelsFolder = modelsFolder;
        Notes = notes ?? [];
        _syncing = true;

        _name = _preset.Name;
        _selectedEngine = engines.FirstOrDefault(e => e.Id == _preset.EngineId);
        _kind = _selectedEngine?.Kind ?? _preset.Kind;
        _modelPath = _preset.ModelPath;

        var l = _preset.Llama;
        _contextText = Num(l.Context);
        _contextStop = NearestStop(l.Context);
        _gpuMode = l.GpuMode;
        _gpuLayersText = l.GpuLayers ?? "";
        _flashAttn = l.FlashAttn ?? Default;
        _cacheK = l.CacheK ?? Default;
        _cacheV = l.CacheV ?? Default;
        _batchText = Num(l.Batch);
        _uBatchText = Num(l.UBatch);
        _llamaParallelText = Num(l.Parallel);
        _jinja = l.Jinja switch { true => "on", false => "off", null => Default };
        _reasoning = l.Reasoning ?? Default;
        _tempText = l.Temp ?? "";
        _host = l.Host ?? "";
        _llamaPortText = Num(l.Port);
        _llamaApiKeyEnv = l.ApiKeyEnv ?? "";
        _llamaExtra = l.Extra;

        var s = _preset.Strata;
        _strataModel = s.Model ?? "";
        _family = s.Family ?? "";
        _customLabel = s.CustomLabel ?? "";
        _strataContext = s.Context ?? Default;
        _vision = s.Vision ?? Default;
        _strataParallelText = Num(s.Parallel);
        _tune = s.Tune ?? Default;
        _mtp = s.Mtp ?? Default;
        _thinking = s.Thinking ?? Default;
        _effort = s.Effort ?? Default;
        _access = s.Access ?? Default;
        _strataPortText = Num(s.Port);
        _strataApiKeyEnv = s.ApiKeyEnv ?? "";
        _strataExtra = s.Extra;

        FlashAttnChoices = WithCurrent(OnOffAuto, _flashAttn);
        CacheKChoices = WithCurrent(CacheTypes, _cacheK);
        CacheVChoices = WithCurrent(CacheTypes, _cacheV);
        JinjaChoices = WithCurrent(OnOff, _jinja);
        ReasoningChoices = WithCurrent(OnOffAuto, _reasoning);
        StrataContextChoices = WithCurrent(StrataContexts, _strataContext);
        VisionChoices = WithCurrent(Visions, _vision);
        TuneChoices = WithCurrent(Tunes, _tune);
        MtpChoices = WithCurrent(OnOffAuto, _mtp);
        ThinkingChoices = WithCurrent(OnOff, _thinking);
        EffortChoices = WithCurrent(Efforts, _effort);
        AccessChoices = WithCurrent(Accesses, _access);

        _syncing = false;
        PropertyChanged += OnAnyChange;
        Refresh();
    }

    // ------------------------------------------------------------ top fields

    [ObservableProperty] private string _name;
    [ObservableProperty] private Engine? _selectedEngine;
    [ObservableProperty] private EngineKind _kind;
    [ObservableProperty] private string _modelPath;

    public bool IsLlama => Kind == EngineKind.LlamaCpp;
    public bool IsStrata => Kind == EngineKind.Strata;
    public bool EngineMissing => SelectedEngine is null;
    public string ModelLabel => IsStrata ? "Model pack (.strata), optional when Model is set" : "Model file (.gguf)";

    partial void OnSelectedEngineChanged(Engine? value)
    {
        if (value is not null) Kind = value.Kind;
        OnPropertyChanged(nameof(EngineMissing));
    }

    partial void OnKindChanged(EngineKind value)
    {
        OnPropertyChanged(nameof(IsLlama));
        OnPropertyChanged(nameof(IsStrata));
        OnPropertyChanged(nameof(ModelLabel));
    }

    // ------------------------------------------------------------ llama.cpp form

    [ObservableProperty] private string _contextText;
    [ObservableProperty] private int _contextStop;
    [ObservableProperty] private GpuMode _gpuMode;
    [ObservableProperty] private string _gpuLayersText;
    [ObservableProperty] private string _flashAttn;
    [ObservableProperty] private string _cacheK;
    [ObservableProperty] private string _cacheV;
    [ObservableProperty] private string _batchText;
    [ObservableProperty] private string _uBatchText;
    [ObservableProperty] private string _llamaParallelText;
    [ObservableProperty] private string _jinja;
    [ObservableProperty] private string _reasoning;
    [ObservableProperty] private string _tempText;
    [ObservableProperty] private string _host;
    [ObservableProperty] private string _llamaPortText;
    [ObservableProperty] private string _llamaApiKeyEnv;
    [ObservableProperty] private string _llamaExtra;

    public bool IsCustomGpu => GpuMode == GpuMode.Custom;
    public string ContextStopLabel => ContextStops[ContextStop] / 1024 + "K";
    public int ContextStopMax => ContextStops.Length - 1;

    partial void OnGpuModeChanged(GpuMode value) => OnPropertyChanged(nameof(IsCustomGpu));

    partial void OnContextStopChanged(int value)
    {
        OnPropertyChanged(nameof(ContextStopLabel));
        if (_syncing) return;
        _syncing = true;
        ContextText = ContextStops[Math.Clamp(value, 0, ContextStops.Length - 1)].ToString(CultureInfo.InvariantCulture);
        _syncing = false;
    }

    partial void OnContextTextChanged(string value)
    {
        if (_syncing) return;
        if (!int.TryParse(value, out var n)) return;
        _syncing = true;
        ContextStop = NearestStop(n);
        _syncing = false;
    }

    // ------------------------------------------------------------ strata form

    [ObservableProperty] private string _strataModel;
    [ObservableProperty] private string _family;
    [ObservableProperty] private string _customLabel;
    [ObservableProperty] private string _strataContext;
    [ObservableProperty] private string _vision;
    [ObservableProperty] private string _strataParallelText;
    [ObservableProperty] private string _tune;
    [ObservableProperty] private string _mtp;
    [ObservableProperty] private string _thinking;
    [ObservableProperty] private string _effort;
    [ObservableProperty] private string _access;
    [ObservableProperty] private string _strataPortText;
    [ObservableProperty] private string _strataApiKeyEnv;
    [ObservableProperty] private string _strataExtra;

    // ------------------------------------------------------------ preview and validation

    [ObservableProperty] private string _preview = "";
    [ObservableProperty] private string _warnings = "";
    [ObservableProperty] private string _errors = "";
    [ObservableProperty] private bool _copied;

    public bool CanSave => Errors.Length == 0;

    partial void OnErrorsChanged(string value)
    {
        OnPropertyChanged(nameof(CanSave));
        SaveCommand.NotifyCanExecuteChanged();
        SaveAsNewCommand.NotifyCanExecuteChanged();
    }

    static readonly HashSet<string> NotInputs =
        [nameof(Preview), nameof(Warnings), nameof(Errors), nameof(Copied), nameof(CanSave), nameof(ContextStopLabel)];

    void OnAnyChange(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is { } n && NotInputs.Contains(n)) return;
        Refresh();
    }

    void Refresh()
    {
        var errors = new List<string>();
        var p = ToPreset(errors);
        var r = CommandBuilder.Build(p, SelectedEngine);
        Preview = r.Display;
        Warnings = string.Join("\n", r.Warnings);
        if (string.IsNullOrWhiteSpace(Name)) errors.Insert(0, "Give the preset a name.");
        Errors = string.Join("\n", errors);
        Copied = false;
        ScheduleFit(errors.Count == 0 ? p : null);
    }

    // Fit check (PLAN step 11): runs 800 ms after the last change, so typing does not start a check per key.
    [ObservableProperty] private FitLevel _fitLevel;
    [ObservableProperty] private string _fitText = "";
    int _fitVersion;

    async void ScheduleFit(Preset? p)
    {
        var version = ++_fitVersion;
        if (p is null || p.Kind != EngineKind.LlamaCpp) { FitText = ""; return; }
        await Task.Delay(800);
        if (version != _fitVersion) return;
        FitText = "Checking whether it fits…";
        FitLevel = FitLevel.Unknown;
        var engine = SelectedEngine;
        var available = await VramBudget.AvailableAsync();
        var r = await Task.Run(() => FitCheck.CheckAsync(p, engine, available));
        if (version != _fitVersion) return;
        FitLevel = r.Level;
        FitText = r.Level == FitLevel.Unknown ? r.Detail : $"{char.ToUpper(r.Label[0])}{r.Label[1..]}. {r.Detail}";
    }

    /// <summary>The form's values as a preset. Text that is not a valid number is reported in errors.</summary>
    Preset ToPreset(List<string> errors)
    {
        var p = _preset.Clone();
        p.Name = Name.Trim();
        p.EngineId = SelectedEngine?.Id ?? _preset.EngineId;
        p.Kind = Kind;
        p.ModelPath = ModelPath.Trim().Trim('"');

        // Each form reports errors only while it is the one in use.
        var le = Kind == EngineKind.LlamaCpp ? errors : new List<string>();
        var se = Kind == EngineKind.Strata ? errors : new List<string>();

        var l = p.Llama;
        l.Context = Int(ContextText, "Context size", le);
        l.GpuMode = GpuMode;
        l.GpuLayers = GpuMode == GpuMode.Custom ? Text(GpuLayersText) : null;
        if (GpuMode == GpuMode.Custom && l.GpuLayers is { } g && !int.TryParse(g, out _) && g is not ("auto" or "all"))
            le.Add("GPU layers must be a number, auto or all.");
        l.FlashAttn = Choice(FlashAttn);
        l.CacheK = Choice(CacheK);
        l.CacheV = Choice(CacheV);
        l.Batch = Int(BatchText, "Batch size", le);
        l.UBatch = Int(UBatchText, "Micro-batch size", le);
        l.Parallel = Int(LlamaParallelText, "Parallel slots", le);
        l.Jinja = Choice(Jinja) switch { "on" => true, "off" => false, _ => null };
        l.Reasoning = Choice(Reasoning);
        l.Temp = Text(TempText);
        if (l.Temp is { } t && !double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            le.Add("Temperature must be a number such as 0 or 0.7.");
        l.Host = Text(Host);
        l.Port = Port(LlamaPortText, le);
        l.ApiKeyEnv = Text(LlamaApiKeyEnv);
        l.Extra = LlamaExtra.Trim();

        var s = p.Strata;
        s.Model = Text(StrataModel);
        s.Family = Text(Family);
        s.CustomLabel = Text(CustomLabel);
        s.Context = Choice(StrataContext);
        s.Vision = Choice(Vision);
        s.Parallel = Int(StrataParallelText, "Parallel", se);
        s.Tune = Choice(Tune);
        s.Mtp = Choice(Mtp);
        s.Thinking = Choice(Thinking);
        s.Effort = Choice(Effort);
        s.Access = Choice(Access);
        s.Port = Port(StrataPortText, se);
        s.ApiKeyEnv = Text(StrataApiKeyEnv);
        s.Extra = StrataExtra.Trim();

        return p;
    }

    // ------------------------------------------------------------ commands

    [RelayCommand]
    void BrowseModel()
    {
        var dlg = new OpenFileDialog
        {
            Title = IsStrata ? "Choose a Strata model pack" : "Choose a model file",
            Filter = IsStrata
                ? "Strata packs (*.strata)|*.strata|GGUF models (*.gguf)|*.gguf|All files (*.*)|*.*"
                : "GGUF models (*.gguf)|*.gguf|All files (*.*)|*.*",
        };
        var current = ModelPath.Trim().Trim('"').Replace('/', '\\');
        if (File.Exists(current)) dlg.InitialDirectory = Path.GetDirectoryName(current);
        else if (Directory.Exists(_modelsFolder)) dlg.InitialDirectory = _modelsFolder;
        if (dlg.ShowDialog() != true) return;
        ModelPath = dlg.FileName;
        if (string.IsNullOrWhiteSpace(Name)) Name = Path.GetFileNameWithoutExtension(dlg.FileName);
    }

    [RelayCommand]
    void CopyCommand()
    {
        try
        {
            Clipboard.SetText(Preview);
            Copied = true;
        }
        catch (Exception) { /* clipboard busy: nothing to do */ }
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    void Save() => Finish(asNew: IsNew);

    [RelayCommand(CanExecute = nameof(CanSave))]
    void SaveAsNew() => Finish(asNew: true);

    [RelayCommand]
    void Cancel() => Closed?.Invoke();

    void Finish(bool asNew)
    {
        var errors = new List<string>();
        var p = ToPreset(errors);
        if (errors.Count > 0 || string.IsNullOrWhiteSpace(p.Name)) return;
        if (asNew)
        {
            p.Id = Guid.NewGuid().ToString("N")[..8];
            p.Created = DateTime.UtcNow;
        }
        p.Updated = DateTime.UtcNow;
        Saved?.Invoke(p, asNew);
    }

    // ------------------------------------------------------------ helpers

    static IReadOnlyList<string> WithCurrent(IReadOnlyList<string> list, string current) =>
        list.Contains(current) ? list : [.. list, current];

    static string Num(int? v) => v?.ToString(CultureInfo.InvariantCulture) ?? "";
    static string? Text(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    static string? Choice(string s) => s == Default || string.IsNullOrWhiteSpace(s) ? null : s;

    static int? Int(string s, string label, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0) return n;
        errors.Add($"{label} must be a whole number.");
        return null;
    }

    static int? Port(string s, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (int.TryParse(s.Trim(), out var n) && n is > 0 and < 65536) return n;
        errors.Add("Port must be a number from 1 to 65535.");
        return null;
    }

    static int NearestStop(int? tokens)
    {
        if (tokens is not { } t || t <= 0) return 4; // 64K, the owner's usual
        var best = 0;
        for (int i = 1; i < ContextStops.Length; i++)
            if (Math.Abs(Math.Log2(ContextStops[i]) - Math.Log2(t)) < Math.Abs(Math.Log2(ContextStops[best]) - Math.Log2(t)))
                best = i;
        return best;
    }
}
