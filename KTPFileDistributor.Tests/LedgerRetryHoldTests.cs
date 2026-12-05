using System.Text.Json;
using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using KTPFileDistributor.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace KTPFileDistributor.Tests;

public class DeleteHoldTests
{
    private static SftpDistributorService Distributor(TempTree tree, int holdMinutes, params ServerConfig[] servers) =>
        new(NullLogger<SftpDistributorService>.Instance,
            Options.Create(new AppSettings
            {
                WatchDirectory = tree.Watch,
                SnapshotDirectory = tree.Snapshots,
                StateDirectory = Path.Combine(tree.Root, "state"),
                DeleteHoldMinutes = holdMinutes,
                UploadRetryCount = 1,
                RetryDelayMs = 0,
                ConnectionTimeoutSeconds = 2
            }),
            Options.Create(servers.ToList()));

    [Fact]
    public async Task ADeleteIsHeldNotApplied()
    {
        using var tree = new TempTree();
        var d = Distributor(tree, 10);

        var result = await d.DistributeAsync(new[] { tree.Event("dodserver.cfg", WatcherChangeTypes.Deleted) });

        Assert.Empty(result.Files);
        var held = Assert.Single(result.HeldDeletes);
        Assert.Equal("dodserver.cfg", held.Path);
        Assert.InRange(held.DueUtc - DateTime.UtcNow, TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(10.1));
        Assert.Equal(1, d.Holds.Count);
    }

    [Fact]
    public async Task AZeroHoldAppliesTheDeleteAtOnce()
    {
        using var tree = new TempTree();
        var d = Distributor(tree, 0);

        var result = await d.DistributeAsync(new[] { tree.Event("dodserver.cfg", WatcherChangeTypes.Deleted) });

        Assert.Equal(FileOperation.Delete, Assert.Single(result.Files).Operation);
        Assert.Empty(result.HeldDeletes);
    }

    [Fact]
    public async Task TheFileComingBackCancelsTheHold()
    {
        using var tree = new TempTree();
        var d = Distributor(tree, 10);
        await d.DistributeAsync(new[] { tree.Event("foo.wad", WatcherChangeTypes.Deleted) });

        var result = await d.DistributeAsync(new[] { tree.Write("foo.wad", "back", WatcherChangeTypes.Created) });

        Assert.Equal("foo.wad", Assert.Single(result.CancelledHolds));
        Assert.Equal(0, d.Holds.Count);
    }

    [Fact]
    public void HoldsSurviveARestartAndKeepTheirFirstDueTime()
    {
        using var tree = new TempTree();
        var file = Path.Combine(tree.Root, "holds.json");
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        new DeleteHoldStore(file).Add("a.cfg", t0, TimeSpan.FromMinutes(10));
        var reloaded = new DeleteHoldStore(file);
        var again = reloaded.Add("a.cfg", t0.AddMinutes(5), TimeSpan.FromMinutes(10));

        Assert.Equal(t0.AddMinutes(10), again.DueUtc);
        Assert.Empty(reloaded.Due(t0.AddMinutes(9)));
        var due = reloaded.Due(t0.AddMinutes(10));
        Assert.Single(due);
        Assert.Equal(1, new DeleteHoldStore(file).Count);
        Assert.Single(reloaded.Remove(due));
        Assert.Equal(0, new DeleteHoldStore(file).Count);
    }

    [Fact]
    public void ReleasingAHoldThatWasPlacedAgainKeepsTheNewOne()
    {
        using var tree = new TempTree();
        var file = Path.Combine(tree.Root, "holds.json");
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var store = new DeleteHoldStore(file);
        store.Add("a.cfg", t0, TimeSpan.FromMinutes(10));
        var due = store.Due(t0.AddMinutes(10));

        store.Cancel("a.cfg");
        store.Add("a.cfg", t0.AddMinutes(10), TimeSpan.FromMinutes(10));

        Assert.False(store.IsCurrent(due[0]));
        Assert.Empty(store.Remove(due));
        Assert.Equal(t0.AddMinutes(20), new DeleteHoldStore(file).Get("a.cfg")!.DueUtc);
    }

    [Fact]
    public async Task AReleaseInterruptedBeforeItsBatchKeepsTheHoldOnDisk()
    {
        using var tree = new TempTree();
        var d = Distributor(tree, 10, Unreachable);
        d.Holds.Add("old.cfg", DateTime.UtcNow.AddMinutes(-11), TimeSpan.FromMinutes(10));
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Worker(d, tree).ReleaseDueHoldsAsync(DateTime.UtcNow, stopping.Token));

