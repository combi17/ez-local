using EasyModels.Models;
using EasyModels.Services;

namespace EasyModels.Tests;

/// <summary>PLAN step 15: tray icon menu selection, favourite presets, and tray settings.</summary>
public class TrayTests
{
    [Fact]
    public void PickMenuPresets_prefers_favorites_and_falls_back_to_first_five()
    {
        var all = Enumerable.Range(1, 7)
            .Select(i => new Preset { Name = $"Model {i}", IsFavorite = false })
            .ToList();

        // No favourites yet -> top 5 alphabetically
        var fallback = TrayIcon.PickMenuPresets(all);
        Assert.Equal(5, fallback.Count);
        Assert.Equal("Model 1", fallback[0].Name);

        // Once favourites are starred -> only starred favourites appear
        all[2].IsFavorite = true;
        all[5].IsFavorite = true;
        var favs = TrayIcon.PickMenuPresets(all);
        Assert.Equal(2, favs.Count);
        Assert.Equal(["Model 3", "Model 6"], favs.Select(p => p.Name).ToArray());
    }

    [Fact]
    public void Preset_favorite_and_tray_settings_round_trip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ezlocal-tray-" + Guid.NewGuid().ToString("N"));
        try
        {
            var presetStore = new PresetStore(Path.Combine(dir, "presets.json"));
            presetStore.Save([new Preset { Name = "Starred", IsFavorite = true }]);
            var presetsBack = presetStore.Load();
            Assert.True(Assert.Single(presetsBack).IsFavorite);

            var settingsStore = new SettingsStore(Path.Combine(dir, "settings.json"));
            settingsStore.Save(new AppSettings { TrayIconEnabled = false, MinimizeToTrayOnClose = true });
            var settingsBack = settingsStore.Load();
            Assert.False(settingsBack.TrayIconEnabled);
            Assert.True(settingsBack.MinimizeToTrayOnClose);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (Exception) { }
        }
    }
}
