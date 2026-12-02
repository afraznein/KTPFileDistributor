using System.Text.Json;

namespace KTPFileDistributor.Services;

internal static class StateFiles
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static T LoadOrDefault<T>(string path, Func<T> empty)
    {
        if (!File.Exists(path))
            return empty();
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? empty();
    }

    // Write then rename, so a crash mid-write leaves the previous state rather than a torn file.
    public static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Json));
        File.Move(temp, path, overwrite: true);
    }
}