        Assert.Equal(1, d.Holds.Count);
        Assert.Equal("old.cfg", Assert.Single(
            new DeleteHoldStore(Path.Combine(tree.Root, "state", "delete-holds.json")).All()).Path);
    }

    [Fact]
    public async Task ADeleteNoTargetReceivesIsHeldAsGoingNowhere()
    {
        using var tree = new TempTree();
        var d = Distributor(tree, 10, Harness.Unreachable("game-1", "server.cfg"));

        var result = await d.DistributeAsync(new[]
        {
            tree.Event("server.cfg", WatcherChangeTypes.Deleted),
            tree.Event("maps/a.bsp", WatcherChangeTypes.Deleted)
        });

        Assert.Equal(2, result.HeldDeletes.Count);
        Assert.Equal("server.cfg", Assert.Single(result.NoTargetHolds));
        Assert.Contains("\"noTargetHolds\":[\"server.cfg\"]", PushLedger.ToLine(result));
    }

    [Fact]
    public async Task ADueHoldNoTargetReceivesIsNotReportedAsComingBack()
    {
        using var tree = new TempTree();
        var d = Distributor(tree, 10, Harness.Unreachable("game-1", "server.cfg"));
        d.Holds.Add("server.cfg", DateTime.UtcNow.AddMinutes(-11), TimeSpan.FromMinutes(10));

        var release = await Worker(d, tree).ReleaseDueHoldsAsync(DateTime.UtcNow, CancellationToken.None);

        Assert.Empty(release.CameBack);
        Assert.Equal("server.cfg", Assert.Single(release.NoTarget));
        Assert.Equal(0, d.Holds.Count);
        Assert.False(File.Exists(d.Ledger.FilePath));
    }

    private static string? Prop(object o, string name) => o.GetType().GetProperty(name)!.GetValue(o)?.ToString();

    private static IEnumerable<string> FieldNames(object embed) =>
        ((object[])embed.GetType().GetProperty("fields")!.GetValue(embed)!).Select(f => Prop(f, "name")!);

    [Fact]
    public void TheHoldEmbedDoesNotCallADeleteThatGoesNowhereFleetWide()
    {
        var due = DateTime.UtcNow.AddMinutes(10);

        var mixed = DiscordNotificationService.BuildDeleteHoldEmbed(
            new[] { ("maps/a.bsp", due), ("server.cfg", due) }, Array.Empty<string>(), new[] { "server.cfg" });
        Assert.Equal("File Distributor: fleet-wide DELETE pending", Prop(mixed, "title"));
        Assert.Contains("HELD: 1 delete(s) will apply to every server", FieldNames(mixed));
        Assert.Contains(FieldNames(mixed), n => n.StartsWith("No target receives this path: 1"));

        var nowhere = DiscordNotificationService.BuildDeleteHoldEmbed(
            new[] { ("server.cfg", due) }, Array.Empty<string>(), new[] { "server.cfg" });
        Assert.Equal("File Distributor: delete reaches no target", Prop(nowhere, "title"));
        Assert.DoesNotContain(FieldNames(nowhere), n => n.StartsWith("HELD"));

        var released = DiscordNotificationService.BuildDeleteHoldEmbed(
            Array.Empty<(string, DateTime)>(), Array.Empty<string>(), new[] { "server.cfg" });
        Assert.Equal("File Distributor: delete reaches no target", Prop(released, "title"));
        Assert.DoesNotContain(FieldNames(released), n => n.Contains("came back"));
    }

    private static DeferredWorkService Worker(SftpDistributorService d, TempTree tree) =>
        new(NullLogger<DeferredWorkService>.Instance,
            Options.Create(new AppSettings { WatchDirectory = tree.Watch }),
            d,
            new DiscordNotificationService(NullLogger<DiscordNotificationService>.Instance,
                Options.Create(new DiscordSettings { Enabled = false }), new HttpClient()));

    // Nothing listens on port 1, so the delete is attempted and fails fast.
    private static readonly ServerConfig Unreachable = new()
    {
        Name = "unreachable", Host = "127.0.0.1", Port = 1, Username = "nobody", Password = "unused", Enabled = true
    };

    [Fact]
    public async Task ADueHoldIsAppliedAsADelete()
    {
        using var tree = new TempTree();
        var d = Distributor(tree, 10, Unreachable);
        d.Holds.Add("old.cfg", DateTime.UtcNow.AddMinutes(-11), TimeSpan.FromMinutes(10));

        await Worker(d, tree).ReleaseDueHoldsAsync(DateTime.UtcNow, CancellationToken.None);

        Assert.Equal(0, d.Holds.Count);
        var line = File.ReadAllLines(d.Ledger.FilePath).Single();
        Assert.Contains("\"kind\":\"hold-release\"", line);
        Assert.Contains("\"op\":\"delete\"", line);
        // It failed on the only target, so the retry queue now owns it.
        Assert.True(d.Retries.Contains("unreachable", "old.cfg", FileOperation.Delete));
    }

    [Fact]
    public async Task ADueHoldWhoseFileCameBackIsNotApplied()
    {
        using var tree = new TempTree();
        var d = Distributor(tree, 10);
        tree.Write("old.cfg", "restored");
        d.Holds.Add("old.cfg", DateTime.UtcNow.AddMinutes(-11), TimeSpan.FromMinutes(10));

        var release = await Worker(d, tree).ReleaseDueHoldsAsync(DateTime.UtcNow, CancellationToken.None);

        Assert.Equal("old.cfg", Assert.Single(release.CameBack));
        Assert.Empty(release.NoTarget);
        Assert.Equal(0, d.Holds.Count);
        var line = File.ReadAllLines(d.Ledger.FilePath).Single();
        Assert.Contains("\"files\":[]", line);
        Assert.Contains("\"cancelledHolds\":[\"old.cfg\"]", line);
    }

    [Fact]
    public async Task ARetryPairALaterChangeOvertookIsDroppedWithoutConnecting()
    {
        using var tree = new TempTree();
        var server = new ServerConfig { Name = "game-1", Host = "192.0.2.1", Enabled = true };
        var d = Distributor(tree, 10, server);
        d.Retries.Record(new DistributionResult
        {
            Files = new List<FileChangeEvent> { new() { RelativePath = "gone.bsp", Operation = FileOperation.Upload } },
            ServerResults = new List<ServerUploadResult>
            {
                new() { ServerName = "game-1", Files = new() { "gone.bsp" }, FailedFiles = new() { "gone.bsp" } }
            }
        }, DateTime.UtcNow);

        await Worker(d, tree).RetryFailedAsync(CancellationToken.None);

        Assert.Equal(0, d.Retries.Count);
    }
}

