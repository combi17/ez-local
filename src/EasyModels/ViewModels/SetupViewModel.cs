using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyModels.Models;
using EasyModels.Services;
using Microsoft.Win32;

namespace EasyModels.ViewModels;

public enum SetupEngineChoice { LlamaCpp, Strata, Both }

/// <summary>
/// First-start guided setup (PLAN step 12a):
/// 1. Engine choice & auto-detection (sets default engine)
/// 2. Models folder (optional / skippable)
/// 3. Auto-detected models with size and fit tag
/// 4. Import existing commands
/// </summary>
public partial class SetupViewModel : ObservableObject
{
    readonly SettingsViewModel _settings;
    readonly ModelsViewModel _models;

    public event Action? Completed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStep1), nameof(IsStep2), nameof(IsStep3), nameof(IsStep4), nameof(StepCounter))]
    private int _step = 1;

    public bool IsStep1 => Step == 1;
    public bool IsStep2 => Step == 2;
    public bool IsStep3 => Step == 3;
    public bool IsStep4 => Step == 4;
    public string StepCounter => $"Step {Step} of 4";

    // Step 1: Engine choice
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChoiceLlama), nameof(IsChoiceStrata), nameof(IsChoiceBoth), nameof(ShowLlamaEngines), nameof(ShowStrataEngines))]
    private SetupEngineChoice _engineChoice = SetupEngineChoice.LlamaCpp;

    public bool IsChoiceLlama { get => EngineChoice == SetupEngineChoice.LlamaCpp; set { if (value) EngineChoice = SetupEngineChoice.LlamaCpp; } }
    public bool IsChoiceStrata { get => EngineChoice == SetupEngineChoice.Strata; set { if (value) EngineChoice = SetupEngineChoice.Strata; } }
    public bool IsChoiceBoth { get => EngineChoice == SetupEngineChoice.Both; set { if (value) EngineChoice = SetupEngineChoice.Both; } }
    public bool ShowLlamaEngines => EngineChoice is SetupEngineChoice.LlamaCpp or SetupEngineChoice.Both;
    public bool ShowStrataEngines => EngineChoice is SetupEngineChoice.Strata or SetupEngineChoice.Both;

    public ObservableCollection<Engine> LlamaEngines { get; } = [];
    public ObservableCollection<Engine> StrataEngines { get; } = [];
    public ObservableCollection<Engine> DefaultEngineChoices { get; } = [];

    [ObservableProperty] private Engine? _defaultEngine;
    [ObservableProperty] private string? _step1Notice;
    public bool HasLlamaEngines => LlamaEngines.Count > 0;
    public bool HasStrataEngines => StrataEngines.Count > 0;
    public bool HasMultipleDefaultChoices => DefaultEngineChoices.Count > 1;

    // Step 2: Models folder
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModelsFolderMissing))]
    private string _modelsFolder = "";
    public bool ModelsFolderMissing => !string.IsNullOrWhiteSpace(ModelsFolder) && !Directory.Exists(ModelsFolder);

    // Step 3: Scanned models
    public ObservableCollection<SetupModelItem> FoundModels { get; } = [];
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private string _scanStatus = "";
    public bool HasFoundModels => FoundModels.Count > 0;
    bool _skippedFolder;
    double? _availableVramMiB;
    readonly HashSet<string> _createdModelPaths = new(StringComparer.OrdinalIgnoreCase);

    // Step 4: Import from command
    [ObservableProperty] private string _importText = "";
    [ObservableProperty] private string? _importStatus;
    [ObservableProperty] private string? _importError;
    [ObservableProperty] private int _createdCount;

    public SetupViewModel(SettingsViewModel settings, ModelsViewModel models)
    {
        _settings = settings;
        _models = models;

        // Ensure auto-detected engines are merged into Settings if not already present.
        var detected = EngineProbe.Detect();
        foreach (var e in detected)
            _settings.AddEngineIfMissing(e);

        RefreshEngineLists();

        var hasLlama = LlamaEngines.Count > 0;
        var hasStrata = StrataEngines.Count > 0;
        EngineChoice = (hasLlama, hasStrata) switch
        {
            (true, true) => SetupEngineChoice.Both,
            (false, true) => SetupEngineChoice.Strata,
            _ => SetupEngineChoice.LlamaCpp,
        };
        RebuildDefaultChoices();

        ModelsFolder = Directory.Exists(_settings.ModelsFolder)
            ? _settings.ModelsFolder
            : ModelScanner.DetectModelsFolder(_settings.Current.Engines);
    }

    partial void OnEngineChoiceChanged(SetupEngineChoice value) => RebuildDefaultChoices();

    void RefreshEngineLists()
    {
        LlamaEngines.Clear();
        StrataEngines.Clear();
        foreach (var e in _settings.Current.Engines)
        {
            if (e.Kind == EngineKind.LlamaCpp) LlamaEngines.Add(e);
            else StrataEngines.Add(e);
        }
        OnPropertyChanged(nameof(HasLlamaEngines));
        OnPropertyChanged(nameof(HasStrataEngines));
    }

    void RebuildDefaultChoices()
    {
        var previousId = DefaultEngine?.Id ?? _settings.Current.DefaultEngineId;
        DefaultEngineChoices.Clear();
        if (ShowLlamaEngines)
            foreach (var e in LlamaEngines) DefaultEngineChoices.Add(e);
        if (ShowStrataEngines)
            foreach (var e in StrataEngines) DefaultEngineChoices.Add(e);

        DefaultEngine = DefaultEngineChoices.FirstOrDefault(e => e.Id == previousId)
                        ?? DefaultEngineChoices.FirstOrDefault(e =>
                            string.Equals(e.ExePath, @"C:\llama\llama-server.exe", StringComparison.OrdinalIgnoreCase))
                        ?? DefaultEngineChoices.FirstOrDefault();
        OnPropertyChanged(nameof(HasMultipleDefaultChoices));
    }

    [RelayCommand]
    void BrowseLlamaEngine()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Choose llama-server.exe",
            Filter = "llama-server (*.exe)|*.exe|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        var engine = new Engine
        {
            Kind = EngineKind.LlamaCpp,
            Name = UniqueEngineName(EngineProbe.SuggestName(EngineKind.LlamaCpp, dlg.FileName)),
            ExePath = dlg.FileName,
        };
        _settings.AddEngineIfMissing(engine);
        RefreshEngineLists();
        RebuildDefaultChoices();
        DefaultEngine = LlamaEngines.FirstOrDefault(e => string.Equals(e.ExePath, dlg.FileName, StringComparison.OrdinalIgnoreCase)) ?? DefaultEngine;
        Step1Notice = $"Added {engine.Name}.";
    }

    [RelayCommand]
    void BrowseStrataEngine()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Choose strata.cmd",
            Filter = "Strata (*.cmd;*.bat;*.exe)|*.cmd;*.bat;*.exe|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        var engine = new Engine
        {
            Kind = EngineKind.Strata,
            Name = UniqueEngineName("Strata"),
            ExePath = dlg.FileName,
        };
        _settings.AddEngineIfMissing(engine);
        RefreshEngineLists();
        RebuildDefaultChoices();
        if (EngineChoice == SetupEngineChoice.Strata)
            DefaultEngine = StrataEngines.FirstOrDefault(e => string.Equals(e.ExePath, dlg.FileName, StringComparison.OrdinalIgnoreCase)) ?? DefaultEngine;
        Step1Notice = $"Added {engine.Name}.";
    }

    string UniqueEngineName(string baseName) =>
        ModelScanner.UniqueName(baseName, _settings.Current.Engines.Select(e => e.Name));

    [RelayCommand]
    void BrowseModelsFolder()
    {
        var dlg = new OpenFolderDialog { Title = "Choose the models folder" };
        if (Directory.Exists(ModelsFolder)) dlg.InitialDirectory = ModelsFolder;
        if (dlg.ShowDialog() == true) ModelsFolder = dlg.FolderName;
    }

    [RelayCommand]
    void Step1Next()
    {
        if (DefaultEngine is not null) _settings.SetDefaultEngine(DefaultEngine.Id);
        Step = 2;
    }

    [RelayCommand]
    void Step2Back() => Step = 1;

    [RelayCommand]
    void Step2Skip()
    {
        _skippedFolder = true;
        Step = 4;
    }

    [RelayCommand]
    async Task Step2Next()
    {
        _skippedFolder = false;
        if (!string.IsNullOrWhiteSpace(ModelsFolder))
            _settings.ModelsFolder = ModelsFolder.Trim();
        Step = 3;
        await ScanModelsAsync();
    }

    async Task ScanModelsAsync()
    {
        IsScanning = true;
        FoundModels.Clear();
        OnPropertyChanged(nameof(HasFoundModels));
        ScanStatus = "Scanning models folder…";

        var folder = ModelsFolder.Trim();
        var includeGguf = ShowLlamaEngines;
        var includeStrata = ShowStrataEngines;

        _availableVramMiB = await VramBudget.AvailableAsync();
        var scanned = await Task.Run(() => ModelScanner.Scan(folder, includeGguf, includeStrata));

        var existingPaths = _models.All
            .Select(p => ModelScanner.NormalizePath(p.ModelPath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var llamaEngine = PickEngineFor(EngineKind.LlamaCpp);
        var strataEngine = PickEngineFor(EngineKind.Strata);

        foreach (var m in scanned)
        {
            var already = existingPaths.Contains(ModelScanner.NormalizePath(m.FullPath));
            var engine = m.Kind == EngineKind.LlamaCpp ? llamaEngine : strataEngine;
            var preview = ModelScanner.BuildPreset(m, engine, _availableVramMiB);
            var item = new SetupModelItem(m, preview, already);
            FoundModels.Add(item);
        }

        OnPropertyChanged(nameof(HasFoundModels));
        IsScanning = false;
        ScanStatus = FoundModels.Count == 0
            ? "No models found in this folder. You can still import commands on the next step, or add models later."
            : $"Found {FoundModels.Count} model(s). Checking GPU fit…";

        // Compute fit tags one by one asynchronously so the list appears immediately.
        foreach (var item in FoundModels.ToList())
        {
            if (item.Model.Kind != EngineKind.LlamaCpp) continue;
            var r = await Task.Run(() => FitCheck.CheckAsync(item.Preset, llamaEngine, _availableVramMiB));
            item.SetFit(r);
            if (!item.AlreadySetUp && r.Level == FitLevel.WontFit)
                item.Selected = false;
        }
        if (FoundModels.Count > 0)
            ScanStatus = $"Found {FoundModels.Count} model(s). Tick the ones you want presets for.";
    }

    Engine? PickEngineFor(EngineKind kind)
    {
        if (DefaultEngine is not null && DefaultEngine.Kind == kind) return DefaultEngine;
        return _settings.Current.Engines.FirstOrDefault(e => e.Kind == kind);
    }

    [RelayCommand]
    void SelectAllModels()
    {
        foreach (var m in FoundModels) if (!m.AlreadySetUp) m.Selected = true;
    }

    [RelayCommand]
    void SelectNoModels()
    {
        foreach (var m in FoundModels) m.Selected = false;
    }

    [RelayCommand]
    void Step3Back() => Step = 2;

    [RelayCommand]
    void Step3Next()
    {
        var toAdd = new List<Preset>();
        var existingNames = _models.All.Select(p => p.Name).ToList();
        var llamaEngine = PickEngineFor(EngineKind.LlamaCpp);
        var strataEngine = PickEngineFor(EngineKind.Strata);

        foreach (var item in FoundModels.Where(x => x.Selected && !x.AlreadySetUp))
        {
            var norm = ModelScanner.NormalizePath(item.Model.FullPath);
            if (_createdModelPaths.Contains(norm)) continue;
            var engine = item.Model.Kind == EngineKind.LlamaCpp ? llamaEngine : strataEngine;
            var preset = ModelScanner.BuildPreset(item.Model, engine, _availableVramMiB, existingNames);
            existingNames.Add(preset.Name);
            toAdd.Add(preset);
            _createdModelPaths.Add(norm);
            item.AlreadySetUp = true;
            item.Selected = false;
        }

        if (toAdd.Count > 0)
        {
            _models.AddPresets(toAdd);
            CreatedCount += toAdd.Count;
        }
        Step = 4;
    }

    [RelayCommand]
    void Step4Back() => Step = _skippedFolder ? 2 : 3;

    [RelayCommand]
    void ImportCommands()
    {
        ImportError = null;
        ImportStatus = null;
        var lines = ImportText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToList();

        if (lines.Count == 0)
        {
            ImportError = "Paste at least one llama-server or strata launch command.";
            return;
        }

        var added = new List<Preset>();
        var errors = new List<string>();
        var existingNames = _models.All.Select(p => p.Name).ToList();

        foreach (var line in lines)
        {
            try
            {
                var r = CommandImporter.Import(line, _settings.Current.Engines);
                r.Preset.Name = ModelScanner.UniqueName(r.Preset.Name, existingNames);
                existingNames.Add(r.Preset.Name);
                added.Add(r.Preset);
            }
            catch (CommandImporter.ImportException ex)
            {
                errors.Add(ex.Message);
            }
        }

        if (added.Count > 0)
        {
            _models.AddPresets(added);
            CreatedCount += added.Count;
            ImportStatus = $"Imported {added.Count} preset(s).";
            if (errors.Count == 0) ImportText = "";
        }
        if (errors.Count > 0)
            ImportError = string.Join("\n", errors);
    }

    [RelayCommand]
    void Finish()
    {
        if (DefaultEngine is not null) _settings.SetDefaultEngine(DefaultEngine.Id);
        if (!_skippedFolder && !string.IsNullOrWhiteSpace(ModelsFolder))
            _settings.ModelsFolder = ModelsFolder.Trim();
        _settings.MarkSetupCompleted();
        Completed?.Invoke();
    }

    [RelayCommand]
    void SkipSetup()
    {
        if (DefaultEngine is not null) _settings.SetDefaultEngine(DefaultEngine.Id);
        _settings.MarkSetupCompleted();
        Completed?.Invoke();
    }
}

/// <summary>One discovered model row in Step 3 of first-start setup.</summary>
public partial class SetupModelItem : ObservableObject
{
    public ScannedModel Model { get; }
    public Preset Preset { get; }

    public string Name => Model.DisplayName;
    public string KindText => Model.Kind.Display();
    public string SizeText => Model.SizeText;
    public string ContextText => Preset.ContextTokens is { } t ? PresetRowViewModel.FormatTokens(t) + " ctx" : "";
    public string RelativeHint => Path.GetFileName(Path.GetDirectoryName(Model.FullPath) ?? "") is { Length: > 0 } dir
        ? Path.Combine(dir, Model.FileName) : Model.FileName;

    [ObservableProperty] private bool _selected;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelect))]
    private bool _alreadySetUp;
    public bool CanSelect => !AlreadySetUp;
    [ObservableProperty] private FitLevel _fitLevel;
    [ObservableProperty] private string _fitLabel = "";
    [ObservableProperty] private string _fitDetail = "";
    public bool HasFit => FitLabel.Length > 0;

    public SetupModelItem(ScannedModel model, Preset preset, bool alreadySetUp)
    {
        Model = model;
        Preset = preset;
        _alreadySetUp = alreadySetUp;
        _selected = !alreadySetUp;
    }

    public void SetFit(FitResult r)
    {
        FitLevel = r.Level;
        FitLabel = r.Level == FitLevel.Unknown ? "" : r.Label;
        FitDetail = r.Detail;
        OnPropertyChanged(nameof(HasFit));
    }
}
