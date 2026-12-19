using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using EasyModels.Models;
using EasyModels.ViewModels;

namespace EasyModels.Services;

/// <summary>Renders each screen of a window placed off the visible desktop into PNG files.</summary>
public static class Snapshot
{
    public static void Run(string folder, double width = 1200, double height = 780)
    {
        Directory.CreateDirectory(folder);
        var vm = new MainViewModel(new SettingsStore(), new PresetStore(), startFixedProxy: false);
        var w = new MainWindow(vm, restorePlacement: false)
        {
            SavePlacement = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000, Top = -32000, Width = width, Height = height,
            ShowInTaskbar = false, ShowActivated = false,
        };
        w.Show();
        void Shot(string name, double scroll = 0) => Render(w, Path.Combine(folder, name + ".png"), scroll);

        // Capture Step 12a first-start setup if open, then populate starter presets for remaining screens.
        if (vm.Current == Screen.Setup)
        {
            Shot("setup-step1");
            vm.Setup!.SkipSetupCommand.Execute(null);
        }
        if (vm.Models.IsEmpty)
        {
            var starters = StarterPresets.ForThisPc(vm.Settings.Current.Engines);
            if (starters.Count > 0) vm.Models.AddPresets(starters);
        }

        // Wait for the fit tags (about 1 s per llama.cpp preset).
        var fitUntil = DateTime.Now.AddSeconds(30);
        while (DateTime.Now < fitUntil && vm.Models.Groups.SelectMany(g => g.Rows).Any(r => r.Preset.Kind == Models.EngineKind.LlamaCpp && !r.HasFit))
        { Flush(); Thread.Sleep(100); }
        vm.Browse.SearchQuery = Environment.GetEnvironmentVariable("EASYMODELS_SNAPSHOT_SEARCH") ?? "";
        foreach (var screen in new[] { Screen.Models, Screen.Browse, Screen.Running, Screen.Settings })
        {
            vm.Current = screen;
            var browseUntil = DateTime.Now.AddSeconds(20); // the search, the file list and the fit tags need the network
            while (screen == Screen.Browse && DateTime.Now < browseUntil && (vm.Browse.Files.Count == 0 || vm.Browse.Files.Any(f => f.FitLabel.Contains("guess"))))
            { Flush(); Thread.Sleep(100); }
            Shot(screen.ToString().ToLowerInvariant());
        }
        vm.Current = Screen.Models;
        Shot("models-bottom", 2000);

        vm.Current = Screen.Settings;
        vm.Settings.AddEngineCommand.Execute(null);
        Shot("settings-add-engine", 380);
        vm.Settings.CancelEditCommand.Execute(null);

        vm.Current = Screen.Models;
        vm.Models.ShowImportCommand.Execute(null);
        vm.Models.ImportText = StarterPresets.Commands[4];
        Shot("models-import");
        vm.Models.ImportCommand.Execute(null); // opens the editor with the parsed preset
        var edUntil = DateTime.Now.AddSeconds(15);
        while (DateTime.Now < edUntil && (vm.Editor?.FitText is null or "" || vm.Editor.FitText.StartsWith("Checking"))) { Flush(); Thread.Sleep(100); }
        Shot("editor-imported");
        Shot("editor-imported-bottom", 2000);
        vm.Editor?.CancelCommand.Execute(null);

        vm.Models.ImportText = StarterPresets.Commands[6];
        vm.Models.ImportCommand.Execute(null);
        Shot("editor-strata");
        Shot("editor-strata-bottom", 2000);
        vm.Editor?.CancelCommand.Execute(null);

        // EASYMODELS_SNAPSHOT_BENCH="name;name": run the benchmark on those presets and capture the result.
        if (Environment.GetEnvironmentVariable("EASYMODELS_SNAPSHOT_BENCH") is { Length: > 0 } bench)
        {
            vm.Current = Screen.Models;
            vm.OpenBenchmarkCommand.Execute(null);
            foreach (var pick in vm.Benchmark!.Picks) pick.Selected = bench.Split(';').Contains(pick.Name);
            var run = vm.Benchmark.RunCommand.ExecuteAsync(null);
            while (!run.IsCompleted) { Flush(); Thread.Sleep(100); }
            File.WriteAllLines(Path.Combine(folder, "bench.txt"),
                vm.Benchmark.Results.Select(r => $"{r.Name}: load {r.LoadText}, prompt {r.PromptText}, gen {r.GenText}, ttft {r.TtftText} {r.Note}").Append(vm.Benchmark.Status));
            Shot("models-benchmark");
        }

        // EASYMODELS_SNAPSHOT_LAUNCH=<preset name>: also launch it and capture the Running screen once ready.
        if (Environment.GetEnvironmentVariable("EASYMODELS_SNAPSHOT_LAUNCH") is { Length: > 0 } name && vm.FindPreset(name) is { } p)
        {
            Native.PutAppInKillOnCloseJob();
            _ = vm.LaunchAsync(p);
            var until = DateTime.Now.AddMinutes(2);
            while (vm.Running.Status != ServerStatus.Ready && vm.Running.Status != ServerStatus.Crashed && DateTime.Now < until)
            {
                Flush();
                Thread.Sleep(200);
            }
            Thread.Sleep(600);
            Shot("running-ready");
            if (Environment.GetEnvironmentVariable("EASYMODELS_SNAPSHOT_REQUESTS") == "1")
            {
                var port = vm.Running.Server!.Port;
                var check = Task.Run(() => SendTestRequests($"http://127.0.0.1:{port}")); // off the UI thread, so arrival times are honest
                while (!check.IsCompleted) { Flush(); Thread.Sleep(50); }
                var until2 = DateTime.Now.AddSeconds(5);
                while ((vm.Running.Requests.Count < 2 || vm.Running.Requests.Any(r => r.InProgress)) && DateTime.Now < until2) { Flush(); Thread.Sleep(50); }
                var report = new List<string>(check.Result);
                foreach (var r in vm.Running.Requests)
                    report.Add($"table: {r.PathText} prompt={r.PromptText} out={r.GenText} gen_tps={r.GenTpsText} ttft={r.TtftText} status={r.StatusText}");
                report.AddRange(vm.Running.Server!.LogSnapshot().Where(l => l.Contains("eval time")).Select(l => "log: " + l));
                File.WriteAllLines(Path.Combine(folder, "requests-check.txt"), report);
                Shot("running-requests");
            }
            vm.Running.ToggleLogCommand.Execute(null);
            Shot("running-log");
            vm.Running.LogFilter = "srv";
            Shot("running-log-filtered");
            // Keep the dispatcher running while the stop finishes; blocking it here would deadlock.
            var stop = vm.Running.ShutdownAsync();
            while (!stop.IsCompleted) { Flush(); Thread.Sleep(50); }
        }
        w.Close();
    }