public class RetryQueueTests
{
    private static DistributionResult Batch(FileOperation op, params ServerUploadResult[] servers) => new()
    {
        Files = new List<FileChangeEvent> { new() { RelativePath = "a.wad", Operation = op } },
        ServerResults = servers.ToList()
    };

    private static ServerUploadResult Failed(string name) => new() { ServerName = name, Files = new() { "a.wad" }, FailedFiles = new() { "a.wad" } };
    private static ServerUploadResult Landed(string name) => new() { ServerName = name, Success = true, Files = new() { "a.wad" } };

    [Fact]
    public void FailuresAreKeptOnDiskAndALaterSuccessClearsThem()
    {
        using var tree = new TempTree();
        var file = Path.Combine(tree.Root, "retry.json");
        var t = DateTime.UtcNow;

        new RetryQueue(file).Record(Batch(FileOperation.Upload, Failed("game-1"), Landed("game-2")), t);
        var reloaded = new RetryQueue(file);
        Assert.True(reloaded.Contains("game-1", "a.wad", FileOperation.Upload));
        Assert.False(reloaded.Contains("game-2", "a.wad", FileOperation.Upload));

        reloaded.Record(Batch(FileOperation.Upload, Landed("game-1")), t);
        Assert.Equal(0, new RetryQueue(file).Count);
    }

    [Fact]
    public void ASkippedServerNeverQueues()
    {
        using var tree = new TempTree();
        var q = new RetryQueue(Path.Combine(tree.Root, "retry.json"));

        q.Record(Batch(FileOperation.Upload, new ServerUploadResult { ServerName = "fastdl", Success = true, Skipped = true }), DateTime.UtcNow);

        Assert.Equal(0, q.Count);
    }

    [Fact]
    public void AFailureForTheOtherOperationReplacesThePair()
    {
        using var tree = new TempTree();
        var q = new RetryQueue(Path.Combine(tree.Root, "retry.json"));

        q.Record(Batch(FileOperation.Upload, Failed("game-1")), DateTime.UtcNow);
        q.Record(Batch(FileOperation.Delete, Failed("game-1")), DateTime.UtcNow);

        Assert.True(q.Contains("game-1", "a.wad", FileOperation.Delete));
        Assert.Equal(1, q.Count);
    }
}

