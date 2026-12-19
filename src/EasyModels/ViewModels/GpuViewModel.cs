using System.Globalization;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using EasyModels.Services;

namespace EasyModels.ViewModels;

/// <summary>One GPU on the Running screen: VRAM bar, temperature, load, power, and 60-second sparklines.</summary>
public partial class GpuViewModel : ObservableObject
{
    public const int HistorySeconds = 60;
    public const double SparkWidth = 120, SparkHeight = 24;

    readonly Queue<double> _vram = new(), _temp = new();

    public int Index { get; }

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _vramText = "";
    [ObservableProperty] private double _vramFraction;
    [ObservableProperty] private string _tempText = "";
    [ObservableProperty] private string _utilText = "";
    [ObservableProperty] private string _powerText = "";
    [ObservableProperty] private string _fanText = "";
    [ObservableProperty] private PointCollection _vramSpark = [];
    [ObservableProperty] private PointCollection _tempSpark = [];

    public GpuViewModel(int index) => Index = index;

    public void Update(GpuSample s)
    {
        Name = s.Name;
        if (s is { MemUsedMiB: { } used, MemTotalMiB: { } total } && total > 0)
        {
            VramText = $"{Gb(used)} / {Gb(total)} GB";
            VramFraction = Math.Clamp(used / total, 0, 1);
            Push(_vram, used / total);
        }
        else VramText = "n/a";
        TempText = s.TempC is { } t ? $"{t:0} °C" : "n/a";
        if (s.TempC is { } tc) Push(_temp, tc);
        UtilText = s.UtilPct is { } u ? $"{u:0} %" : "n/a";
        PowerText = s.PowerW is { } w ? (s.PowerLimitW is { } l ? $"{w:0} / {l:0} W" : $"{w:0} W") : "n/a";
        FanText = s.FanPct is { } f ? $"{f:0} %" : "n/a";
        VramSpark = Spark(_vram, 0, 1);
        TempSpark = Spark(_temp, Math.Min(30, _temp.DefaultIfEmpty(30).Min()), Math.Max(90, _temp.DefaultIfEmpty(90).Max()));
    }

    static string Gb(double mib) => (mib / 1024).ToString("0.0", CultureInfo.InvariantCulture);

    static void Push(Queue<double> q, double v)
    {
        q.Enqueue(v);
        while (q.Count > HistorySeconds) q.Dequeue();
    }

    /// <summary>Points for a polyline: newest on the right, one step per second.</summary>
    static PointCollection Spark(Queue<double> q, double min, double max)
    {
        var pts = new PointCollection();
        var step = SparkWidth / (HistorySeconds - 1);
        var x = SparkWidth - (q.Count - 1) * step;
        foreach (var v in q)
        {
            var y = SparkHeight - (Math.Clamp(v, min, max) - min) / (max - min) * SparkHeight;
            pts.Add(new Point(x, y));
            x += step;
        }
        pts.Freeze();
        return pts;
    }
}
