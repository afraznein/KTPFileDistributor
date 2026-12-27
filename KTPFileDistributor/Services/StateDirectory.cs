using KTPFileDistributor.Config;

namespace KTPFileDistributor.Services;

/// <summary>
/// Where the state files live, worked out without opening any of them: opening a state file moves
/// an unreadable one aside, which only the running service may do.
/// </summary>
public static class StateDirectory
{
    public static string Resolve(AppSettings settings, Action<string>? onRefused = null)
    {
        var fallback = Path.Combine(AppContext.BaseDirectory, "logs");
        if (string.IsNullOrWhiteSpace(settings.StateDirectory))
            return fallback;
        if (BatchSnapshot.IsUnder(settings.StateDirectory, settings.WatchDirectory))
        {
            // Anything written under the watch tree is distributed to every host.
            onRefused?.Invoke($"StateDirectory {settings.StateDirectory} is inside the watch tree; using {fallback}");
            return fallback;
        }
        return settings.StateDirectory;
    }
}
