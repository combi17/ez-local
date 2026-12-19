using System.Windows;
using EasyModels.Services;
using EasyModels.ViewModels;

namespace EasyModels;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // EasyModels.exe --snapshot <folder>: draw every screen to PNG off-screen and exit (for checking the look
        // without taking over the desktop). Use EASYMODELS_DATA to point it at a throwaway data folder.
        var i = Array.IndexOf(e.Args, "--snapshot");
        if (i >= 0)
        {
            var folder = i + 1 < e.Args.Length ? e.Args[i + 1] : "snapshots";
            Snapshot.Run(folder);
            Shutdown();
            return;
        }

        // Every engine this app starts dies with it, even if the app crashes or is ended in Task Manager (PLAN 5.2).
        Native.PutAppInKillOnCloseJob();

        var vm = new MainViewModel(new SettingsStore(), new PresetStore());
        MainWindow = new MainWindow(vm);
        if (e.Args.Contains("--minimized")) MainWindow.WindowState = WindowState.Minimized;
        MainWindow.Show();

        // EasyModels.exe --launch "<preset name>": start that preset straight away (handy for desktop shortcuts).
        var li = Array.IndexOf(e.Args, "--launch");
        if (li >= 0 && li + 1 < e.Args.Length)
        {
            if (vm.FindPreset(e.Args[li + 1]) is { } preset) _ = vm.LaunchAsync(preset);
            else vm.Models.Notice = $"No preset named \"{e.Args[li + 1]}\".";
        }
    }
}
