using EasyModels.Models;

namespace EasyModels.Services;

/// <summary>presets.json: the presets on this PC (PLAN 6.6).</summary>
public sealed class PresetStore
{
    public sealed class PresetFile
    {
        public List<Preset> Presets { get; set; } = [];
    }

    readonly JsonFile<PresetFile> _file;

    public PresetStore(string? path = null) => _file = new(path ?? AppPaths.File("presets.json"));

    public string FilePath => _file.FilePath;
    public List<Preset> Load() => _file.Load().Presets;
    public void Save(IEnumerable<Preset> presets) => _file.Save(new PresetFile { Presets = presets.ToList() });
}
