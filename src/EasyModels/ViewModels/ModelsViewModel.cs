using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyModels.Models;
using EasyModels.Services;

namespace EasyModels.ViewModels;

/// <summary>Models screen (PLAN 7.1): presets grouped by model file, import from command.</summary>
public partial class ModelsViewModel : ObservableObject
{
    readonly PresetStore _store;
    readonly SettingsViewModel _settings;
    readonly List<Preset> _presets;

    public ObservableCollection<PresetGroup> Groups { get; } = [];
    /// <summary>Model files found in the models folder that do not have a preset yet (PLAN step 12a).</summary>
    public ObservableCollection<UnconfiguredModelViewModel> Unconfigured { get; } = [];

    /// <summary>The main view model opens the editor; this screen only asks for it.</summary>
    public event Action<PresetEditorViewModel>? EditorRequested;
    public event Action<Preset>? LaunchRequested;
    public event Action? PresetsChanged;

    [ObservableProperty] private bool _isImporting;
    [ObservableProperty] private string _importText = "";
    [ObservableProperty] private string? _importError;
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private string? _saveError;

    public bool IsEmpty => _presets.Count == 0;
    public bool HasUnconfigured => Unconfigured.Count > 0;
    public bool ShowEmptyBox => IsEmpty && !HasUnconfigured;
    public IReadOnlyList<Preset> All => _presets;
    int _scanVersion;

    public HistoryStore History { get; }

