using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyModels.Models;
using EasyModels.Services;
using Microsoft.Win32;

namespace EasyModels.ViewModels;

/// <summary>Settings screen (PLAN 7.4). Every change is saved to settings.json straight away.</summary>
public partial class SettingsViewModel : ObservableObject
{
    readonly SettingsStore _store;
    bool _loading;

    public AppSettings Current { get; private set; }

    /// <summary>Raised after settings.json was written, so other screens can refresh.</summary>
    public event Action? Changed;
    /// <summary>Raised when the user clicks "Run setup again" (PLAN step 12a).</summary>
    public event Action? SetupRequested;

    public bool IsFirstStart { get; }

    public ObservableCollection<EngineRowViewModel> Engines { get; } = [];

    public static IReadOnlyList<EngineKind> Kinds { get; } = [EngineKind.LlamaCpp, EngineKind.Strata];

    public string DataFolder => AppPaths.DataFolder;

    [ObservableProperty] private string _modelsFolder = "";
    [ObservableProperty] private bool _proxyEnabled;
    [ObservableProperty] private bool _fixedAddressEnabled;
    [ObservableProperty] private string _fixedHost = AppSettings.DefaultFixedHost;
    [ObservableProperty] private string _fixedPortText = AppSettings.DefaultFixedPort.ToString();
    [ObservableProperty] private bool _autoStartModel;
    [ObservableProperty] private string _idleUnloadText = "0";
    [ObservableProperty] private bool _trayIconEnabled;
    [ObservableProperty] private bool _minimizeToTrayOnClose;
    [ObservableProperty] private string? _fixedAddressError;
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private string? _saveError;

    public bool ModelsFolderMissing => !Directory.Exists(ModelsFolder);

    // Engine editor (add or edit one engine)
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private EngineRowViewModel? _editingRow;
    [ObservableProperty] private EngineKind _editKind;
    [ObservableProperty] private string _editName = "";
    [ObservableProperty] private string _editPath = "";
    [ObservableProperty] private string? _editError;

    public string EditorTitle => EditingRow is null ? "Add engine" : "Edit engine";

    public SettingsViewModel(SettingsStore store)
    {
        _store = store;
        _loading = true;
        var firstRun = !store.Exists;
        IsFirstStart = firstRun;
        Current = store.Load();
        if (firstRun)
        {
            Current.Engines.AddRange(EngineProbe.Detect());
            Current.DefaultEngineId = Current.Engines
                .FirstOrDefault(e => string.Equals(e.ExePath, @"C:\llama\llama-server.exe", StringComparison.OrdinalIgnoreCase))?.Id
                ?? Current.Engines.FirstOrDefault()?.Id;
            Notice = Current.Engines.Count > 0
                ? $"First run: found {Current.Engines.Count} engine(s) on this PC. Check the names and remove any you don't use."
                : "First run: no engines found. Add one below.";
        }
        foreach (var e in Current.Engines) Engines.Add(new EngineRowViewModel(e, this));
        ModelsFolder = Current.ModelsFolder;
        ProxyEnabled = Current.ProxyEnabled;
        FixedAddressEnabled = Current.FixedAddressEnabled;
        FixedHost = string.IsNullOrWhiteSpace(Current.FixedHost) ? AppSettings.DefaultFixedHost : Current.FixedHost;
        FixedPortText = (Current.FixedPort is > 0 and < 65536 ? Current.FixedPort : AppSettings.DefaultFixedPort).ToString();
        AutoStartModel = Current.AutoStartModel;
        IdleUnloadText = Math.Max(0, Current.IdleUnloadMinutes).ToString();
        TrayIconEnabled = Current.TrayIconEnabled;
        MinimizeToTrayOnClose = Current.MinimizeToTrayOnClose;
        _loading = false;
        if (firstRun) Persist();
    }

    partial void OnModelsFolderChanged(string value)
    {
        OnPropertyChanged(nameof(ModelsFolderMissing));
        Persist();
    }

    partial void OnProxyEnabledChanged(bool value) => Persist();
    partial void OnFixedAddressEnabledChanged(bool value) => Persist();
    partial void OnFixedHostChanged(string value) => Persist();
    partial void OnFixedPortTextChanged(string value) => Persist();
    partial void OnAutoStartModelChanged(bool value) => Persist();
    partial void OnIdleUnloadTextChanged(string value) => Persist();
    partial void OnTrayIconEnabledChanged(bool value) => Persist();
    partial void OnMinimizeToTrayOnCloseChanged(bool value) => Persist();
    partial void OnEditingRowChanged(EngineRowViewModel? value) => OnPropertyChanged(nameof(EditorTitle));

