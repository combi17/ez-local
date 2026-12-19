using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace EasyModels.Services;

/// <summary>One GPU at one moment, from nvidia-smi. A null field means nvidia-smi reported [N/A] or [Not Supported].</summary>
public sealed record GpuSample(
    int Index, string Name, double? MemUsedMiB, double? MemTotalMiB, double? TempC, double? UtilPct,
    double? PowerW, double? PowerLimitW, double? FanPct);

/// <summary>
/// Reads GPU memory, temperature, load and power once a second (PLAN 6.5). Uses one long-running
/// "nvidia-smi -lms 1000" process instead of starting one per second.
/// </summary>
public sealed class GpuMonitor : IDisposable
{
    public const string Query =
        "index,name,memory.used,memory.total,temperature.gpu,utilization.gpu,power.draw,power.limit,fan.speed";

    Process? _process;
    readonly Dictionary<int, GpuSample> _latest = [];

    /// <summary>Raised on a background thread with every GPU's latest sample.</summary>
    public event Action<IReadOnlyList<GpuSample>>? Sampled;

    /// <summary>Set when nvidia-smi cannot be run (no NVIDIA driver, or not on PATH).</summary>
    public string? Unavailable { get; private set; }

    public bool Start(int intervalMs = 1000)
    {
        if (_process is not null) return true;
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in new[] { "--query-gpu=" + Query, "--format=csv,noheader,nounits", "-lms", intervalMs.ToString(CultureInfo.InvariantCulture) })
                psi.ArgumentList.Add(a);
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (_, e) => { if (e.Data is not null) OnLine(e.Data); };
            p.Exited += (_, _) =>
            {
                if (_process == p) Unavailable ??= "nvidia-smi stopped reporting.";
            };
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            _process = p;
            Unavailable = null;
            return true;
        }
        catch (Win32Exception)
        {
            Unavailable = "nvidia-smi was not found, so GPU stats are not shown.";
            return false;
        }
    }

    void OnLine(string line)
    {
        var s = Parse(line);
        if (s is null) return;
        GpuSample[] all;
        lock (_latest)
        {
            _latest[s.Index] = s;
            all = [.. _latest.Values.OrderBy(x => x.Index)];
        }
        Sampled?.Invoke(all);
    }

    /// <summary>Parses one csv line: "0, NVIDIA GeForce RTX 4070 SUPER, 1195, 12282, 41, 12, 17.58, 220.00, 0".</summary>
    public static GpuSample? Parse(string line)
    {
        var f = line.Split(',').Select(x => x.Trim()).ToArray();
        if (f.Length < 9 || !int.TryParse(f[0], out var index)) return null;
        // The name may itself contain commas: the last 7 fields are numbers, the rest is the name.
        var name = string.Join(", ", f[1..^7]);
        var n = f[^7..];
        return new GpuSample(index, name, Num(n[0]), Num(n[1]), Num(n[2]), Num(n[3]), Num(n[4]), Num(n[5]), Num(n[6]));
    }

    static double? Num(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    public void Stop()
    {
        var p = _process;
        _process = null;
        if (p is null) return;
        try { if (!p.HasExited) p.Kill(); } catch (Exception) { }
        p.Dispose();
    }

    public void Dispose() => Stop();
}
