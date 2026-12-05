using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using KTPFileDistributor.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace KTPFileDistributor.Tests;

public class WatcherErrorTests
{
    private static FileWatcherWorker Worker(TempTree tree)
    {
        var settings = Options.Create(new AppSettings
        {
            WatchDirectory = tree.Watch,
            SnapshotDirectory = tree.Snapshots,
            StateDirectory = Path.Combine(tree.Root, "state")
        });
        var servers = Options.Create(new List<ServerConfig>());
        return new FileWatcherWorker(NullLogger<FileWatcherWorker>.Instance, settings, servers,
            new SftpDistributorService(NullLogger<SftpDistributorService>.Instance, settings, servers),
            new DiscordNotificationService(NullLogger<DiscordNotificationService>.Instance,
                Options.Create(new DiscordSettings { Enabled = false }), new HttpClient()),
            NullLogger<ChangeDebouncer>.Instance);
    }

    [Fact]
    public void AnErrorOtherThanAnOverflowKeepsTheWatcher()
    {
        using var tree = new TempTree();
        var worker = Worker(tree);
        worker.SetupFileWatcher();
        var before = worker.Watcher;

        worker.OnWatcherError(null, new ErrorEventArgs(new UnauthorizedAccessException("maps/private")));

        Assert.Same(before, worker.Watcher);
        Assert.True(worker.Watcher!.EnableRaisingEvents);
        worker.Watcher.Dispose();
    }

    [Fact]
    public void AnOverflowRebuildsTheWatcher()
    {
        using var tree = new TempTree();
        var worker = Worker(tree);
        worker.SetupFileWatcher();
        var before = worker.Watcher;

        worker.OnWatcherError(null, new ErrorEventArgs(new InternalBufferOverflowException()));

        Assert.NotSame(before, worker.Watcher);
        Assert.True(worker.Watcher!.EnableRaisingEvents);
        worker.Watcher.Dispose();
    }
}