    void Persist()
    {
        if (_loading) return;
        Current.Engines = Engines.Select(r => r.Engine).ToList();
        Current.ModelsFolder = ModelsFolder.Trim();
        Current.ProxyEnabled = ProxyEnabled;
        Current.FixedAddressEnabled = FixedAddressEnabled;
        Current.FixedHost = string.IsNullOrWhiteSpace(FixedHost) ? AppSettings.DefaultFixedHost : FixedHost.Trim();
        if (int.TryParse(FixedPortText.Trim(), out var port) && port is > 0 and < 65536)
            Current.FixedPort = port;
        Current.AutoStartModel = AutoStartModel;
        if (int.TryParse(IdleUnloadText.Trim(), out var idle) && idle >= 0)
            Current.IdleUnloadMinutes = idle;
        Current.TrayIconEnabled = TrayIconEnabled;
        Current.MinimizeToTrayOnClose = MinimizeToTrayOnClose;
        try
        {
            _store.Save(Current);
            SaveError = null;
        }
        catch (Exception ex)
        {
            SaveError = "Could not save settings: " + ex.Message;
        }
        Changed?.Invoke();
    }

    [RelayCommand]
    void AddEngine()
    {
        EditingRow = null;
        EditKind = EngineKind.LlamaCpp;
        EditName = "";
        EditPath = "";
        EditError = null;
        IsEditing = true;
    }

    public void BeginEdit(EngineRowViewModel row)
    {
        EditingRow = row;
        EditKind = row.Engine.Kind;
        EditName = row.Engine.Name;
        EditPath = row.Engine.ExePath;
        EditError = null;
        IsEditing = true;
    }

    [RelayCommand]
    void BrowseExe()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Choose the engine executable",
            Filter = "Programs (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|All files (*.*)|*.*",
        };
        if (File.Exists(EditPath)) dlg.InitialDirectory = Path.GetDirectoryName(EditPath);
        if (dlg.ShowDialog() != true) return;
        EditPath = dlg.FileName;
        var file = Path.GetFileNameWithoutExtension(dlg.FileName).ToLowerInvariant();
        if (file.StartsWith("strata")) EditKind = EngineKind.Strata;
        else if (file.Contains("llama")) EditKind = EngineKind.LlamaCpp;
        if (string.IsNullOrWhiteSpace(EditName))
            EditName = EngineProbe.SuggestName(EditKind, dlg.FileName);
    }

    [RelayCommand]
    void SaveEngine()
    {
        var name = EditName.Trim();
        var path = EditPath.Trim().Trim('"');
        if (name.Length == 0) { EditError = "Give the engine a name."; return; }
        if (!File.Exists(path)) { EditError = "No file at that path."; return; }
        if (Engines.Any(r => r != EditingRow && string.Equals(r.Engine.Name, name, StringComparison.OrdinalIgnoreCase)))
        { EditError = "Another engine already has that name."; return; }

        if (EditingRow is null)
        {
            var e = new Engine { Kind = EditKind, Name = name, ExePath = path };
            Engines.Add(new EngineRowViewModel(e, this));
        }
        else
        {
            EditingRow.Engine.Kind = EditKind;
            EditingRow.Engine.Name = name;
            EditingRow.Engine.ExePath = path;
            EditingRow.Refresh();
        }
        IsEditing = false;
        Persist();
    }

    [RelayCommand]
    void CancelEdit() => IsEditing = false;

    public void Remove(EngineRowViewModel row)
    {
        Engines.Remove(row);
        if (EditingRow == row) IsEditing = false;
        if (Current.DefaultEngineId == row.Engine.Id)
            Current.DefaultEngineId = Engines.FirstOrDefault()?.Engine.Id;
        foreach (var r in Engines) r.Refresh();
        Persist();
    }

    /// <summary>Adds engines found on this PC that are not in the list yet (same path).</summary>
    [RelayCommand]
    void FindEngines()
    {
        var known = Engines.Select(r => r.Engine.ExePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        foreach (var e in EngineProbe.Detect().Where(e => !known.Contains(e.ExePath)))
        {
            Engines.Add(new EngineRowViewModel(e, this));
            added++;
        }
        Notice = added == 0 ? "No new engines found." : $"Added {added} engine(s).";
        if (added > 0) Persist();
    }

    [RelayCommand]
    void BrowseModelsFolder()
    {
        var dlg = new OpenFolderDialog { Title = "Choose the models folder" };
        if (Directory.Exists(ModelsFolder)) dlg.InitialDirectory = ModelsFolder;
        if (dlg.ShowDialog() == true) ModelsFolder = dlg.FolderName;
    }

    [RelayCommand]
    void OpenModelsFolder() => OpenInExplorer(ModelsFolder);

    [RelayCommand]
    void OpenDataFolder()
    {
        Directory.CreateDirectory(DataFolder);
        OpenInExplorer(DataFolder);
    }

    public Engine? DefaultEngine(EngineKind? preferredKind = null)
    {
        if (!string.IsNullOrWhiteSpace(Current.DefaultEngineId))
        {
            var def = Current.Engines.FirstOrDefault(e => e.Id == Current.DefaultEngineId);
            if (def is not null && (preferredKind is null || def.Kind == preferredKind)) return def;
        }
        if (preferredKind is { } k)
            return Current.Engines.FirstOrDefault(e => e.Kind == k);
        return Current.Engines.FirstOrDefault();
    }

    public void SetDefaultEngine(string? engineId)
    {
        if (Current.DefaultEngineId == engineId) return;
        Current.DefaultEngineId = engineId;
        foreach (var r in Engines) r.Refresh();
        Persist();
    }

    public void AddEngineIfMissing(Engine engine)
    {
        var norm = ModelScanner.NormalizePath(engine.ExePath);
        if (Engines.Any(r => string.Equals(ModelScanner.NormalizePath(r.Engine.ExePath), norm, StringComparison.OrdinalIgnoreCase)))
            return;
        Engines.Add(new EngineRowViewModel(engine, this));
        if (string.IsNullOrWhiteSpace(Current.DefaultEngineId)) Current.DefaultEngineId = engine.Id;
        Persist();
    }

    public void MarkSetupCompleted()
    {
        if (Current.SetupCompleted) return;
        Current.SetupCompleted = true;
        Persist();
    }

    [RelayCommand]
    void RunSetupAgain() => SetupRequested?.Invoke();

    [RelayCommand]
    void DismissNotice() => Notice = null;

    static void OpenInExplorer(string folder)
    {
        if (Directory.Exists(folder))
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }
    // Server API keys (the variables presets name). The key is never shown unless asked.
    public System.Collections.ObjectModel.ObservableCollection<ApiKeyRow> ApiKeyRows { get; } = [];
    public bool HasApiKeys => ApiKeyRows.Count > 0;

    public void RefreshApiKeys(IEnumerable<string> names)
    {
        ApiKeyRows.Clear();
        foreach (var n in names) ApiKeyRows.Add(new ApiKeyRow(n));
        OnPropertyChanged(nameof(HasApiKeys));
    }
}

