using System.Text.Json;

namespace KTPFileDistributor.Services;

internal static class StateFiles
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    /// <summary>
    /// Reads a state file. One that cannot be read or parsed is moved aside and the state starts
    /// empty: throwing here would stop the service, and systemd would restart it into the same file.
    /// </summary>
    public static T LoadOrDefault<T>(string path, Func<T> empty, Action<string>? onUnreadable = null)
    {
        if (!File.Exists(path))
            return empty();
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? empty();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var aside = $"{path}.unreadable-{DateTime.UtcNow:yyyyMMddHHmmss}";
            string where;
            try
            {
                File.Move(path, aside);
                where = $"moved to {aside}";
            }
            catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
            {
                where = $"could not be moved aside ({moveEx.Message}) and will be overwritten";
            }
            onUnreadable?.Invoke($"State file {path} is unreadable ({ex.Message}); {where}. Starting with it empty.");
            return empty();
        }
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
