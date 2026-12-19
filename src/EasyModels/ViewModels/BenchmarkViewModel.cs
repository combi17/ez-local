using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyModels.Models;
using EasyModels.Services;

namespace EasyModels.ViewModels;

/// <summary>
/// Benchmark (PLAN step 12): the same prompt on several presets, one after another. Each preset is launched, warmed
/// up with one short request, then measured over <see cref="Runs"/> requests; results show the mean and the spread.
/// Results go to history.jsonl as "benchmark" entries, which do not change the everyday averages.
/// </summary>
public partial class BenchmarkViewModel : ObservableObject
{
    public const string Prompt = "Explain in about 120 words how a river carves a valley.";
    public const int MaxTokens = 160;

    readonly MainViewModel _main;
    CancellationTokenSource? _cts;

    public ObservableCollection<BenchPick> Picks { get; } = [];
    public ObservableCollection<BenchResult> Results { get; } = [];
    [ObservableProperty] private int _runs = 3;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RunCommand))] private bool _isRunning;
    [ObservableProperty] private string _status = "";

    public BenchmarkViewModel(MainViewModel main)
    {
        _main = main;
        foreach (var p in main.Models.All) Picks.Add(new BenchPick(p));
    }

    bool CanRun => !IsRunning;

    [RelayCommand(CanExecute = nameof(CanRun))]
    async Task Run()
    {
        var chosen = Picks.Where(x => x.Selected).Select(x => x.Preset).ToList();
        if (chosen.Count == 0) { Status = "Pick at least one preset."; return; }
        IsRunning = true;
        _main.Running.Benchmarking = true;
        _cts = new CancellationTokenSource();
        Results.Clear();
        try
        {
            foreach (var p in chosen)
            {
                if (_cts.IsCancellationRequested) break;
                var row = new BenchResult(p.Name);
                Results.Add(row);
                await MeasureAsync(p, row, _cts.Token);
            }
            Status = _cts.IsCancellationRequested ? "Cancelled." : $"Done: {Results.Count} preset(s), {Runs} measured runs each, same prompt, temperature 0.";
        }
        finally
        {
            await _main.Running.ShutdownServerAsync();
            _main.Running.Benchmarking = false;
            IsRunning = false;
        }
    }

    [RelayCommand] void Cancel() { _cts?.Cancel(); Status = "Cancelling after the current request…"; }

    async Task MeasureAsync(Preset p, BenchResult row, CancellationToken ct)
    {
        var engine = _main.Settings.Current.Engines.FirstOrDefault(e => e.Id == p.EngineId && e.Kind == p.Kind);
        if (engine is null) { row.Note = "engine not set up"; return; }
        Status = $"{p.Name}: loading…";
        var started = DateTime.Now;
        var problem = await _main.Running.LaunchAsync(p, engine, useProxy: false);
        if (problem is not null) { row.Note = problem; return; }
        var server = _main.Running.Server!;
        while (server.Status is ServerStatus.Starting or ServerStatus.Loading && !ct.IsCancellationRequested) await Task.Delay(250, CancellationToken.None);
        if (server.Status != ServerStatus.Ready) { row.Note = "did not start (see the Running screen log)"; return; }
        row.LoadSeconds = (DateTime.Now - started).TotalSeconds;

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        var url = $"http://127.0.0.1:{server.EnginePort}/v1/chat/completions";
        var key = server.ApiKey();
        var gen = new List<double>(); var prompt = new List<double>(); var ttft = new List<double>();
        for (int i = 0; i <= Runs && !ct.IsCancellationRequested; i++)
        {
            Status = i == 0 ? $"{p.Name}: warm-up…" : $"{p.Name}: run {i} of {Runs}…";
            // A different seed word per run so the prompt cache cannot skip the prompt.
            var body = $$"""{"messages":[{"role":"user","content":"Run {{i}}. {{Prompt}}"}],"max_tokens":{{(i == 0 ? 16 : MaxTokens)}},"temperature":0,"stream":false}""";
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (key is not null) req.Headers.Authorization = new("Bearer", key);
            var rec = new RequestRecord();
            try
            {
                using var res = await http.SendAsync(req, CancellationToken.None);
                var stats = new ResponseStats(rec, DateTime.Now);
                stats.OnChunk(await res.Content.ReadAsByteArrayAsync(), false);
                stats.Complete((int)res.StatusCode);
                if (!res.IsSuccessStatusCode) { row.Note = $"HTTP {(int)res.StatusCode}"; return; }
            }
            catch (Exception ex) { row.Note = ex.Message; return; }
            if (i == 0) continue; // warm-up not counted
            if (rec.GenPerSecond is { } g) gen.Add(g);
            if (rec.PromptPerSecond is { } pp) prompt.Add(pp);
            if (rec.PromptTokens is { } pt && rec.PromptPerSecond is > 0) ttft.Add(pt / rec.PromptPerSecond.Value * 1000);
            _main.History.Add(new HistoryEntry
            {
                Event = "benchmark", PresetId = p.Id, ModelFile = Path.GetFileName(p.ModelPath), Time = DateTime.Now,
                PromptTokens = rec.PromptTokens, GenTokens = rec.GeneratedTokens, GenPerSecond = rec.GenPerSecond, Approximate = rec.Approximate,
            });
        }
        row.Set(gen, prompt, ttft);
        Status = $"{p.Name}: stopping…";
        await _main.Running.ShutdownServerAsync();
    }
}

public partial class BenchPick(Preset preset) : ObservableObject
{
    public Preset Preset { get; } = preset;
    public string Name => Preset.Name;
    [ObservableProperty] private bool _selected;
}

public partial class BenchResult(string name) : ObservableObject
{
    static readonly CultureInfo C = CultureInfo.InvariantCulture;
    public string Name { get; } = name;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(LoadText))] private double? _loadSeconds;
    [ObservableProperty] private string _genText = "…";
    [ObservableProperty] private string _promptText = "";
    [ObservableProperty] private string _ttftText = "";
    [ObservableProperty] private string _note = "";
    public string LoadText => LoadSeconds is { } s ? s.ToString("0.0", C) + " s" : "";

    /// <summary>Mean ± standard deviation over the measured runs.</summary>
    public static string MeanSd(List<double> v, string format)
    {
        if (v.Count == 0) return "n/a";
        var mean = v.Average();
        var sd = v.Count > 1 ? Math.Sqrt(v.Sum(x => (x - mean) * (x - mean)) / (v.Count - 1)) : 0;
        return mean.ToString(format, C) + " ± " + sd.ToString(format, C);
    }

    public void Set(List<double> gen, List<double> prompt, List<double> ttft)
    {
        GenText = MeanSd(gen, "0.0");
        PromptText = MeanSd(prompt, "0");
        TtftText = ttft.Count > 0 ? ttft.Average().ToString("0", C) + " ms" : "n/a";
    }
}
