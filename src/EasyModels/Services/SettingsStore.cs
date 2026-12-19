using EasyModels.Models;

namespace EasyModels.Services;

/// <summary>settings.json: engines, models folder, proxy on/off (PLAN 6.6).</summary>
public sealed class SettingsStore
{
    readonly JsonFile<AppSettings> _file;

    public SettingsStore(string? path = null) => _file = new(path ?? AppPaths.File("settings.json"));

    public string FilePath => _file.FilePath;
    public bool Exists => _file.Exists;
    public AppSettings Load() => _file.Load();
    public void Save(AppSettings s) => _file.Save(s);
}