/// <summary>One engine row on the Settings screen.</summary>
public partial class EngineRowViewModel : ObservableObject
{
    readonly SettingsViewModel _owner;

    public Engine Engine { get; }

    public string Name => Engine.Name;
    public string KindText => Engine.Kind.Display();
    public string ExePath => Engine.ExePath;
    public bool Missing => !File.Exists(Engine.ExePath);
    public bool IsDefault => _owner.Current.DefaultEngineId == Engine.Id;
    public bool CanSetDefault => !IsDefault;

    [ObservableProperty] private bool _isTesting;
    [ObservableProperty] private string? _testMessage;
    [ObservableProperty] private bool _testFailed;
    [ObservableProperty] private bool _confirmingRemove;

    public EngineRowViewModel(Engine engine, SettingsViewModel owner)
    {
        Engine = engine;
        _owner = owner;
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(KindText));
        OnPropertyChanged(nameof(ExePath));
        OnPropertyChanged(nameof(Missing));
        OnPropertyChanged(nameof(IsDefault));
        OnPropertyChanged(nameof(CanSetDefault));
        TestMessage = null;
    }

    [RelayCommand]
    async Task Test()
    {
        IsTesting = true;
        TestMessage = "Testing…";
        TestFailed = false;
        var r = await EngineProbe.TestAsync(Engine);
        TestMessage = r.Message;
        TestFailed = !r.Ok;
        IsTesting = false;
    }

    [RelayCommand] void SetDefault() => _owner.SetDefaultEngine(Engine.Id);
    [RelayCommand] void Edit() => _owner.BeginEdit(this);
    [RelayCommand] void AskRemove() => ConfirmingRemove = true;
    [RelayCommand] void CancelRemove() => ConfirmingRemove = false;
    [RelayCommand] void Remove() => _owner.Remove(this);
}

public partial class ApiKeyRow(string name) : ObservableObject
{
    public string Name { get; } = name;
    public bool IsSet => EasyModels.Services.EnvVars.Get(Name) is not null;
    public string StateText => IsSet ? "set" : "not set";
    [ObservableProperty] private string _copiedText = "";

    [RelayCommand]
    void Copy()
    {
        if (EasyModels.Services.EnvVars.Get(Name) is not { } key) return;
        System.Windows.Clipboard.SetText(key);
        CopiedText = "Copied";
    }

    [RelayCommand]
    void Create()
    {
        EasyModels.Services.ApiKeys.CreateIfMissing(Name);
        OnPropertyChanged(nameof(IsSet));
        OnPropertyChanged(nameof(StateText));
    }
}
