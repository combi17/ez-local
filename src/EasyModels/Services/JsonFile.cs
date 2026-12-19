using System.Text.Json;

namespace EasyModels.Services;

/// <summary>Reads and writes one JSON file. Writes go to a temp file first so a crash never leaves half a file.</summary>
public sealed class JsonFile<T> where T : class, new()
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public JsonFile(string path) => FilePath = path;

    public string FilePath { get; }
    public bool Exists => File.Exists(FilePath);

    /// <summary>A missing file gives a new T; a broken one is kept aside as .bad and gives a new T.</summary>
    public T Load()
    {
        if (!File.Exists(FilePath)) return new T();
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(FilePath), Json) ?? new T();
        }
        catch (JsonException)
        {
            File.Copy(FilePath, FilePath + ".bad", overwrite: true);
            return new T();
        }
    }

    public void Save(T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
