using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using EasyModels.Models;

namespace EasyModels.Services;

public enum ServerStatus { Starting, Loading, Ready, Stopping, Stopped, Crashed }

/// <summary>
/// One running engine (PLAN section 5). Each instance owns its process, so several can run at once later;
/// the UI shows one in v1.
/// </summary>
public sealed class ServerProcess : IAsyncDisposable
{
    public const int MaxLogLines = 5000;

    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };
    readonly CancellationTokenSource _cts = new();
    readonly object _logLock = new();
    readonly LinkedList<string> _log = new();
    Process? _process;
    IntPtr _job;
    bool _stopRequested;
    // Strata: the launcher returns once the model serves; the server then runs on its own (checked with 0.2.30).
    bool _launcherReturned;
    Dictionary<string, long> _logSizesAtStart = [];
    int _tailing;

    public Preset Preset { get; }
    public Engine Engine { get; }
    public CommandBuilder.Result Command { get; }
    /// <summary>The address readiness is checked on (127.0.0.1 when the engine listens on all interfaces).</summary>
    public string ProbeHost { get; }
    /// <summary>The port clients use (the preset's port).</summary>
    public int Port { get; }
    public string DisplayHost { get; }

    public ServerStatus Status { get; private set; } = ServerStatus.Stopped;
    public int? ExitCode { get; private set; }
    public DateTime? StartedAt { get; private set; }
    public int? Pid => _process?.Id;

    /// <summary>Raised on a background thread.</summary>
    public event Action<ServerStatus>? StatusChanged;
    /// <summary>Raised on a background thread for each line the engine prints.</summary>
    public event Action<string>? LogLine;

    /// <summary>The port the engine itself listens on: a private one when the proxy sits in front of it.</summary>
    public int EnginePort { get; }
    public bool BehindProxy { get; }

    /// <param name="enginePort">With the proxy on: the private port the engine gets (on 127.0.0.1).</param>
    public ServerProcess(Preset preset, Engine engine, int? enginePort = null)
    {
        Preset = preset;
        Engine = engine;
        var host = preset.Kind == EngineKind.LlamaCpp ? preset.Llama.Host
                 : preset.Strata.Access is "lan" or "address" or "tailscale" ? "0.0.0.0" : null;
        DisplayHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host!;
        Port = (preset.Kind == EngineKind.LlamaCpp ? preset.Llama.Port : preset.Strata.Port)
               ?? (preset.Kind == EngineKind.LlamaCpp ? 9931 : 8080); // the engines' own defaults (--help)
        BehindProxy = enginePort is not null;
        EnginePort = enginePort ?? Port;
        ProbeHost = BehindProxy || DisplayHost is "0.0.0.0" or "::" or "[::]" ? "127.0.0.1" : DisplayHost;
        // The real key goes to the process; DisplayCommand (masked) is what the UI shows.
        Command = CommandBuilder.Build(preset, engine, Options(reveal: true));
    }

    CommandBuilder.Options Options(bool reveal) => new()
    {
        RevealSecrets = reveal,
        HostOverride = BehindProxy && Preset.Kind == EngineKind.LlamaCpp ? "127.0.0.1" : null,
        AccessOverride = BehindProxy && Preset.Kind == EngineKind.Strata && DisplayHost == "0.0.0.0" ? "local" : null,
        PortOverride = BehindProxy ? EnginePort : null,
    };

    /// <summary>A free port for the engine behind the proxy: the preset port + 10000, or the next free one (PLAN 6.1).</summary>
    public static int PrivatePortFor(int publicPort)
    {
        var start = publicPort + 10000 <= 65535 ? publicPort + 10000 : 20000;
        for (int p = start; p < Math.Min(start + 200, 65536); p++)
            if (PortProblem("127.0.0.1", p) is null) return p;
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>The command as shown to the user, with the API key masked.</summary>
    public string DisplayCommand => CommandBuilder.Build(Preset, Engine, Options(reveal: false)).Display;

    public string[] LogSnapshot()
    {
        lock (_logLock) return _log.ToArray();
    }

    /// <summary>Checks the port in plain words before starting (PLAN 5.6). Null when it is free.</summary>
    public static string? PortProblem(string host, int port)
    {
        try
        {
            var addr = host is "0.0.0.0" or "" ? IPAddress.Any : IPAddress.TryParse(host, out var a) ? a : IPAddress.Loopback;
            var l = new TcpListener(addr, port) { ExclusiveAddressUse = true };
            l.Start();
            l.Stop();
            return null;
        }
        catch (SocketException)
        {
            var pid = Native.ListenerPid(port);
            string? who = null;
            if (pid is { } id)
            {
                try { who = $"{Process.GetProcessById(id).ProcessName}.exe (process {id})"; }
                catch (Exception) { who = $"process {id}"; }
            }
            return who is null
                ? $"Port {port} is already in use by another program."
                : $"Port {port} is already in use by {who}. Stop it, or change this preset's port.";
        }
    }

    public void Start()
    {
        if (_process is not null) throw new InvalidOperationException("Already started.");
        var psi = EngineProbe.StartInfo(Command.FileName, Command.Args);
        psi.RedirectStandardInput = true; // closed on stop: a batch file then ends instead of asking a question
        psi.StandardOutputEncoding = System.Text.Encoding.UTF8;
        psi.StandardErrorEncoding = System.Text.Encoding.UTF8;

        // The engine reads the key variable itself (Strata) or gets the value (llama.cpp); either way it must see it.
        var keyVar = (Preset.Kind == EngineKind.LlamaCpp ? Preset.Llama.ApiKeyEnv : Preset.Strata.ApiKeyEnv)?.Trim();
        if (!string.IsNullOrEmpty(keyVar) && EnvVars.Get(keyVar) is { } keyValue) psi.Environment[keyVar] = keyValue;
        if (Preset.Kind == EngineKind.Strata) _logSizesAtStart = StrataLogSizes();

        AddLog("$ " + DisplayCommand);
        SetStatus(ServerStatus.Starting);
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) { AddLog(e.Data); WatchForStrataLog(e.Data); } };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) AddLog(e.Data); };
        p.Exited += (_, _) => OnExited();
        try
        {
            Native.LetChildrenReceiveCtrlC();
            p.Start();
        }
        catch (Exception ex)
        {
            AddLog("Could not start: " + ex.Message);
            ExitCode = -1;
            SetStatus(ServerStatus.Crashed);
            return;
        }
        _process = p;
        StartedAt = DateTime.Now;
        if (!Native.AppInJob) _job = Native.AssignToNewJob(p);
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        _ = PollReadinessAsync(_cts.Token);
    }

    /// <summary>Ready when /health (llama.cpp) or /v1/models (Strata) answers 200. Polled every 500 ms (PLAN 5.3).</summary>
    async Task PollReadinessAsync(CancellationToken ct)
    {
        var path = Preset.Kind == EngineKind.Strata ? "/v1/models" : "/health";
        var url = $"http://{(ProbeHost.Contains(':') ? "[" + ProbeHost + "]" : ProbeHost)}:{EnginePort}{path}";
        while (!ct.IsCancellationRequested && Status is ServerStatus.Starting or ServerStatus.Loading)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                var key = ApiKey();
                if (key is not null) req.Headers.Authorization = new("Bearer", key);
                using var res = await _http.SendAsync(req, ct);
                if (res.IsSuccessStatusCode)
                {
                    if (Status is ServerStatus.Starting or ServerStatus.Loading) SetStatus(ServerStatus.Ready);
                    if (Preset.Kind == EngineKind.Strata) _ = WatchStrataAsync(ct);
                    return;
                }
                // 503 while the model loads; anything else still means the server is up and loading.
                if (Status == ServerStatus.Starting) SetStatus(ServerStatus.Loading);
            }
            catch (HttpRequestException) { /* not listening yet */ }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { /* slow answer: try again */ }
            catch (OperationCanceledException) { return; }
            try { await Task.Delay(500, ct); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>GET a path on the engine itself (for /slots); null when it does not answer 200.</summary>
    public async Task<string?> GetEngineAsync(string path)
    {
        try
        {
            var url = $"http://{(ProbeHost.Contains(':') ? "[" + ProbeHost + "]" : ProbeHost)}:{EnginePort}{path}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            var key = ApiKey();
            if (key is not null) req.Headers.Authorization = new("Bearer", key);
            using var res = await _http.SendAsync(req);
            return res.IsSuccessStatusCode ? await res.Content.ReadAsStringAsync() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return null; }
    }

    public string? ApiKey()
    {
        var env = Preset.Kind == EngineKind.LlamaCpp ? Preset.Llama.ApiKeyEnv : Preset.Strata.ApiKeyEnv;
        return string.IsNullOrWhiteSpace(env) ? null : EnvVars.Get(env);
    }

    /// <summary>Ctrl+C first, then wait up to 5 s, then end the whole process tree (PLAN 5.4). Strata: strata launch --stop.</summary>
    public async Task StopAsync()
    {
        var p = _process;
        if (p is null || Status is ServerStatus.Stopped or ServerStatus.Crashed) return;
        _stopRequested = true;
        _cts.Cancel();
        SetStatus(ServerStatus.Stopping);
        AddLog("Stopping…");

        if (Preset.Kind == EngineKind.Strata)
        {
            await StopStrataAsync(p);
            return;
        }

        var asked = false;
        try
        {
            asked = await Task.Run(() => Native.SendCtrlC(p.Id));
            AddLog(asked ? "Sent Ctrl+C." : "Could not send Ctrl+C: " + Native.LastError);
            p.StandardInput.Close();
        }
        catch (Exception) { }

        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(asked ? 5 : 1));
        try { await p.WaitForExitAsync(wait.Token); }
        catch (OperationCanceledException)
        {
            AddLog(asked ? "Did not stop within 5 s; ending it." : "Ending it.");
            try { p.Kill(entireProcessTree: true); } catch (Exception) { }
            try { await p.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token); } catch (Exception) { }
        }
    }

    /// <summary>
    /// Strata's server outlives its launcher, so stopping means: end the launcher if it is still setting up, ask
    /// `strata launch --stop`, and if the port is still held after that, end the process holding it.
    /// </summary>
    async Task StopStrataAsync(Process launcher)
    {
        if (!_launcherReturned)
        {
            try { launcher.Kill(entireProcessTree: true); } catch (Exception) { }
        }
        try
        {
            var psi = EngineProbe.StartInfo(Engine.ExePath, ["launch", "--stop"]);
            using var stop = Process.Start(psi)!;
            var output = stop.StandardOutput.ReadToEndAsync();
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await stop.WaitForExitAsync(wait.Token);
            foreach (var l in (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) AddLog(l);
        }
        catch (Exception ex) { AddLog("strata launch --stop did not finish: " + ex.Message); }

        for (int i = 0; i < 20 && Native.ListenerPid(EnginePort) is not null; i++) await Task.Delay(250);
        if (Native.ListenerPid(EnginePort) is { } pid)
        {
            AddLog($"Port {EnginePort} is still held by process {pid}; ending it.");
            try { Process.GetProcessById(pid).Kill(entireProcessTree: true); } catch (Exception) { }
        }
        Interlocked.Exchange(ref _tailing, 2); // stop the log tail
        AddLog("Stopped.");
        SetStatus(ServerStatus.Stopped);
        Native.CloseJob(_job);
        _job = IntPtr.Zero;
    }

    /// <summary>After Ready, check every 2 s that Strata still answers; three misses in a row mean it has gone.</summary>
    async Task WatchStrataAsync(CancellationToken ct)
    {
        var url = $"http://{ProbeHost}:{EnginePort}/v1/models";
        var misses = 0;
        while (!ct.IsCancellationRequested && Status == ServerStatus.Ready)
        {
            try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { return; }
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (ApiKey() is { } key) req.Headers.Authorization = new("Bearer", key);
                using var res = await _http.SendAsync(req, ct);
                misses = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception) { misses++; }
            if (misses >= 3 && !_stopRequested)
            {
                AddLog("Strata stopped answering on port " + EnginePort + ".");
                Interlocked.Exchange(ref _tailing, 2);
                ExitCode = null; // the launcher's 0 says nothing about the server
                SetStatus(ServerStatus.Crashed);
                return;
            }
        }
    }

    static string StrataLaunchFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Strata", "launch");

    static Dictionary<string, long> StrataLogSizes()
    {
        var d = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var f in Directory.EnumerateFiles(StrataLaunchFolder, "*.engine.log")) d[f] = new FileInfo(f).Length;
        }
        catch (Exception) { }
        return d;
    }

    /// <summary>The launcher prints "Engine log  C:\...\x.engine.log"; from then on the engine's own lines come from that file.</summary>
    void WatchForStrataLog(string line)
    {
        if (Preset.Kind != EngineKind.Strata) return;
        var i = line.IndexOf("Engine log", StringComparison.Ordinal);
        if (i < 0) return;
        var rest = line[(i + "Engine log".Length)..].Trim();
        var end = rest.IndexOf(".engine.log", StringComparison.OrdinalIgnoreCase);
        if (end < 0) return;
        var path = rest[..(end + ".engine.log".Length)];
        if (Interlocked.CompareExchange(ref _tailing, 1, 0) != 0) return;
        _ = TailAsync(path, _logSizesAtStart.TryGetValue(path, out var start) ? start : 0);
    }

    async Task TailAsync(string path, long position)
    {
        AddLog("Following the engine log: " + path);
        var pending = "";
        while (Volatile.Read(ref _tailing) == 1)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length < position) position = 0; // the file was started again
                if (fs.Length > position)
                {
                    fs.Seek(position, SeekOrigin.Begin);
                    using var sr = new StreamReader(fs, System.Text.Encoding.UTF8);
                    var text = pending + await sr.ReadToEndAsync();
                    position = fs.Length;
                    var lines = text.Split('\n');
                    pending = lines[^1];
                    foreach (var l in lines[..^1]) AddLog(l.TrimEnd('\r'));
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            await Task.Delay(500);
        }
    }

    void OnExited()
    {
        try { ExitCode = _process?.ExitCode; } catch (Exception) { }
        if (Preset.Kind == EngineKind.Strata && !_stopRequested && ExitCode == 0)
        {
            // Normal for Strata with --no-tui: the launcher prints the address and returns; the server keeps running.
            try { _process?.WaitForExit(); } catch (Exception) { }
            _launcherReturned = true;
            AddLog("The Strata launcher has returned; the server keeps running on its own.");
            return;
        }
        if (Preset.Kind == EngineKind.Strata && _stopRequested) return; // StopStrataAsync reports
        _cts.Cancel();
        // Let the last output lines arrive before reporting.
        try { _process?.WaitForExit(); } catch (Exception) { }
        if (_stopRequested)
        {
            AddLog("Stopped.");
            SetStatus(ServerStatus.Stopped);
        }
        else
        {
            AddLog($"The engine exited with code {ExitCode}.");
            SetStatus(ServerStatus.Crashed);
        }
        Native.CloseJob(_job);
        _job = IntPtr.Zero;
    }

    void SetStatus(ServerStatus s)
    {
        if (Status == s) return;
        Status = s;
        StatusChanged?.Invoke(s);
    }

    void AddLog(string line)
    {
        lock (_logLock)
        {
            _log.AddLast(line);
            while (_log.Count > MaxLogLines) _log.RemoveFirst();
        }
        LogLine?.Invoke(line);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _http.Dispose();
        _cts.Dispose();
        _process?.Dispose();
    }
}
