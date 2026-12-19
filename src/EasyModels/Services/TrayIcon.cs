using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using EasyModels.Models;

namespace EasyModels.Services;

/// <summary>
/// Small Windows notification-area (tray) icon using Shell_NotifyIconW and a dark WPF ContextMenu (PLAN step 15).
/// Zero WinForms or third-party dependencies.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    const int WmApp = 0x8000;
    const int WmTray = WmApp + 1;
    const int WmLButtonUp = 0x0202;
    const int WmLButtonDblClk = 0x0203;
    const int WmRButtonUp = 0x0205;
    const int WmContextMenu = 0x007B;

    const uint NimAdd = 0x00000000;
    const uint NimModify = 0x00000001;
    const uint NimDelete = 0x00000002;
    const uint NifMessage = 0x00000001;
    const uint NifIcon = 0x00000002;
    const uint NifTip = 0x00000004;

    const uint ImageIcon = 1;
    const uint LrLoadFromFile = 0x0010;
    const uint IdTrayIcon = 1;

    readonly uint _taskbarCreatedMsg;
    HwndSource? _source;
    IntPtr _hIcon;
    bool _added;
    string _tooltip = "EZ Local";

    public Func<string>? StatusLineProvider { get; set; }
    public Func<IReadOnlyList<Preset>>? QuickLaunchProvider { get; set; }
    public Func<bool>? IsRunningProvider { get; set; }
    public Func<string?>? RunningNameProvider { get; set; }

    public event Action? ShowRequested;
    public event Action<Preset>? LaunchRequested;
    public event Action? StopRequested;
    public event Action? QuitRequested;

    public TrayIcon()
    {
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
    }

    public void Show()
    {
        if (_added) return;
        EnsureWindow();
        EnsureIcon();
        if (_source is null) return;

        var data = MakeData(NifMessage | NifIcon | NifTip);
        _added = Shell_NotifyIconW(NimAdd, ref data);
    }

    public void Hide()
    {
        if (!_added || _source is null) return;
        var data = MakeData(0);
        Shell_NotifyIconW(NimDelete, ref data);
        _added = false;
    }

    public void SetTooltip(string text)
    {
        _tooltip = Truncate(text, 127);
        if (!_added || _source is null) return;
        var data = MakeData(NifTip);
        Shell_NotifyIconW(NimModify, ref data);
    }

    /// <summary>Selects presets to show in the tray right-click menu: starred favourites first, else top 5.</summary>
    public static IReadOnlyList<Preset> PickMenuPresets(IReadOnlyList<Preset> all, int fallbackMax = 5)
    {
        var favs = all.Where(p => p.IsFavorite).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (favs.Count > 0) return favs;
        return all.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Take(fallbackMax).ToList();
    }

    void EnsureWindow()
    {
        if (_source is not null) return;
        var p = new HwndSourceParameters("EZLocalTrayHost") { Width = 0, Height = 0, WindowStyle = 0 };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);
    }

    void EnsureIcon()
    {
        if (_hIcon != IntPtr.Zero) return;
        try
        {
            var iconPath = AppPaths.File("tray.ico");
            if (!File.Exists(iconPath))
            {
                var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
                if (info is not null)
                {
                    using var src = info.Stream;
                    using var dst = File.Create(iconPath);
                    src.CopyTo(dst);
                }
            }
            if (File.Exists(iconPath))
                _hIcon = LoadImageW(IntPtr.Zero, iconPath, ImageIcon, 16, 16, LrLoadFromFile);
        }
        catch (Exception) { }
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg && _added)
        {
            // Explorer restarted: re-add the tray icon.
            var data = MakeData(NifMessage | NifIcon | NifTip);
            Shell_NotifyIconW(NimAdd, ref data);
            handled = true;
            return IntPtr.Zero;
        }
        if (msg == WmTray)
        {
            var ev = (int)lParam & 0xFFFF;
            if (ev is WmLButtonUp or WmLButtonDblClk)
            {
                ShowRequested?.Invoke();
                handled = true;
            }
            else if (ev is WmRButtonUp or WmContextMenu)
            {
                OpenContextMenu();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    void OpenContextMenu()
    {
        if (_source is null) return;
        var menu = new ContextMenu();

        var statusItem = new MenuItem { Header = StatusLineProvider?.Invoke() ?? "Nothing running", IsEnabled = false };
        menu.Items.Add(statusItem);
        menu.Items.Add(new Separator());

        var allPresets = QuickLaunchProvider?.Invoke() ?? [];
        var quick = PickMenuPresets(allPresets);
        if (quick.Count > 0)
        {
            var headerLabel = allPresets.Any(p => p.IsFavorite) ? "Launch favourite" : "Launch preset";
            menu.Items.Add(new MenuItem { Header = headerLabel, IsEnabled = false });
            foreach (var preset in quick)
            {
                var p = preset;
                var item = new MenuItem { Header = "  " + p.Name };
                item.Click += (_, _) => LaunchRequested?.Invoke(p);
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
        }

        if (IsRunningProvider?.Invoke() == true)
        {
            var runningName = RunningNameProvider?.Invoke();
            var stop = new MenuItem { Header = string.IsNullOrEmpty(runningName) ? "Stop server" : $"Stop {runningName}" };
            stop.Click += (_, _) => StopRequested?.Invoke();
            menu.Items.Add(stop);
            menu.Items.Add(new Separator());
        }

        var show = new MenuItem { Header = "Show EZ Local" };
        show.Click += (_, _) => ShowRequested?.Invoke();
        menu.Items.Add(show);

        var quit = new MenuItem { Header = "Quit" };
        quit.Click += (_, _) => QuitRequested?.Invoke();
        menu.Items.Add(quit);

        // Required on Windows so clicking outside the tray context menu dismisses it immediately.
        SetForegroundWindow(_source.Handle);
        menu.IsOpen = true;
    }

    NOTIFYICONDATAW MakeData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _source!.Handle,
        uID = IdTrayIcon,
        uFlags = flags,
        uCallbackMessage = WmTray,
        hIcon = _hIcon,
        szTip = _tooltip,
    };

    static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    public void Dispose()
    {
        Hide();
        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source.Dispose();
            _source = null;
        }
        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr LoadImageW(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hWnd);
}