    public ModelsViewModel(PresetStore store, SettingsViewModel settings, HistoryStore? history = null)
    {
        History = history ?? new HistoryStore();
        History.Changed += id => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => RefreshStats(id));
        _store = store;
        _settings = settings;
        _presets = store.Load();
        settings.Changed += Rebuild;
        Rebuild();
    }

    /// <summary>Fit tags for every row, one preset at a time (llama-fit-params takes about 1 s each).</summary>
    async Task CheckFitsAsync()
    {
        var rows = Groups.SelectMany(g => g.Rows).ToList();
        var available = await VramBudget.AvailableAsync();
        foreach (var row in rows)
        {
            var r = await Task.Run(() => FitCheck.CheckAsync(row.Preset, row.EngineMissing ? null : row.Engine, available));
            row.SetFit(r);
        }
    }

    void RefreshStats(string presetId)
    {
        foreach (var g in Groups)
            foreach (var row in g.Rows)
                if (row.Preset.Id == presetId) row.RefreshStats();
    }

    Engine? EngineFor(Preset p) => _settings.Current.Engines.FirstOrDefault(e => e.Id == p.EngineId);

    void Rebuild()
    {
        Groups.Clear();
        var byModel = _presets
            .GroupBy(p => ModelKey(p))
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var g in byModel)
        {
            var first = g.First();
            var group = new PresetGroup(GroupTitle(first), first.ModelPath);
            foreach (var p in g.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
                group.Rows.Add(new PresetRowViewModel(p, EngineFor(p), this));
            Groups.Add(group);
        }
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowEmptyBox));
        PresetsChanged?.Invoke();
        _ = CheckFitsAsync();
        RescanUnconfigured();
    }

    [RelayCommand]
    public void RescanUnconfigured() => _ = ScanUnconfiguredAsync();

    async Task ScanUnconfiguredAsync()
    {
        var version = ++_scanVersion;
        var folder = _settings.Current.ModelsFolder;
        var snapshot = _presets.ToList();
        var found = await Task.Run(() => ModelScanner.FindUnconfigured(folder, snapshot));
        if (version != _scanVersion) return;
        Unconfigured.Clear();
        foreach (var m in found) Unconfigured.Add(new UnconfiguredModelViewModel(m, this));
        OnPropertyChanged(nameof(HasUnconfigured));
        OnPropertyChanged(nameof(ShowEmptyBox));
    }

    public void AddPresets(IEnumerable<Preset> presets)
    {
        var list = presets.ToList();
        if (list.Count == 0) return;
        _presets.AddRange(list);
        Persist();
        Rebuild();
    }

    public async Task AddFromScannedAsync(ScannedModel model, bool openEditor)
    {
        var engine = _settings.DefaultEngine(model.Kind);
        var available = await VramBudget.AvailableAsync();
        var preset = ModelScanner.BuildPreset(model, engine, available, _presets.Select(p => p.Name));
        if (openEditor)
        {
            OpenEditor(preset, isNew: true);
            return;
        }
        _presets.Add(preset);
        Persist();
        Rebuild();
        Notice = $"Added preset \"{preset.Name}\".";
    }

    static string ModelKey(Preset p) =>
        string.IsNullOrWhiteSpace(p.ModelPath)
            ? "strata:" + (p.Strata.CustomLabel ?? p.Strata.Model ?? "")
            : p.ModelPath.Replace('/', '\\').ToLowerInvariant();

    static string GroupTitle(Preset p) =>
        string.IsNullOrWhiteSpace(p.ModelPath)
            ? "Strata " + (p.Strata.CustomLabel ?? p.Strata.Model ?? "model")
            : Path.GetFileName(p.ModelPath.Replace('/', '\\'));

    void Persist()
    {
        try
        {
            _store.Save(_presets);
            SaveError = null;
        }
        catch (Exception ex)
        {
            SaveError = "Could not save presets: " + ex.Message;
        }
    }

    // ------------------------------------------------------------ new, import, edit

    [RelayCommand]
    void NewPreset()
    {
        var engine = _settings.DefaultEngine();
        var p = new Preset { Kind = engine?.Kind ?? EngineKind.LlamaCpp, EngineId = engine?.Id ?? "" };
        // Start from the owner's usual llama.cpp values (PLAN 4.1); every field can be cleared.
        p.Llama = new LlamaSettings
        {
            Context = 65536, GpuMode = GpuMode.All, FlashAttn = "on", CacheK = "q8_0", CacheV = "q8_0",
            Batch = 2048, UBatch = 512, Jinja = true, Reasoning = "off", Host = "127.0.0.1", Port = 8080,
        };
        p.Strata = new StrataSettings
        {
            Context = "32k", Vision = "off", Parallel = 1, Tune = "skip", Mtp = "off", Thinking = "off",
            Access = "local", Port = 8080,
        };
        OpenEditor(p, isNew: true);
    }

    [RelayCommand]
    void ShowImport()
    {
        ImportError = null;
        IsImporting = true;
    }

    [RelayCommand]
    void CancelImport()
    {
        IsImporting = false;
        ImportText = "";
        ImportError = null;
    }

    [RelayCommand]
    void Import()
    {
        try
        {
            var r = CommandImporter.Import(ImportText, _settings.Current.Engines);
            IsImporting = false;
            ImportText = "";
            ImportError = null;
            OpenEditor(r.Preset, isNew: true, r.Notes);
        }
        catch (CommandImporter.ImportException ex)
        {
            ImportError = ex.Message;
        }
    }

    public void Edit(Preset p) => OpenEditor(p, isNew: false);

    public void Duplicate(Preset p)
    {
        var copy = p.Clone();
        copy.Id = Guid.NewGuid().ToString("N")[..8];
        copy.Name = p.Name + " copy";
        copy.Created = copy.Updated = DateTime.UtcNow;
        _presets.Add(copy);
        Persist();
        Rebuild();
    }

    public void Delete(Preset p)
    {
        _presets.RemoveAll(x => x.Id == p.Id);
        Persist();
        Rebuild();
    }

    public void ToggleFavorite(Preset p)
    {
        p.IsFavorite = !p.IsFavorite;
        Persist();
        PresetsChanged?.Invoke();
    }

    public void Launch(Preset p) => LaunchRequested?.Invoke(p);

    void OpenEditor(Preset p, bool isNew, IReadOnlyList<string>? notes = null)
    {
        var ed = new PresetEditorViewModel(p, isNew, _settings.Current.Engines, _settings.Current.ModelsFolder, notes);
        ed.Saved += (saved, asNew) =>
        {
            if (!asNew) _presets.RemoveAll(x => x.Id == saved.Id);
            _presets.Add(saved);
            Persist();
            Rebuild();
        };
        EditorRequested?.Invoke(ed);
    }

    [RelayCommand]
    void DismissNotice() => Notice = null;
}

