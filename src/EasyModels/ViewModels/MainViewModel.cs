using CommunityToolkit.Mvvm.ComponentModel;
using EasyModels.Models;
using EasyModels.Services;

namespace EasyModels.ViewModels;

public enum Screen { Models, Browse, Running, Settings, PresetEditor, Setup }

/// <summary>Shell state: which screen the left rail has selected, and the screens' view models.</summary>
public partial class MainViewModel : ObservableObject
{
    public SettingsViewModel Settings { get; }
    public ModelsViewModel Models { get; }
    public BrowseViewModel Browse { get; }
    public RunningViewModel Running { get; } = new();

    /// <summary>Asks the user a yes/no question (title, body, yes-button text). Set by the window.</summary>
    public Func<string, string, string, bool> Confirm { get; set; } = (_, _, _) => true;

    [ObservableProperty] private PresetEditorViewModel? _editor;
    /// <summary>The first-start guided setup (PLAN step 12a), when open.</summary>
    [ObservableProperty] private SetupViewModel? _setup;
    /// <summary>The benchmark panel on the Models screen, when open.</summary>
    [ObservableProperty] private BenchmarkViewModel? _benchmark;

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    void OpenBenchmark() => Benchmark ??= new BenchmarkViewModel(this);

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    void CloseBenchmark() { if (Benchmark is { IsRunning: false }) Benchmark = null; }

    public HistoryStore History { get; }
    readonly SemaphoreSlim _switchLock = new(1, 1);

    public MainViewModel(SettingsStore settingsStore, PresetStore presetStore, HistoryStore? history = null, bool startFixedProxy = true)
    {
        Settings = new SettingsViewModel(settingsStore);
        History = history ?? new HistoryStore();
        Models = new ModelsViewModel(presetStore, Settings, History);
        Browse = new BrowseViewModel(this);
        Running.RequestFinished += (p, r) => History.Add(new HistoryEntry
        {
            PresetId = p.Id, ModelFile = Path.GetFileName(p.ModelPath), Time = DateTime.Now,
            PromptTokens = r.PromptTokens, GenTokens = r.GeneratedTokens, GenPerSecond = r.GenPerSecond, Approximate = r.Approximate,
        });
        Models.EditorRequested += OpenEditor;
        Models.LaunchRequested += p => _ = LaunchAsync(p);
        Settings.SetupRequested += OpenSetup;
        Settings.Changed += () => { if (startFixedProxy) _ = SyncFixedProxyAsync(); };
        if (startFixedProxy) _ = SyncFixedProxyAsync();
        if (!Settings.Current.SetupCompleted && Models.IsEmpty)
            OpenSetup();
    }

    public async Task SyncFixedProxyAsync()
    {
        var err = await Running.ConfigureFixedProxyAsync(
            Settings.Current,
            EnsureModelForRequestAsync,
            () => Models.All.Select(p => p.Name).ToList());
        Settings.FixedAddressError = err;
    }

    /// <summary>
    /// PLAN step 13: when a client sends a request naming "model", automatically start or switch to the matching
    /// preset, wait until it is Ready, and return its private engine port. A switch first waits for the answers the
    /// running model is still writing, and only a request that may use the preset can cause one (SwitchGuard).
    /// </summary>
    public async Task<ModelSwitchResult> EnsureModelForRequestAsync(ModelRequest request, CancellationToken ct)
    {
        // Fast path: already serving this exact model. Check after taking the lease, so it cannot be replaced meanwhile.
        if (Running.Gate.TryEnter() is { } fastLease)
        {
            if (Running.Server is { Status: ServerStatus.Ready } fast && ModelMatcher.Matches(fast.Preset, request.Model))
                return new(true, fast.EnginePort) { Lease = fastLease };
            fastLease.Dispose();
        }

        await _switchLock.WaitAsync(ct);
        try
        {
            var cur = Running.Server is { Status: ServerStatus.Starting or ServerStatus.Loading or ServerStatus.Ready } s ? s : null;
            var matched = ModelMatcher.Find(request.Model, Models.All.ToList(), cur?.Preset);

            if (matched is null && cur is null)
                return new(false, null, 503, $"No model is running in EZ Local, and no preset matches \"{request.Model}\".");

            // The requested preset is already running or loading, or the name is unknown (e.g. "local"): use what runs.
            if (cur is not null && (matched is null || cur.Preset.Id == matched.Id))
            {
                var lease = Running.Gate.TryEnter(); // never null here: only this method switches, under _switchLock
                try
                {
                    if (await WaitUntilReadyAsync(cur, ct))
                    {
                        var ok = new ModelSwitchResult(true, cur.EnginePort) { Lease = lease };
                        lease = null;
                        return ok;
                    }
                }
                finally { lease?.Dispose(); }
                return new(false, null, 503, $"\"{cur.Preset.Name}\" is not ready (status: {cur.Status}).");
            }

            if (SwitchGuard.Refuse(request, matched!, cur?.Preset) is { } refusal) return refusal;

            var engine = Settings.Current.Engines.FirstOrDefault(e => e.Id == matched!.EngineId && e.Kind == matched.Kind);
            if (engine is null)
                return new(false, null, 503, $"Preset \"{matched!.Name}\" has no engine set up on this PC.");

            using var change = await Running.Gate.BeginSwitchAsync(ct);

            string? problem;
            if (System.Windows.Application.Current?.Dispatcher is { } disp && !disp.CheckAccess())
                problem = await disp.InvokeAsync(() => Running.LaunchAsync(matched!, engine, useProxy: true)).Task.Unwrap();
            else
                problem = await Running.LaunchAsync(matched!, engine, useProxy: true);

            if (problem is not null)
                return new(false, null, 503, problem);

            History.Add(new HistoryEntry { Event = "launch", PresetId = matched!.Id, ModelFile = Path.GetFileName(matched.ModelPath), Time = DateTime.Now });

            var server = Running.Server;
            if (server is null) return new(false, null, 503, $"\"{matched.Name}\" could not be started.");

            return await WaitUntilReadyAsync(server, ct)
                ? new(true, server.EnginePort) { Lease = change.Enter() }
                : new(false, null, 503, $"\"{matched.Name}\" did not become ready (status: {server.Status}).");
        }
        finally
        {
            _switchLock.Release();
        }
    }