    /// <summary>One plain and one streamed chat request; returns when each streamed token arrived (ms).</summary>
    static async Task<List<string>> SendTestRequests(string baseUrl)
    {
        var lines = new List<string>();
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        var plain = new StringContent("""{"messages":[{"role":"user","content":"Write three sentences about rivers."}],"max_tokens":120}""",
            System.Text.Encoding.UTF8, "application/json");
        var r1 = await http.PostAsync(baseUrl + "/v1/chat/completions", plain);
        lines.Add($"plain: HTTP {(int)r1.StatusCode}, {(await r1.Content.ReadAsStringAsync()).Length} bytes");

        var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/v1/chat/completions")
        {
            Content = new StringContent("""{"messages":[{"role":"user","content":"Count from one to thirty in words, one per line."}],"max_tokens":200,"stream":true}""",
                System.Text.Encoding.UTF8, "application/json"),
        };
        using var r2 = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var arrivals = new List<long>();
        using (var reader = new StreamReader(await r2.Content.ReadAsStreamAsync()))
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) is not null)
                if (System.Text.RegularExpressions.Regex.IsMatch(line, "\"content\":\\s*\"")) arrivals.Add(sw.ElapsedMilliseconds);
        }
        lines.Add($"stream: HTTP {(int)r2.StatusCode}, {arrivals.Count} content chunks, first at {arrivals.FirstOrDefault()} ms, last at {arrivals.LastOrDefault()} ms");
        lines.Add("stream arrival ms: " + string.Join(" ", arrivals));
        return lines;
    }

    static void Render(Window w, string file, double scroll)
    {
        var root = (FrameworkElement)w.Content;
        Flush();
        foreach (var sv in FindAll<System.Windows.Controls.ScrollViewer>(root).Where(s => s.ScrollableHeight > 0))
            sv.ScrollToVerticalOffset(scroll);
        Flush();
        var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(file);
        enc.Save(f);
    }

    static void Flush() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    static IEnumerable<T> FindAll<T>(DependencyObject d) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i);
            if (c is T t) yield return t;
            foreach (var x in FindAll<T>(c)) yield return x;
        }
    }
}