public sealed class PresetGroup(string title, string modelPath)
{
    public string Title { get; } = title;
    public string ModelPath { get; } = modelPath;
    public bool ModelMissing => !string.IsNullOrWhiteSpace(ModelPath) && !File.Exists(ModelPath.Replace('/', '\\'));
    public ObservableCollection<PresetRowViewModel> Rows { get; } = [];
}

/// <summary>One preset row: name · engine · context · avg t/s · last run, and Launch.</summary>
public partial class PresetRowViewModel : ObservableObject
{
    readonly ModelsViewModel _owner;

    public Preset Preset { get; }
    public Engine? Engine { get; }

    public string Name => Preset.Name;
    public bool IsFavorite => Preset.IsFavorite;
    public string FavoriteGlyph => Preset.IsFavorite ? "★" : "☆";
    public string FavoriteTip => Preset.IsFavorite ? "Remove from tray favourites" : "Pin to tray favourites";
    public bool EngineMissing => Engine is null || Engine.Kind != Preset.Kind;
    public string EngineText => EngineMissing ? "engine not set up" : Engine!.Name;
    public string ContextText => Preset.ContextTokens is { } t ? FormatTokens(t) + " ctx" : "default ctx";
    public string PortText => (Preset.Kind == EngineKind.LlamaCpp ? Preset.Llama.Port : Preset.Strata.Port) is { } port ? ":" + port : "";
    /// <summary>Mean over the last 200 requests with at least 32 generated tokens, from history.jsonl (PLAN 6.6).</summary>
    public string AvgText => _owner.History.Average(Preset.Id) is { } v
        ? "avg " + v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " t/s" : "avg n/a";
    public string LastRunText => _owner.History.LastRun(Preset.Id) is { } t ? "last run " + HistoryStore.Ago(t, DateTime.Now) : "never run";
    public void RefreshStats()
    {
        OnPropertyChanged(nameof(AvgText));
        OnPropertyChanged(nameof(LastRunText));
    }
    public bool CanLaunch => !EngineMissing;

    // Fit tag (PLAN step 11). Empty until checked.
    [ObservableProperty] private FitLevel _fitLevel;
    [ObservableProperty] private string _fitLabel = "";
    [ObservableProperty] private string _fitDetail = "";
    public bool HasFit => FitLabel.Length > 0;

    public void SetFit(FitResult r)
    {
        FitLevel = r.Level;
        FitLabel = r.Level == FitLevel.Unknown ? "" : r.Label;
        FitDetail = r.Detail;
        OnPropertyChanged(nameof(HasFit));
    }

    [ObservableProperty] private bool _confirmingDelete;

    public PresetRowViewModel(Preset preset, Engine? engine, ModelsViewModel owner)
    {
        Preset = preset;
        Engine = engine;
        _owner = owner;
    }

    public static string FormatTokens(int t) => t % 1024 == 0 ? t / 1024 + "K" : (t / 1024.0).ToString("0.#") + "K";

    [RelayCommand(CanExecute = nameof(CanLaunch))] void Launch() => _owner.Launch(Preset);
    [RelayCommand]
    void ToggleFavorite()
    {
        _owner.ToggleFavorite(Preset);
        OnPropertyChanged(nameof(IsFavorite));
        OnPropertyChanged(nameof(FavoriteGlyph));
        OnPropertyChanged(nameof(FavoriteTip));
    }
    [RelayCommand] void Edit() => _owner.Edit(Preset);
    [RelayCommand] void Duplicate() => _owner.Duplicate(Preset);
    [RelayCommand] void AskDelete() => ConfirmingDelete = true;
    [RelayCommand] void CancelDelete() => ConfirmingDelete = false;
    [RelayCommand] void Delete() => _owner.Delete(Preset);
}

/// <summary>One model file in the models folder that has no preset yet (PLAN step 12a).</summary>
public partial class UnconfiguredModelViewModel(ScannedModel model, ModelsViewModel owner) : ObservableObject
{
    public ScannedModel Model { get; } = model;
    public string Name => Model.DisplayName;
    public string KindText => Model.Kind.Display();
    public string SizeText => Model.SizeText;
    public string PathText => Model.FullPath;

    [RelayCommand] Task Add() => owner.AddFromScannedAsync(Model, openEditor: false);
    [RelayCommand] Task AddAndEdit() => owner.AddFromScannedAsync(Model, openEditor: true);
}