    static async Task<bool> WaitUntilReadyAsync(ServerProcess server, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMinutes(5);
        while (!ct.IsCancellationRequested && DateTime.UtcNow < deadline)
        {
            if (server.Status == ServerStatus.Ready) return true;
            if (server.Status is ServerStatus.Stopped or ServerStatus.Crashed) return false;
            await Task.Delay(200, ct);
        }
        return server.Status == ServerStatus.Ready;
    }

    public void OpenSetup()
    {
        var s = new SetupViewModel(Settings, Models);
        s.Completed += CloseSetup;
        Setup = s;
        Current = Screen.Setup;
    }

    void CloseSetup()
    {
        Setup = null;
        Current = Screen.Models;
        Models.RescanUnconfigured();
        OfferApiKeys();
    }

    /// <summary>Launches a preset and shows the Running screen; a problem (port in use, missing file) is shown on Models.</summary>
    public async Task LaunchAsync(Preset p)
    {
        var engine = Settings.Current.Engines.FirstOrDefault(e => e.Id == p.EngineId && e.Kind == p.Kind);
        if (engine is null)
        {
            Models.Notice = $"\"{p.Name}\" has no engine set up on this PC. Edit the preset and pick one.";
            return;
        }
        if (Running.IsActive && Running.Server is { } cur)
        {
            if (!Confirm($"Stop {cur.Preset.Name}?", $"Only one model runs at a time. Stop it and launch {p.Name}?", "Stop and launch"))
                return;
        }
        Models.Notice = null;
        var problem = await Running.LaunchAsync(p, engine, Settings.Current.ProxyEnabled);
        if (problem is not null)
        {
            Models.Notice = problem;
            Current = Screen.Models;
            return;
        }
        History.Add(new HistoryEntry { Event = "launch", PresetId = p.Id, ModelFile = Path.GetFileName(p.ModelPath), Time = DateTime.Now });
        Current = Screen.Running;
    }

    /// <summary>
    /// Called once the window shows: for each key variable that presets name but is not set, ask, then create a random
    /// key there. Asked again on later starts while it is still missing and still used.
    /// </summary>
    public void OfferApiKeys()
    {
        if (Setup is not null) return;
        foreach (var name in ApiKeys.Missing(Models.All))
        {
            var users = string.Join(", ", Models.All.Where(p => string.Equals(
                (p.Kind == EngineKind.LlamaCpp ? p.Llama.ApiKeyEnv : p.Strata.ApiKeyEnv)?.Trim(), name, StringComparison.OrdinalIgnoreCase)).Select(p => p.Name));
            if (!Confirm("Create a server API key?",
                    $"{users} take their API key from the environment variable {name}, which is not set on this PC, so they cannot start.\n\n" +
                    $"Create a random key and save it in {name} for your Windows user? Clients must send this key; copy it from Settings.",
                    "Create key")) continue;
            if (ApiKeys.CreateIfMissing(name)) Models.Notice = $"Created a new API key in {name}. Copy it from Settings to set up your clients.";
        }
        Settings.RefreshApiKeys(ApiKeys.Named(Models.All));
    }

    /// <summary>Finds a preset by name (for --launch).</summary>
    public Preset? FindPreset(string name) => Models.All.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));

    void OpenEditor(PresetEditorViewModel ed)
    {
        ed.Saved += (_, _) => CloseEditor();
        ed.Closed += CloseEditor;
        Editor = ed;
        Current = Screen.PresetEditor;
    }

    void CloseEditor()
    {
        Current = Screen.Models;
        Editor = null;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsModels), nameof(IsBrowse), nameof(IsRunning), nameof(IsSettings))]
    private Screen _current = Screen.Models;

    partial void OnCurrentChanged(Screen value)
    {
        if (value == Screen.Browse) Browse.EnsureLoaded();
    }

    // The preset editor and first-start setup belong to Models, so the rail keeps Models selected while open.
    public bool IsModels { get => Current is Screen.Models or Screen.PresetEditor or Screen.Setup; set { if (value) Current = Setup is not null ? Screen.Setup : Screen.Models; } }
    public bool IsBrowse { get => Current == Screen.Browse; set { if (value) Current = Screen.Browse; } }
    public bool IsRunning { get => Current == Screen.Running; set { if (value) Current = Screen.Running; } }
    public bool IsSettings { get => Current == Screen.Settings; set { if (value) Current = Screen.Settings; } }
}
