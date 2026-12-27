namespace KTPFileDistributor.Services;

/// <summary>
/// Held for the service's lifetime, so two distributors never share one set of state files. The
/// operating system drops it when the process ends, however it ends; the file itself stays.
/// </summary>
public sealed class InstanceLock : IDisposable
{
    internal const string FileName = "distributor.lock";

    private readonly FileStream _stream;

    private InstanceLock(FileStream stream) => _stream = stream;

    /// <returns>Null, with the reason, when the lock could not be taken.</returns>
    public static InstanceLock? TryAcquire(string stateDirectory, out string? reason)
    {
        var path = Path.Combine(stateDirectory, FileName);
        try
        {
            Directory.CreateDirectory(stateDirectory);
            // Read access is enough to lock, so a file another user's run left behind still works.
            // It follows that a lock taken does not prove the directory is writable.
            var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.None);
            StateFiles.TryMakeReadable(path);
            reason = null;
            return new InstanceLock(stream);
        }
        catch (UnauthorizedAccessException ex)
        {
            reason = $"this user cannot open the lock file {path} ({ex.Message})";
        }
        catch (IOException ex)
        {
            reason = $"another distributor is running with this state directory, or {path} cannot be locked ({ex.Message})";
        }
        return null;
    }

    public void Dispose() => _stream.Dispose();
}
