using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyModels.Models;
using EasyModels.Services;

namespace EasyModels.ViewModels;

/// <summary>Running screen (PLAN 7.3): top bar with status and uptime, Stop, Restart, and the log.</summary>
public partial class RunningViewModel : ObservableObject
{
    readonly DispatcherTimer _timer;
    readonly ConcurrentQueue<string> _incoming = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasServer), nameof(PresetName), nameof(EngineName), nameof(Address), nameof(CommandText))]
    private ServerProcess? _server;

    public bool HasServer => Server is not null;
    public string PresetName => Server?.Preset.Name ?? "";
    public string EngineName => Server?.Engine.Name ?? "";
    public string Address => _fixedProxy is not null && _useProxy
        ? $"{_fixedProxy.Host}:{_fixedProxy.Port}"
        : Server is null ? "" : $"{Server.DisplayHost}:{Server.Port}";
    public string CommandText => Server?.DisplayCommand ?? "";

    [ObservableProperty] private string? _fixedProxyAddress;
    [ObservableProperty] private string? _fixedProxyError;
    [ObservableProperty] private string? _idleNotice;
    public int IdleUnloadMinutes { get; set; }
    DateTime _lastActivityUtc = DateTime.UtcNow;
    bool _idleStopping;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(IsActive), nameof(IsReady), nameof(IsCrashed))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand), nameof(RestartCommand))]
    private ServerStatus _status = ServerStatus.Stopped;

    [ObservableProperty] private string _uptime = "";
    [ObservableProperty] private string _latestLine = "";
    [ObservableProperty] private bool _isLogExpanded;
    [ObservableProperty] private string _logFilter = "";
    [ObservableProperty] private bool _logCopied;

    public ObservableCollection<string> LogLines { get; } = [];

    // GPU panel (PLAN 6.5). Started with the first server and kept running: one nvidia-smi process costs little.
    readonly GpuMonitor _gpu = new();
    public ObservableCollection<GpuViewModel> Gpus { get; } = [];
    [ObservableProperty] private string? _gpuUnavailable;

    /// <summary>Asks the view to scroll the log to the newest line.</summary>
    public event Action? LogAppended;

    public bool IsActive => Status is ServerStatus.Starting or ServerStatus.Loading or ServerStatus.Ready or ServerStatus.Stopping;
    public bool IsReady => Status == ServerStatus.Ready;
    public bool IsCrashed => Status == ServerStatus.Crashed;

    public string StatusText => Status switch
    {
        ServerStatus.Crashed => Server?.ExitCode is { } c ? $"Crashed (exit code {c})" : "Crashed",
        _ => Status.ToString(),
    };

    public RunningViewModel()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    // Requests (PLAN 6.2 and 7.3): from the proxy, or from the engine's log when the proxy is off.
    public const int MaxRequestRows = 200;
    StatsProxy? _fixedProxy;
    /// <summary>The running preset's own address: the only one without a fixed address, an extra one with it.</summary>
    StatsProxy? _proxy;
    /// <summary>Open requests of both proxies; a model switch waits for them (PLAN step 13).</summary>
    public ForwardGate Gate { get; } = new();
    LogTimingParser? _logParser;
    bool _useProxy;
    public ObservableCollection<RequestRowViewModel> Requests { get; } = [];
    public bool HasRequests => Requests.Count > 0;
    [ObservableProperty] private string _requestsSource = "";

    /// <summary>
    /// Starts, reconfigures, or stops the persistent fixed-address proxy (PLAN step 13).
    /// Returns any error message (e.g. port busy), or null on success.
    /// </summary>
    public async Task<string?> ConfigureFixedProxyAsync(
        AppSettings settings,
        Func<ModelRequest, CancellationToken, Task<ModelSwitchResult>>? ensureModel,
        Func<IReadOnlyList<string>>? availableModels)
    {
        IdleUnloadMinutes = Math.Max(0, settings.IdleUnloadMinutes);

        if (!settings.ProxyEnabled || !settings.FixedAddressEnabled)
        {
            if (_fixedProxy is not null)
            {
                await _fixedProxy.DisposeAsync();
                _fixedProxy = null;
            }
            FixedProxyAddress = null;
            FixedProxyError = null;
            OnPropertyChanged(nameof(Address));
            return null;
        }

        var host = string.IsNullOrWhiteSpace(settings.FixedHost) ? AppSettings.DefaultFixedHost : settings.FixedHost.Trim();
        var port = settings.FixedPort is > 0 and < 65536 ? settings.FixedPort : AppSettings.DefaultFixedPort;

        if (_fixedProxy is not null && _fixedProxy.Host == host && _fixedProxy.Port == port)
        {
            _fixedProxy.EnsureModelAsync = settings.AutoStartModel ? ensureModel : null;
            _fixedProxy.AvailableModelsProvider = settings.AutoStartModel ? availableModels : null;
            FixedProxyAddress = $"{host}:{port}";
            FixedProxyError = null;
            return null;
        }

        if (_fixedProxy is not null)
        {
            await _fixedProxy.DisposeAsync();
            _fixedProxy = null;
        }

        int? upstreamPort = Server is { BehindProxy: true } && IsActive ? Server.EnginePort : null;
        var proxy = new StatsProxy(host, port, upstreamPort)
        {
            EnsureModelAsync = settings.AutoStartModel ? ensureModel : null,
            AvailableModelsProvider = settings.AutoStartModel ? availableModels : null,
            Gate = Gate,
        };
        proxy.RequestStarted += r => Ui(() => AddRow(r));
        proxy.RequestFinished += r => Ui(() => FinishRow(r));

        try
        {
            await proxy.StartAsync();
        }
        catch (Exception ex)
        {
            await proxy.DisposeAsync();
            FixedProxyAddress = null;
            FixedProxyError = $"Fixed proxy could not listen on {host}:{port}: {ex.Message}";
            OnPropertyChanged(nameof(Address));
            return FixedProxyError;
        }

        _fixedProxy = proxy;
        FixedProxyAddress = $"{host}:{port}";
        FixedProxyError = null;
        OnPropertyChanged(nameof(Address));
        return null;
    }

    // Stat tiles (PLAN 7.3): latest speed, session average, context fill, request count.
    readonly List<double> _sessionSpeeds = [];
    [ObservableProperty] private string _latestTpsText = "–";
    [ObservableProperty] private string _latestTpsNote = "no requests yet";
    [ObservableProperty] private string _avgTpsText = "–";
    [ObservableProperty] private string _avgTpsNote = "this session";
    [ObservableProperty] private int _requestCount;
    [ObservableProperty] private string _contextText = "–";
    [ObservableProperty] private double _contextFraction;
    [ObservableProperty] private string _contextNote = "";
    DateTime _nextSlotsPoll;
    bool _slotsBusy;
    bool _slotsWork = true;

    /// <summary>Raised on the UI thread for every finished request (written to history.jsonl).</summary>
    public event Action<Preset, RequestRecord>? RequestFinished;

    /// <summary>Checks the ports, then starts the preset. Returns a problem in plain words, or null when started.</summary>
    public async Task<string?> LaunchAsync(Preset preset, Engine engine, bool useProxy = true)
    {
        if (Server is not null && IsActive) await StopAllAsync();

        if (!File.Exists(engine.ExePath))
            return $"The engine file is missing: {engine.ExePath}. Fix it in Settings.";
        if (preset.Kind == EngineKind.LlamaCpp && !File.Exists(preset.ModelPath.Replace('/', '\\')))
            return $"The model file is missing: {preset.ModelPath}.";

        var keyVar = (preset.Kind == EngineKind.LlamaCpp ? preset.Llama.ApiKeyEnv : preset.Strata.ApiKeyEnv)?.Trim();
        if (!string.IsNullOrEmpty(keyVar) && EnvVars.Get(keyVar) is null)
            return $"This preset takes its API key from the environment variable {keyVar}, which is not set on this PC. " +
                   $"Set it (for example: setx {keyVar} \"your-key\") or clear the API key field in the preset.";

        var usingFixedProxy = useProxy && _fixedProxy is not null;
        ServerProcess server;
        StatsProxy? sessionProxy = null;
        var ownAddressNote = "";

        if (usingFixedProxy)
        {
            server = new ServerProcess(preset, engine, ServerProcess.PrivatePortFor(_fixedProxy!.Port));
            (sessionProxy, ownAddressNote) = await ServeOwnAddressAsync(server);
        }
        else
        {
            var publicSide = new ServerProcess(preset, engine);
            var problem = ServerProcess.PortProblem(publicSide.DisplayHost, publicSide.Port);
            if (problem is not null) return problem;

            server = useProxy ? new ServerProcess(preset, engine, ServerProcess.PrivatePortFor(publicSide.Port)) : publicSide;
            if (useProxy)
            {
                sessionProxy = new StatsProxy(server.DisplayHost, server.Port, server.EnginePort);
                try { await sessionProxy.StartAsync(); }
                catch (Exception ex)
                {
                    await sessionProxy.DisposeAsync();
                    return $"Could not listen on {server.DisplayHost}:{server.Port}: {ex.Message}";
                }
            }
        }

        Attach(server);
        _useProxy = useProxy;
        _proxy = sessionProxy;
        _logParser = useProxy ? null : new LogTimingParser();
        _lastActivityUtc = DateTime.UtcNow;
        _idleStopping = false;
        IdleNotice = null;
        Requests.Clear();
        OnPropertyChanged(nameof(HasRequests));
        OnPropertyChanged(nameof(Address));
        ResetTiles(preset);
        RequestsSource = usingFixedProxy
            ? $"Fixed address {_fixedProxy!.Host}:{_fixedProxy.Port} → engine on 127.0.0.1:{server.EnginePort}.{ownAddressNote}"
            : useProxy
                ? $"Through the app's proxy; the engine listens on 127.0.0.1:{server.EnginePort}."
                : "Proxy off: numbers come from the engine's log.";
        if (usingFixedProxy)
        {
            _fixedProxy!.SetUpstream(server.EnginePort);
            _fixedProxy.TouchActivity();
        }
        if (sessionProxy is not null)
        {
            sessionProxy.RequestStarted += r => Ui(() => AddRow(r));
            sessionProxy.RequestFinished += r => Ui(() => FinishRow(r));
        }
        server.Start();
        StartGpu();
        return null;
    }

    static void Ui(Action a) => Application.Current?.Dispatcher.BeginInvoke(a);

    /// <summary>
    /// With a fixed address on, the preset's own host and port keep working while it runs, so clients set up for them
    /// are not refused. A busy port is only a note, because the fixed address still serves the model.
    /// </summary>
    async Task<(StatsProxy? Proxy, string Note)> ServeOwnAddressAsync(ServerProcess server)
    {
        var host = server.DisplayHost;
        if (server.Port == _fixedProxy!.Port && (host == _fixedProxy.Host || host is "127.0.0.1" or "localhost" || _fixedProxy.Host == "0.0.0.0"))
            return (null, ""); // the fixed address already answers there
        var proxy = new StatsProxy(host, server.Port, server.EnginePort) { Gate = Gate, WaitForSwitch = false };
        try
        {
            await proxy.StartAsync();
            return (proxy, $" Also on the preset's own address {host}:{server.Port}.");
        }
        catch (Exception ex)
        {
            await proxy.DisposeAsync();
            return (null, $" The preset's own address {host}:{server.Port} is not available: {ex.Message}");
        }
    }

    void AddRow(RequestRecord r)
    {
        _lastActivityUtc = DateTime.UtcNow;
        Requests.Insert(0, new RequestRowViewModel(r));
        while (Requests.Count > MaxRequestRows) Requests.RemoveAt(Requests.Count - 1);
        OnPropertyChanged(nameof(HasRequests));
    }

    void ResetTiles(Preset preset)
    {
        _sessionSpeeds.Clear();
        LatestTpsText = "–"; LatestTpsNote = "no requests yet";
        AvgTpsText = "–"; AvgTpsNote = "this session";
        RequestCount = 0;
        ContextFraction = 0;
        _slotsWork = preset.Kind == EngineKind.LlamaCpp;
        ContextText = preset.ContextTokens is { } c ? "0 / " + PresetRowViewModel.FormatTokens(c) : "–";
        ContextNote = _slotsWork ? "from /slots" : "latest request ÷ context";
    }

    void UpdateTiles(RequestRecord r)
    {
        RequestCount++;
        if (r.GenPerSecond is { } tps && tps > 0)
        {
            LatestTpsText = tps.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            LatestTpsNote = $"t/s · {r.GeneratedTokens} tokens{(r.Approximate ? " · approx." : "")}";
            // Same rule as the Models screen: short replies give noisy speeds (PLAN 6.6).
            if (r.GeneratedTokens is >= HistoryStore.MinTokens) _sessionSpeeds.Add(tps);
            if (_sessionSpeeds.Count > 0)
            {
                AvgTpsText = _sessionSpeeds.Average().ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
                AvgTpsNote = $"t/s · {_sessionSpeeds.Count} request{(_sessionSpeeds.Count == 1 ? "" : "s")} this session";
            }
        }
        // After a request: prompt + generated tokens ÷ context (PLAN 6.4 fallback). /slots takes over while one runs,
        // because an idle slot reports only the prompt.
        if (Server?.Preset.ContextTokens is { } total && r.PromptTokens is { } pt)
            SetContext(pt + (r.GeneratedTokens ?? 0), total);
        ContextNote = "latest request";
    }

    void SetContext(int used, int total)
    {
        ContextFraction = Math.Clamp((double)used / total, 0, 1);
        ContextText = $"{Fmt(used)} / {PresetRowViewModel.FormatTokens(total)}";
    }

    static string Fmt(int t) => t < 1000 ? t.ToString(System.Globalization.CultureInfo.InvariantCulture)
        : (t / 1024.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "K";

    /// <summary>Every 2 s while a request runs (and once after each one), read /slots for the busiest slot.</summary>
    async void PollSlots()
    {
        if (!_slotsWork || _slotsBusy || Server is not { } s || Status != ServerStatus.Ready) return;
        var busy = Requests.Any(r => r.InProgress) || _logParser is not null;
        if (DateTime.Now < _nextSlotsPoll) return;
        _nextSlotsPoll = DateTime.Now.AddSeconds(busy ? 2 : 10);
        _slotsBusy = true;
        try
        {
            var json = await s.GetEngineAsync("/slots");
            if (s != Server) return;
            if (json is null) { _slotsWork = false; ContextNote = "latest request ÷ context"; return; }
            if (SlotsReader.Parse(json) is { Busy: true } f) { SetContext(f.Used, f.Total); ContextNote = "busiest slot, from /slots"; }
            else if (RequestCount > 0) ContextNote = "latest request";
        }
        finally { _slotsBusy = false; }
    }

    void FinishRow(RequestRecord r)
    {
        _lastActivityUtc = DateTime.UtcNow;
        UpdateTiles(r);
        var row = Requests.FirstOrDefault(x => x.Record == r);
        if (row is null) AddRow(r);
        else row.Refresh();
        // Benchmark requests are saved by the benchmark itself, marked as such (PLAN step 12).
        if (Server is not null && !Benchmarking) RequestFinished?.Invoke(Server.Preset, r);
    }

    /// <summary>True while the benchmark drives this screen: its requests stay out of the everyday history.</summary>
    public bool Benchmarking { get; set; }

    /// <summary>Stops the server and the proxy (used by the benchmark between presets).</summary>
    public Task ShutdownServerAsync() => StopAllAsync();

    async Task StopAllAsync()
    {
        _fixedProxy?.SetUpstream(null);
        IdleNotice = null;
        if (Server is not null) await Server.StopAsync();
        if (_proxy is not null)
        {
            await _proxy.DisposeAsync();
            _proxy = null;
        }
    }

    void Attach(ServerProcess s)
    {
        if (Server is not null)
        {
            Server.StatusChanged -= OnStatus;
            Server.LogLine -= OnLine;
        }
        while (_incoming.TryDequeue(out _)) { }
        LogLines.Clear();
        LatestLine = "";
        LogFilter = "";
        Server = s;
        Status = s.Status;
        s.StatusChanged += OnStatus;
        s.LogLine += OnLine;
    }

    void StartGpu()
    {
        if (Gpus.Count > 0 || GpuUnavailable is not null) return;
        _gpu.Sampled -= OnGpu;
        _gpu.Sampled += OnGpu;
        if (!_gpu.Start()) GpuUnavailable = _gpu.Unavailable;
    }

    void OnGpu(IReadOnlyList<GpuSample> samples) => Application.Current?.Dispatcher.BeginInvoke(() =>
    {
        foreach (var s in samples)
        {
            var vm = Gpus.FirstOrDefault(g => g.Index == s.Index);
            if (vm is null) Gpus.Add(vm = new GpuViewModel(s.Index));
            vm.Update(s);
        }
    });

    void OnStatus(ServerStatus st) => Application.Current?.Dispatcher.BeginInvoke(() =>
    {
        Status = st;
        VramBudget.ServerActive = st is ServerStatus.Starting or ServerStatus.Loading or ServerStatus.Ready or ServerStatus.Stopping;
        if (st == ServerStatus.Ready)
        {
            _lastActivityUtc = DateTime.UtcNow;
            _fixedProxy?.TouchActivity();
        }
        if (st is ServerStatus.Stopped or ServerStatus.Crashed)
        {
            _fixedProxy?.SetUpstream(null);
            IdleNotice = null;
        }
        if (st == ServerStatus.Crashed) IsLogExpanded = true; // show why
    });

    void OnLine(string line)
    {
        _incoming.Enqueue(line);
        if (_logParser?.Feed(line) is { } r) Ui(() => FinishRow(r));
    }

    /// <summary>Moves new log lines to the UI in batches and updates the uptime.</summary>
    void Tick()
    {
        var added = false;
        while (_incoming.TryDequeue(out var line))
        {
            LatestLine = line;
            if (Matches(line))
            {
                LogLines.Add(line);
                added = true;
            }
        }
        while (LogLines.Count > ServerProcess.MaxLogLines) LogLines.RemoveAt(0);
        if (added) LogAppended?.Invoke();

        PollSlots();
        if (Server?.StartedAt is { } t && IsActive)
        {
            var d = DateTime.Now - t;
            Uptime = d.TotalHours >= 1 ? $"{(int)d.TotalHours}h {d.Minutes:00}m" : $"{d.Minutes}m {d.Seconds:00}s";
        }
        CheckIdleUnload();
    }

    void CheckIdleUnload()
    {
        if (IdleUnloadMinutes <= 0 || Status != ServerStatus.Ready || Benchmarking || _idleStopping)
        {
            if (IdleNotice is not null) IdleNotice = null;
            return;
        }

        if ((_fixedProxy?.InFlightRequests ?? 0) + (_proxy?.InFlightRequests ?? 0) > 0 || Requests.Any(r => r.InProgress))
        {
            _lastActivityUtc = DateTime.UtcNow;
            IdleNotice = $"idle unload {IdleUnloadMinutes}m";
            return;
        }

        var last = _lastActivityUtc;
        foreach (var p in new[] { _fixedProxy, _proxy })
            if (p is not null && p.LastActivityUtc > last) last = p.LastActivityUtc;
        var remaining = TimeSpan.FromMinutes(IdleUnloadMinutes) - (DateTime.UtcNow - last);
        if (remaining <= TimeSpan.Zero)
        {
            _idleStopping = true;
            _incoming.Enqueue($"Unloading model after {IdleUnloadMinutes} min idle to free VRAM.");
            _ = StopAllAsync();
        }
        else
        {
            IdleNotice = $"idle unload in {Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes))}m";
        }
    }

    bool Matches(string line) =>
        LogFilter.Length == 0 || line.Contains(LogFilter, StringComparison.OrdinalIgnoreCase);

    partial void OnLogFilterChanged(string value)
    {
        LogLines.Clear();
        if (Server is null) return;
        foreach (var l in Server.LogSnapshot().Where(Matches)) LogLines.Add(l);
        LogAppended?.Invoke();
    }

    bool CanStop() => IsActive && Status != ServerStatus.Stopping;
    bool CanRestart() => Server is not null && Status != ServerStatus.Stopping;

    [RelayCommand(CanExecute = nameof(CanStop))]
    async Task Stop() => await StopAllAsync();

    [RelayCommand(CanExecute = nameof(CanRestart))]
    async Task Restart()
    {
        if (Server is null) return;
        var (preset, engine) = (Server.Preset, Server.Engine);
        await StopAllAsync();
        var problem = await LaunchAsync(preset, engine, _useProxy);
        if (problem is not null)
        {
            LatestLine = problem;
            LogLines.Add(problem);
            IsLogExpanded = true;
        }
    }

    [RelayCommand]
    void ToggleLog() => IsLogExpanded = !IsLogExpanded;

    [RelayCommand]
    void CopyLog()
    {
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, LogLines));
            LogCopied = true;
        }
        catch (Exception) { }
    }

    /// <summary>Stops the server and fixed proxy, if any, for quitting the app.</summary>
    public async Task ShutdownAsync()
    {
        _gpu.Stop();
        await StopAllAsync();
        if (_fixedProxy is not null)
        {
            await _fixedProxy.DisposeAsync();
            _fixedProxy = null;
        }
    }
}
