using System.ComponentModel;
using System.Windows;
using EasyModels.Services;
using EasyModels.ViewModels;

namespace EasyModels;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel vm, bool restorePlacement = true)
    {
        InitializeComponent();
        DataContext = vm;
        _vm = vm;
        vm.Confirm = (title, body, yes) => Views.ConfirmDialog.Ask(this, title, body, yes);
        if (restorePlacement)
        {
            WindowPlacement.Restore(this);
            SetupTray();
        }
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        ContentRendered += (_, _) => { if (restorePlacement) vm.OfferApiKeys(); };
    }

    readonly MainViewModel _vm;
    TrayIcon? _tray;
    bool _closingAfterStop;
    bool _forceQuit;

    public bool SavePlacement { get; set; } = true;

    void SetupTray()
    {
        _tray = new TrayIcon
        {
            StatusLineProvider = () =>
            {
                if (_vm.Running.HasServer && _vm.Running.IsActive)
                    return $"{_vm.Running.PresetName} · {_vm.Running.StatusText}";
                return _vm.Running.FixedProxyAddress is { } addr
                    ? $"Idle · listening on {addr}"
                    : "Nothing running";
            },
            QuickLaunchProvider = () => _vm.Models.All,
            IsRunningProvider = () => _vm.Running.IsActive,
            RunningNameProvider = () => _vm.Running.PresetName,
        };
        _tray.ShowRequested += RestoreFromTray;
        _tray.LaunchRequested += p => { RestoreFromTray(); _ = _vm.LaunchAsync(p); };
        _tray.StopRequested += () => { if (_vm.Running.StopCommand.CanExecute(null)) _vm.Running.StopCommand.Execute(null); };
        _tray.QuitRequested += () => { _forceQuit = true; Close(); };

        _vm.Settings.Changed += SyncTray;
        _vm.Running.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(RunningViewModel.Status) or nameof(RunningViewModel.Server) or nameof(RunningViewModel.FixedProxyAddress))
                UpdateTrayTooltip();
        };

        SyncTray();
        UpdateTrayTooltip();
    }

    void SyncTray()
    {
        if (_tray is null) return;
        if (_vm.Settings.Current.TrayIconEnabled) _tray.Show();
        else _tray.Hide();
    }

    void UpdateTrayTooltip()
    {
        if (_tray is null) return;
        var tip = _vm.Running.HasServer && _vm.Running.IsActive
            ? $"EZ Local — {_vm.Running.PresetName} ({_vm.Running.StatusText})"
            : "EZ Local — idle";
        _tray.SetTooltip(tip);
    }

    void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        // PLAN step 15: optional minimize to tray instead of quitting.
        if (!_forceQuit && !_closingAfterStop
            && _vm.Settings.Current.TrayIconEnabled
            && _vm.Settings.Current.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        // PLAN 5.7: closing while a server runs asks first, then stops it cleanly before quitting.
        if (!_closingAfterStop && _vm.Running.IsActive)
        {
            e.Cancel = true;
            RestoreFromTray();
            var name = _vm.Running.PresetName;
            if (!Views.ConfirmDialog.Ask(this, "Stop the server and quit?", $"{name} is running.", "Stop and quit"))
            {
                _forceQuit = false;
                return;
            }
            IsEnabled = false;
            await _vm.Running.ShutdownAsync();
            _closingAfterStop = true;
            Close();
            return;
        }

        if (!_closingAfterStop && _vm.Running.FixedProxyAddress is not null)
        {
            e.Cancel = true;
            await _vm.Running.ShutdownAsync();
            _closingAfterStop = true;
            Close();
            return;
        }

        _tray?.Dispose();
        _vm.Browse.Dispose();
        if (SavePlacement) WindowPlacement.Save(this);
        base.OnClosing(e);
    }
}
