using System.Text.Json;
using System.Windows;

namespace EasyModels.Services;

/// <summary>Remembers the main window's size and position in window.json (PLAN section 8).</summary>
public sealed class WindowPlacement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }

    static string FilePath => AppPaths.File("window.json");

    public static void Restore(Window w)
    {
        try
        {
            if (!System.IO.File.Exists(FilePath)) return;
            var p = JsonSerializer.Deserialize<WindowPlacement>(System.IO.File.ReadAllText(FilePath));
            if (p is null || p.Width < w.MinWidth || p.Height < w.MinHeight) return;

            // Only restore if the window would still be visible on the current desktop.
            var desk = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            if (!desk.IntersectsWith(new Rect(p.Left, p.Top, p.Width, p.Height))) return;

            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.Left = p.Left; w.Top = p.Top; w.Width = p.Width; w.Height = p.Height;
            if (p.Maximized) w.WindowState = WindowState.Maximized;
        }
        catch (Exception) { /* a broken file just means default placement */ }
    }

    public static void Save(Window w)
    {
        try
        {
            var r = w.WindowState == WindowState.Normal ? new Rect(w.Left, w.Top, w.Width, w.Height) : w.RestoreBounds;
            var p = new WindowPlacement
            {
                Left = r.Left, Top = r.Top, Width = r.Width, Height = r.Height,
                Maximized = w.WindowState == WindowState.Maximized,
            };
            System.IO.File.WriteAllText(FilePath, JsonSerializer.Serialize(p));
        }
        catch (Exception) { }
    }
}