public class PushLedgerTests
{
    [Fact]
    public void ALineCarriesPathOperationMd5AndPerTargetResult()
    {
        var result = new DistributionResult
        {
            Kind = "change",
            Files = new List<FileChangeEvent>
            {
                new() { RelativePath = "maps/a.bsp", Operation = FileOperation.Upload, Md5 = "0123456789abcdef0123456789abcdef", FileSize = 5 },
                new() { RelativePath = "old.cfg", Operation = FileOperation.Delete }
            },
            ServerResults = new List<ServerUploadResult>
            {
                new() { ServerName = "game-1", Success = true, Files = new() { "maps/a.bsp", "old.cfg" } },
                new() { ServerName = "game-2", Files = new() { "maps/a.bsp" }, FailedFiles = new() { "maps/a.bsp" }, ErrorMessage = "timeout" },
                new() { ServerName = "fastdl", Success = true, Skipped = true }
            }
        };

        using var doc = JsonDocument.Parse(PushLedger.ToLine(result));
        var root = doc.RootElement;

        Assert.DoesNotContain('\n', PushLedger.ToLine(result));
        Assert.Equal("upload", root.GetProperty("files")[0].GetProperty("op").GetString());
        Assert.Equal("0123456789abcdef0123456789abcdef", root.GetProperty("files")[0].GetProperty("md5").GetString());
        Assert.Equal("delete", root.GetProperty("files")[1].GetProperty("op").GetString());
        var targets = root.GetProperty("targets");
        Assert.Equal("ok", targets[0].GetProperty("result").GetString());
        Assert.Equal("failed", targets[1].GetProperty("result").GetString());
        Assert.Equal("maps/a.bsp", targets[1].GetProperty("failedFiles")[0].GetString());
        Assert.Equal("skipped", targets[2].GetProperty("result").GetString());
    }

    [Fact]
    public void TheEmbedShowsTheShortMd5()
    {
        var svc = new DiscordNotificationService(NullLogger<DiscordNotificationService>.Instance,
            Options.Create(new DiscordSettings()), new HttpClient());
        var embed = svc.BuildResultEmbed(new DistributionResult
        {
            Files = new List<FileChangeEvent> { new() { RelativePath = "a.wad", FileSize = 1024, Md5 = "0123456789abcdef0123456789abcdef" } },
            ServerResults = new List<ServerUploadResult> { new() { ServerName = "g", Success = true } }
        });

        var fields = (object[])embed.GetType().GetProperty("fields")!.GetValue(embed)!;
        var files = (string)fields[0].GetType().GetProperty("value")!.GetValue(fields[0])!;
        Assert.Contains("- UPLOADED `a.wad` (1.0 KB, md5 01234567)", files);
    }

    [Fact]
    public void AStateDirectoryInsideTheWatchTreeIsRefused()
    {
        var settings = new AppSettings { WatchDirectory = "/home/dod/distribute", StateDirectory = "/home/dod/distribute/state" };
        var d = new SftpDistributorService(NullLogger<SftpDistributorService>.Instance,
            Options.Create(settings), Options.Create(new List<ServerConfig>()));

        Assert.False(BatchSnapshot.IsUnder(d.StateDirectory, settings.WatchDirectory));
    }
}

public class VerifyCommandTests
{
    [Fact]
    public void ParseReadsTheFlags()
    {
        Assert.Null(VerifyCommand.Parse(new[] { "--other" }));
        var o = VerifyCommand.Parse(new[] { "--verify", "--prefix", "maps/", "--server", "KTP - Atlanta 1" })!;
        Assert.Equal("maps/", o.Prefix);
        Assert.Equal("KTP - Atlanta 1", o.Server);
    }

    [Fact]
    public void ClassifyOnlyDownloadsWhenSizesAgree()
    {
        var downloads = 0;
        string Remote(string md5) { downloads++; return md5; }

        Assert.Equal(DriftKind.Missing, VerifyCommand.Classify(5, "aa", false, -1, () => Remote("aa")));
        Assert.Equal(DriftKind.Size, VerifyCommand.Classify(5, "aa", true, 6, () => Remote("aa")));
        Assert.Equal(0, downloads);
        Assert.Equal(DriftKind.Md5, VerifyCommand.Classify(5, "aa", true, 5, () => Remote("bb")));
        Assert.Equal(DriftKind.Ok, VerifyCommand.Classify(5, "AA", true, 5, () => Remote("aa")));
    }

    [Fact]
    public void LocalFilesHonourWatchPatternsAndPrefix()
    {
        using var tree = new TempTree();
        tree.Write("maps/a.bsp", "x");
        tree.Write("maps/notes.md", "x");
        tree.Write("dodserver.cfg", "x");

        var settings = new AppSettings { WatchDirectory = tree.Watch, WatchPatterns = new() { "*.bsp", "*.cfg" } };

        Assert.Equal(new[] { "dodserver.cfg", "maps/a.bsp" }, VerifyCommand.LocalFiles(settings, null));
        Assert.Equal(new[] { "maps/a.bsp" }, VerifyCommand.LocalFiles(settings, "maps/"));
    }
}
