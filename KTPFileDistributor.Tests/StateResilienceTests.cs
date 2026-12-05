using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using KTPFileDistributor.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace KTPFileDistributor.Tests;

public class StateResilienceTests
{
    // Nothing listens on port 1, so an upload is attempted and fails fast.
    private static readonly ServerConfig Unreachable = new()
    {
        Name = "unreachable", Host = "127.0.0.1", Port = 1, Username = "nobody", Password = "unused", Enabled = true
    };

    private static string StateDir(TempTree tree) => Path.Combine(tree.Root, "state");

    private static AppSettings Settings(TempTree tree) => new()
    {
        WatchDirectory = tree.Watch,
        SnapshotDirectory = tree.Snapshots,
        StateDirectory = StateDir(tree),
        DeleteHoldMinutes = 10,
        UploadRetryCount = 1,
        RetryDelayMs = 0,
        ConnectionTimeoutSeconds = 2
    };

    private static SftpDistributorService Distributor(TempTree tree, params ServerConfig[] servers) =>
        new(NullLogger<SftpDistributorService>.Instance, Options.Create(Settings(tree)), Options.Create(servers.ToList()));

    // A directory where the store writes its temp file makes every save of that store fail.
    private static void BreakSaves(TempTree tree, string stateFile) =>
        Directory.CreateDirectory(Path.Combine(StateDir(tree), stateFile + ".tmp"));

    [Fact]
    public async Task AHoldThatCannotBeSavedStillSendsTheRestOfTheBatch()
    {
        using var tree = new TempTree();
        var d = Distributor(tree, Unreachable);
        BreakSaves(tree, "delete-holds.json");

        var result = await d.DistributeAsync(new[]
        {
            tree.Event("old.cfg", WatcherChangeTypes.Deleted),
            tree.Write("new.wad", "bytes", WatcherChangeTypes.Created)
        });

        Assert.Equal("new.wad", Assert.Single(result.Files).RelativePath);
        Assert.Equal("new.wad", Assert.Single(Assert.Single(result.ServerResults).Files));
        Assert.Equal("old.cfg", Assert.Single(result.HeldDeletes).Path);
        // Still held in memory, so it is not applied early.
        Assert.Equal(1, d.Holds.Count);
    }

    [Fact]
    public async Task AHoldCancelThatCannotBeSavedStillSendsTheFile()
    {
        using var tree = new TempTree();
        var d = Distributor(tree);
        await d.DistributeAsync(new[] { tree.Event("foo.wad", WatcherChangeTypes.Deleted) });
        BreakSaves(tree, "delete-holds.json");

        var result = await d.DistributeAsync(new[] { tree.Write("foo.wad", "back", WatcherChangeTypes.Created) });

        Assert.Equal("foo.wad", Assert.Single(result.CancelledHolds));
        Assert.Equal("foo.wad", Assert.Single(result.Files).RelativePath);
        Assert.Equal(0, d.Holds.Count);
    }

    [Theory]
    [InlineData("retry-queue.json", "")]
    [InlineData("delete-holds.json", "[{\"path\": ")]
    [InlineData("last-sent.json", "not json")]
    public void AnUnreadableStateFileIsMovedAsideAndTheServiceStarts(string stateFile, string content)
    {
        using var tree = new TempTree();
        Directory.CreateDirectory(StateDir(tree));
        var path = Path.Combine(StateDir(tree), stateFile);
        File.WriteAllText(path, content);

        var d = Distributor(tree);

        Assert.Equal(0, d.Retries.Count);
        Assert.Equal(0, d.Holds.Count);
        Assert.Equal(0, d.LastSent.Count);
        Assert.False(File.Exists(path));
        var aside = Assert.Single(Directory.GetFiles(StateDir(tree), stateFile + ".unreadable-*"));
        Assert.Equal(content, File.ReadAllText(aside));
    }

    [Fact]
    public void AReadableStateFileIsStillLoaded()
    {
        using var tree = new TempTree();
        new DeleteHoldStore(Path.Combine(StateDir(tree), "delete-holds.json"))
            .Add("a.cfg", DateTime.UtcNow, TimeSpan.FromMinutes(10));

        Assert.Equal(1, Distributor(tree).Holds.Count);
        Assert.Empty(Directory.GetFiles(StateDir(tree), "*.unreadable-*"));
    }

    [Fact]
    public async Task AFileThatCouldNotBeSnapshottedIsQueuedForEveryTargetThatTakesIt()
    {
        using var tree = new TempTree();
        var fastdl = new ServerConfig
        {
            Name = "fastdl", Host = "127.0.0.1", Port = 1, Username = "nobody", Password = "unused", Enabled = true,
            IncludePatterns = new() { "*.wad" }
        };
        var d = Distributor(tree, Unreachable, fastdl);
        var change = tree.Write("dodserver.cfg", "rcon", WatcherChangeTypes.Changed);

        DistributionResult result;
        // An exclusive open makes the snapshot copy fail the way an unreadable file does.
        using (File.Open(change.FullPath, FileMode.Open, FileAccess.Read, FileShare.None))
            result = await d.DistributeAsync(new[] { change });

        Assert.Single(result.SnapshotFailures);
        Assert.True(d.Retries.Contains("unreachable", "dodserver.cfg", FileOperation.Upload));
        // FastDL does not take a .cfg, so nothing is owed there.
        Assert.False(d.Retries.Contains("fastdl", "dodserver.cfg", FileOperation.Upload));
        Assert.Equal(1, d.Retries.Count);
    }

    [Fact]
    public async Task AFileGoneWithoutADeleteIsNotQueued()
    {
        using var tree = new TempTree();
        var d = Distributor(tree, Unreachable);

        var result = await d.DistributeAsync(new[] { tree.Event("vanished.wad", WatcherChangeTypes.Changed) });

        Assert.Single(result.SnapshotFailures);
        Assert.Equal(0, d.Retries.Count);
    }

    [Fact]
    public async Task AQueuedSnapshotFailureIsSentOnTheNextRetryPass()
    {
        using var tree = new TempTree();
        var d = Distributor(tree, Unreachable);
        var change = tree.Write("maps/a.bsp", "map", WatcherChangeTypes.Changed);
        using (File.Open(change.FullPath, FileMode.Open, FileAccess.Read, FileShare.None))
            await d.DistributeAsync(new[] { change });

        var worker = new DeferredWorkService(NullLogger<DeferredWorkService>.Instance,
            Options.Create(Settings(tree)), d,
            new DiscordNotificationService(NullLogger<DiscordNotificationService>.Instance,
                Options.Create(new DiscordSettings { Enabled = false }), new HttpClient()));
        var pass = await worker.RetryFailedAsync(CancellationToken.None);

        // Readable now, so the retry snapshots it and gives it to the target.
        Assert.NotNull(pass.Result);
        Assert.Empty(pass.Result!.SnapshotFailures);
        Assert.Equal("maps/a.bsp", Assert.Single(Assert.Single(pass.Result.ServerResults).Files));
    }
}
