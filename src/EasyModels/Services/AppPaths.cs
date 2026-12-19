namespace EasyModels.Services;

/// <summary>Where this PC keeps its own data (PLAN 6.6). Nothing here is shared between PCs.</summary>
public static class AppPaths
{
    /// <summary>%LOCALAPPDATA%\EZLocal, or EZLOCAL_DATA (or the older EASYMODELS_DATA) if set (for testing with a throwaway folder).</summary>
    public static string DataFolder { get; } =
        (Environment.GetEnvironmentVariable("EZLOCAL_DATA") is { Length: > 0 } a ? a : Environment.GetEnvironmentVariable("EASYMODELS_DATA")) is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EZLocal");

    public static string File(string name)
    {
        Directory.CreateDirectory(DataFolder);
        return Path.Combine(DataFolder, name);
    }
}
