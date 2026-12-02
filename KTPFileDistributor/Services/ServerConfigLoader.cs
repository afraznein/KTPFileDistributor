using System.Text.Json;
using KTPFileDistributor.Models;

namespace KTPFileDistributor.Services;

public static class ServerConfigLoader
{
    /// <summary>
    /// Reads servers.json. A missing file means zero targets; nothing is written, because the
    /// unit's install dir is read-only and an example written here would load as real targets
    /// on the next start.
    /// </summary>
    public static List<ServerConfig> Load(string path, Action<string>? warn = null)
    {
        if (!File.Exists(path))
        {
            warn?.Invoke($"servers.json not found at {path}; starting with no targets. See servers.example.json.");
            return new List<ServerConfig>();
        }

        return JsonSerializer.Deserialize<List<ServerConfig>>(File.ReadAllText(path), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? new List<ServerConfig>();
    }
}
