using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using KTPFileDistributor.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace KTPFileDistributor.Tests;

internal static class Harness
{
    // Nothing listens on port 1, so every send is attempted and fails fast.
    public static ServerConfig Unreachable(string name, params string[] exclude) => new()
    {
        Name = name, Host = "127.0.0.1", Port = 1, Username = "nobody", Password = "unused", Enabled = true,
        ExcludePatterns = exclude.ToList()
    };

    public static AppSettings Settings(TempTree tree, params string[] watchPatterns) => new()
    {
        WatchDirectory = tree.Watch,
        SnapshotDirectory = tree.Snapshots,
        StateDirectory = Path.Combine(tree.Root, "state"),
        WatchPatterns = watchPatterns.ToList(),
        DeleteHoldMinutes = 10,
        UploadRetryCount = 1,
        RetryDelayMs = 0,
        ConnectionTimeoutSeconds = 2
    };

    public static SftpDistributorService Distributor(AppSettings settings, params ServerConfig[] servers) =>
        new(NullLogger<SftpDistributorService>.Instance, Options.Create(settings), Options.Create(servers.ToList()));

    public static DeferredWorkService Worker(SftpDistributorService d, AppSettings settings) =>
        new(NullLogger<DeferredWorkService>.Instance, Options.Create(settings), d,
            new DiscordNotificationService(NullLogger<DiscordNotificationService>.Instance,
                Options.Create(new DiscordSettings { Enabled = false }), new HttpClient()));

    /// <summary>A ten-minute hold whose warning Discord accepted at that time.</summary>
    public static void AnnouncedHold(SftpDistributorService d, string path, DateTime atUtc) =>
        d.Holds.MarkAnnounced(new[] { d.Holds.Add(path, atUtc, TimeSpan.FromMinutes(10)) }, atUtc, TimeSpan.FromMinutes(10));

    /// <summary>What a batch that landed these bytes on these targets looks like.</summary>
    public static DistributionResult Landed(string path, string md5, params string[] servers) => new()
    {
        Files = new List<FileChangeEvent> { new() { RelativePath = path, Operation = FileOperation.Upload, Md5 = md5 } },
        ServerResults = servers.Select(s => new ServerUploadResult { ServerName = s, Success = true, Files = new() { path } }).ToList()
    };

    public static string[] Given(DistributionResult r) =>
        r.ServerResults.Where(s => !s.Skipped).Select(s => s.ServerName).OrderBy(n => n).ToArray();
}

public class RetryAlertTests
{
    private static DistributionResult Batch(string kind, params ServerUploadResult[] servers) => new()
    {
        Kind = kind,
        Files = new List<FileChangeEvent> { new() { RelativePath = "a.wad", Operation = FileOperation.Upload } },
        ServerResults = servers.ToList()
    };

    private static ServerUploadResult Failed(string name) => new() { ServerName = name, Files = new() { "a.wad" }, FailedFiles = new() { "a.wad" } };
    private static ServerUploadResult Landed(string name) => new() { ServerName = name, Success = true, Files = new() { "a.wad" } };

    [Fact]
    public void AFirstRetryFailureAlertsOnceAndRepeatsAreSilent()
    {
        using var tree = new TempTree();
        var q = new RetryQueue(Path.Combine(tree.Root, "retry.json"));
        var t = DateTime.UtcNow;

        var first = q.Record(Batch("retry", Failed("game-1")), t);
        var second = q.Record(Batch("retry", Failed("game-1")), t.AddMinutes(5));
        var third = q.Record(Batch("retry", Failed("game-1")), t.AddMinutes(10));

        Assert.Equal(new RetryPair("game-1", "a.wad", FileOperation.Upload, 1, t), Assert.Single(first.FirstFailures));
        Assert.Empty(second.FirstFailures);
        Assert.Empty(third.FirstFailures);
        Assert.Equal(3, q.All().Single().Failures);
    }

    [Fact]
    public void AnAlertedPairThatLandsIsReportedRecoveredOnce()
    {
        using var tree = new TempTree();
        var q = new RetryQueue(Path.Combine(tree.Root, "retry.json"));
        q.Record(Batch("retry", Failed("game-1")), DateTime.UtcNow);

        var landed = q.Record(Batch("retry", Landed("game-1")), DateTime.UtcNow);
        var again = q.Record(Batch("retry", Landed("game-1")), DateTime.UtcNow);

        Assert.Equal("game-1", Assert.Single(landed.Recovered).Server);
        Assert.Empty(again.Recovered);
        Assert.Equal(0, q.Count);
    }

    [Fact]
    public void ARestartKeepsTheAlertedState()
    {
        using var tree = new TempTree();
        var file = Path.Combine(tree.Root, "retry.json");
        new RetryQueue(file).Record(Batch("retry", Failed("game-1")), DateTime.UtcNow);

        var reloaded = new RetryQueue(file);
        Assert.True(reloaded.All().Single().Alerted);
        Assert.Empty(reloaded.Record(Batch("retry", Failed("game-1")), DateTime.UtcNow).FirstFailures);
        Assert.Single(new RetryQueue(file).Record(Batch("retry", Landed("game-1")), DateTime.UtcNow).Recovered);
    }

    [Fact]
    public void AChangeBatchFailureIsAlertedByItsOwnEmbedSoTheRetryStaysQuiet()
    {
        using var tree = new TempTree();
        var q = new RetryQueue(Path.Combine(tree.Root, "retry.json"));

        var change = q.Record(Batch("change", Failed("game-1")), DateTime.UtcNow);
        var retry = q.Record(Batch("retry", Failed("game-1")), DateTime.UtcNow);

        Assert.Empty(change.FirstFailures);
        Assert.Empty(retry.FirstFailures);
        Assert.True(q.All().Single().Alerted);
    }

    [Fact]
    public void AQueueWrittenBeforeAlertsExistedAlertsOnceThenGoesQuiet()
    {
        using var tree = new TempTree();
        var file = Path.Combine(tree.Root, "retry.json");
        File.WriteAllText(file, """[{"server":"game-1","path":"a.wad","operation":0,"failures":40}]""");
        var q = new RetryQueue(file);

        Assert.Single(q.Record(Batch("retry", Failed("game-1")), DateTime.UtcNow).FirstFailures);
        Assert.Empty(q.Record(Batch("retry", Failed("game-1")), DateTime.UtcNow).FirstFailures);
    }

    [Fact]
    public async Task ARetryPassAgainstADownHostAlertsOnTheFirstPassOnly()
    {
        using var tree = new TempTree();
        var settings = Harness.Settings(tree);
        tree.Write("a.wad", "bytes");
        // A pair inherited without an alert, so the first pass is the one that names it.
        Directory.CreateDirectory(settings.StateDirectory);
        File.WriteAllText(Path.Combine(settings.StateDirectory, "retry-queue.json"),
            """[{"server":"game-1","path":"a.wad","operation":0}]""");
        var fresh = Harness.Distributor(settings, Harness.Unreachable("game-1"));
        var worker = Harness.Worker(fresh, settings);

        var first = await worker.RetryFailedAsync(CancellationToken.None);
        var second = await worker.RetryFailedAsync(CancellationToken.None);

        Assert.Single(first.Result!.RetryFirstFailures);
        Assert.Empty(second.Result!.RetryFirstFailures);
        Assert.Equal(1, fresh.Retries.Count);
        // The second pass repeats the first, so the ledger does not grow while the host stays down.
        Assert.Single(File.ReadAllLines(fresh.Ledger.FilePath));
    }

    [Fact]
    public async Task APairWhosePathIsNowExcludedOnItsTargetIsDroppedWithoutConnecting()
    {
        using var tree = new TempTree();
        var settings = Harness.Settings(tree);
        tree.Write("configs/servername.cfg", "x");
        var excluding = new ServerConfig { Name = "game-1", Host = "192.0.2.1", Enabled = true, ExcludePatterns = new() { "*.cfg" } };
        var d = Harness.Distributor(settings, excluding);
        d.Retries.Record(new DistributionResult
        {
            Kind = "change",
            Files = new List<FileChangeEvent> { new() { RelativePath = "configs/servername.cfg", Operation = FileOperation.Upload } },
            ServerResults = new List<ServerUploadResult>
            {
                new() { ServerName = "game-1", Files = new() { "configs/servername.cfg" }, FailedFiles = new() { "configs/servername.cfg" } }
            }
        }, DateTime.UtcNow);

        var pass = await Harness.Worker(d, settings).RetryFailedAsync(CancellationToken.None);

        Assert.Equal(0, d.Retries.Count);
        Assert.Null(pass.Result);
        Assert.Equal("configs/servername.cfg", Assert.Single(pass.DroppedAfterAlert).Path);
    }

    [Fact]
    public void TheRetryEmbedsNameFirstFailuresInRedAndLandingsInGreen()
    {
        var pair = new RetryPair("game-1", "maps/a.bsp", FileOperation.Upload);
        var embeds = DiscordNotificationService.BuildRetryStateEmbeds(new[] { pair }, new[] { pair }, Array.Empty<RetryPair>(), 5);

        Assert.Equal(2, embeds.Count);
        Assert.Equal(15548997, (int)embeds[0].GetType().GetProperty("color")!.GetValue(embeds[0])!);
        Assert.Equal(5763719, (int)embeds[1].GetType().GetProperty("color")!.GetValue(embeds[1])!);
        Assert.Empty(DiscordNotificationService.BuildRetryStateEmbeds(
            Array.Empty<RetryPair>(), Array.Empty<RetryPair>(), Array.Empty<RetryPair>(), 5));
    }
}

public class RetryHistoryTests
{
    private static DistributionResult Retry(params ServerUploadResult[] servers) => new()
    {
        Kind = "retry",
        StartedAt = DateTime.UtcNow,
        CompletedAt = DateTime.UtcNow,
        Files = new List<FileChangeEvent> { new() { RelativePath = "a.wad", Operation = FileOperation.Upload, Md5 = "aa" } },
        ServerResults = servers.ToList()
    };

    private static ServerUploadResult Down(string name, string error = "timed out") =>
        new() { ServerName = name, Files = new() { "a.wad" }, FailedFiles = new() { "a.wad" }, ErrorMessage = error };

    private static ServerUploadResult Up(string name) => new() { ServerName = name, Success = true, Files = new() { "a.wad" } };

    [Fact]
    public void TheRecoveryEmbedSaysHowOftenAndSinceWhenThePairFailed()
    {
        using var tree = new TempTree();
        var q = new RetryQueue(Path.Combine(tree.Root, "retry.json"));
        var since = new DateTime(2026, 5, 4, 3, 2, 0, DateTimeKind.Utc);
        q.Record(Retry(Down("game-1")), since);
        q.Record(Retry(Down("game-1")), since.AddMinutes(5));
        var recovered = q.Record(Retry(Up("game-1")), since.AddMinutes(10)).Recovered;

        var embeds = DiscordNotificationService.BuildRetryStateEmbeds(
            Array.Empty<RetryPair>(), recovered, Array.Empty<RetryPair>(), 5);

        Assert.Contains("(failed 2x since 05-04 03:02 UTC)", System.Text.Json.JsonSerializer.Serialize(embeds));
    }

    [Fact]
    public void OnlyAnIdenticalRetryFailureIsLeftOutOfTheLedger()
    {
        using var tree = new TempTree();
        var ledger = new PushLedger(Path.Combine(tree.Root, "ledger.jsonl"));
        int Lines() => File.ReadAllLines(ledger.FilePath).Length;

        ledger.Append(Retry(Down("game-1"), Down("game-2")));
        ledger.Append(Retry(Down("game-1"), Down("game-2")));
        Assert.Equal(1, Lines());

        ledger.Append(Retry(Down("game-1"), Down("game-2", "no route")));
        Assert.Equal(2, Lines());
        ledger.Append(Retry(Down("game-1"), Up("game-2")));
        Assert.Equal(3, Lines());
        ledger.Append(Retry(Down("game-1")));
        Assert.Equal(4, Lines());

        var change = Retry(Down("game-1"));
        change.Kind = "change";
        ledger.Append(change);
        ledger.Append(change);
        Assert.Equal(6, Lines());
        ledger.Append(Retry(Down("game-1")));
        Assert.Equal(7, Lines());

        // The same failure, but this pass also cancelled a held delete, which nothing else records.
        var cancelling = Retry(Down("game-1"));
        cancelling.CancelledHolds.Add("a.wad");
        ledger.Append(cancelling);
        Assert.Equal(8, Lines());
    }
}

public class AttributeChangeTests
{
    private static string Md5(TempTree tree, string relative) => BatchSnapshot.Md5Hex(Path.Combine(tree.Watch, relative));

    [Fact]
    public async Task AChmodOfBytesEveryTargetHoldsSendsNothing()
    {
        using var tree = new TempTree();
        var d = Harness.Distributor(Harness.Settings(tree), Harness.Unreachable("game-1"), Harness.Unreachable("game-2"));
        var change = tree.Write("discord.ini", "same bytes");
        d.LastSent.Record(Harness.Landed("discord.ini", Md5(tree, "discord.ini"), "game-1", "game-2"));

        var result = await d.DistributeAsync(new[] { change });

        Assert.Empty(result.Files);
        Assert.Empty(result.ServerResults);
        Assert.Equal("discord.ini", Assert.Single(result.Unchanged));
        Assert.Contains("\"unchanged\":[\"discord.ini\"]", File.ReadAllLines(d.Ledger.FilePath).Single());
        Assert.Equal(0, d.Retries.Count);
    }

    [Fact]
    public async Task AContentChangeIsSent()
    {
        using var tree = new TempTree();
        var d = Harness.Distributor(Harness.Settings(tree), Harness.Unreachable("game-1"));
        tree.Write("discord.ini", "old bytes");
        d.LastSent.Record(Harness.Landed("discord.ini", Md5(tree, "discord.ini"), "game-1"));

        var result = await d.DistributeAsync(new[] { tree.Write("discord.ini", "new bytes") });

        Assert.Equal(new[] { "game-1" }, Harness.Given(result));
        Assert.Empty(result.Unchanged);
    }

    [Fact]
    public async Task OnlyATargetMissingTheBytesIsSentThem()
    {
        using var tree = new TempTree();
        var d = Harness.Distributor(Harness.Settings(tree), Harness.Unreachable("game-1"), Harness.Unreachable("game-2"));
        var change = tree.Write("a.wad", "bytes");
        d.LastSent.Record(Harness.Landed("a.wad", Md5(tree, "a.wad"), "game-1"));

        var result = await d.DistributeAsync(new[] { change });

        Assert.Equal(new[] { "game-2" }, Harness.Given(result));
        Assert.True(result.ServerResults.Single(s => s.ServerName == "game-1").Skipped);
    }

    [Fact]
    public async Task ACreatedEventIsSentEvenWhenTheBytesMatch()
    {
        using var tree = new TempTree();
        var d = Harness.Distributor(Harness.Settings(tree), Harness.Unreachable("game-1"));
        var created = tree.Write("a.wad", "bytes", WatcherChangeTypes.Created);
        d.LastSent.Record(Harness.Landed("a.wad", Md5(tree, "a.wad"), "game-1"));

        Assert.Equal(new[] { "game-1" }, Harness.Given(await d.DistributeAsync(new[] { created })));
    }

    [Fact]
    public async Task AFileThatCancelsAHeldDeleteIsSentEvenWhenTheBytesMatch()
    {
        using var tree = new TempTree();
        var d = Harness.Distributor(Harness.Settings(tree), Harness.Unreachable("game-1"));
        var change = tree.Write("a.wad", "bytes");
        d.LastSent.Record(Harness.Landed("a.wad", Md5(tree, "a.wad"), "game-1"));
        d.Holds.Add("a.wad", DateTime.UtcNow, TimeSpan.FromMinutes(10));

        var result = await d.DistributeAsync(new[] { change });

        Assert.Equal("a.wad", Assert.Single(result.CancelledHolds));
        Assert.Equal(new[] { "game-1" }, Harness.Given(result));
    }

    [Fact]
    public async Task AFileNoTargetHasConfirmedIsJudgedByItsStartupSizeAndMtime()
    {
        using var tree = new TempTree();
        var d = Harness.Distributor(Harness.Settings(tree), Harness.Unreachable("game-1"));
        tree.Write("maps/dod_caen2.txt", "briefing");
        Assert.Equal(1, d.CaptureBaseline());

        var chmod = await d.DistributeAsync(new[] { tree.Event("maps/dod_caen2.txt", WatcherChangeTypes.Changed) });
        Assert.Empty(chmod.ServerResults);

        var edited = tree.Write("maps/dod_caen2.txt", "a longer briefing");
        File.SetLastWriteTimeUtc(edited.FullPath, DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(new[] { "game-1" }, Harness.Given(await d.DistributeAsync(new[] { edited })));
    }

    [Fact]
    public void TheRecordSurvivesARestartAndADeleteForgetsTheTarget()
    {
        using var tree = new TempTree();
        var file = Path.Combine(tree.Root, "last-sent.json");
        new LastSentStore(file).Record(Harness.Landed("a.wad", "aa", "game-1", "game-2"));

        var reloaded = new LastSentStore(file);
        Assert.True(reloaded.Holds("a.wad", "game-1", "aa"));
        Assert.False(reloaded.Holds("a.wad", "game-1", "bb"));

        reloaded.Record(new DistributionResult
        {
            Files = new List<FileChangeEvent> { new() { RelativePath = "a.wad", Operation = FileOperation.Delete } },
            ServerResults = new List<ServerUploadResult> { new() { ServerName = "game-1", Success = true, Files = new() { "a.wad" } } }
        });
        Assert.False(new LastSentStore(file).Holds("a.wad", "game-1", "aa"));
        Assert.True(new LastSentStore(file).Holds("a.wad", "game-2", "aa"));
    }

    [Fact]
    public void AFailedTargetIsNotRecordedAndNewBytesForgetTheOldTargets()
    {
        using var tree = new TempTree();
        var store = new LastSentStore(Path.Combine(tree.Root, "last-sent.json"));
        store.Record(Harness.Landed("a.wad", "aa", "game-1", "game-2"));

        store.Record(new DistributionResult
        {
            Files = new List<FileChangeEvent> { new() { RelativePath = "a.wad", Operation = FileOperation.Upload, Md5 = "bb" } },
            ServerResults = new List<ServerUploadResult>
            {
                new() { ServerName = "game-1", Success = true, Files = new() { "a.wad" } },
                new() { ServerName = "game-2", Files = new() { "a.wad" }, FailedFiles = new() { "a.wad" } }
            }
        });

        Assert.True(store.Holds("a.wad", "game-1", "bb"));
        Assert.False(store.Holds("a.wad", "game-2", "bb"));
        Assert.False(store.Holds("a.wad", "game-2", "aa"));
    }
}

public class ResendTests
{
    private static string Md5(TempTree tree, string relative) => BatchSnapshot.Md5Hex(Path.Combine(tree.Watch, relative));

    [Fact]
    public void ParseReadsTheTarget()
    {
        Assert.Null(ResendCommand.Parse(new[] { "--verify" }));
        Assert.Equal("maps/", ResendCommand.Parse(new[] { "--resend", "maps/" }));
        Assert.Equal("", ResendCommand.Parse(new[] { "--resend" }));
    }

    [Fact]
    public void TheCommandRefusesAnEmptyTargetAndOneThatMatchesNothing()
    {
        using var tree = new TempTree();
        tree.Write("maps/a.bsp", "x");
        var settings = Harness.Settings(tree);
        var output = new StringWriter();

        var none = Array.Empty<ServerConfig>();
        Assert.Equal(1, ResendCommand.Run("", settings, none, settings.StateDirectory, output, DateTime.UtcNow));
        Assert.Equal(1, ResendCommand.Run("/", settings, none, settings.StateDirectory, output, DateTime.UtcNow));
        Assert.Equal(1, ResendCommand.Run("sound/", settings, none, settings.StateDirectory, output, DateTime.UtcNow));
        Assert.Empty(ResendCommand.Pending(settings.StateDirectory));

        Assert.Equal(0, ResendCommand.Run("maps/", settings, none, settings.StateDirectory, output, DateTime.UtcNow));
        Assert.Single(ResendCommand.Pending(settings.StateDirectory));
    }

    [Fact]
    public void ALargeResendIsListedInFullAndQueuedOnlyOnceConfirmed()
    {
        using var tree = new TempTree();
        for (var i = 0; i < 60; i++)
            tree.Write($"maps/m{i:00}.txt", "x");
        var settings = Harness.Settings(tree);
        var servers = new[] { Harness.Unreachable("game-1"), Harness.Unreachable("fastdl", "maps/m00.txt") };

        var refused = new StringWriter();
        Assert.Equal(1, ResendCommand.Run("maps/", settings, servers, settings.StateDirectory, refused, DateTime.UtcNow));
        Assert.Contains("Nothing queued", refused.ToString());
        Assert.False(Directory.Exists(settings.StateDirectory));

        var preview = new StringWriter();
        Assert.Equal(0, ResendCommand.Run("maps/", settings, servers, settings.StateDirectory, preview, DateTime.UtcNow, dryRun: true));
        Assert.Contains("maps/m00.txt (1 of 2)", preview.ToString());
        Assert.Contains("maps/m59.txt (2 of 2)", preview.ToString());
        Assert.False(Directory.Exists(settings.StateDirectory));

        Assert.Equal(0, ResendCommand.Run("maps/", settings, servers, settings.StateDirectory, new StringWriter(), DateTime.UtcNow, confirmed: true));
        Assert.Single(ResendCommand.Pending(settings.StateDirectory));
    }

    [Theory]
    [InlineData(5, 0)]
    [InlineData(6, 1)]
    public void ASmallResendNeedsNoConfirmation(int files, int exit)
    {
        using var tree = new TempTree();
        for (var i = 0; i < files; i++)
            tree.Write($"maps/m{i}.txt", "x");
        var settings = Harness.Settings(tree);

        Assert.Equal(exit, ResendCommand.Run("maps/", settings, new[] { Harness.Unreachable("game-1") },
            settings.StateDirectory, new StringWriter(), DateTime.UtcNow));
        Assert.Equal(1 - exit, ResendCommand.Pending(settings.StateDirectory).Count);
    }

    [Fact]
    public async Task AResendSendsBytesEveryTargetAlreadyHolds()
    {
        using var tree = new TempTree();
        var settings = Harness.Settings(tree);
        var d = Harness.Distributor(settings, Harness.Unreachable("game-1"));
        tree.Write("maps/dod_caen2.txt", "briefing");
        d.LastSent.Record(Harness.Landed("maps/dod_caen2.txt", Md5(tree, "maps/dod_caen2.txt"), "game-1"));
        ResendCommand.Write(settings.StateDirectory, "maps/dod_caen2.txt", DateTime.UtcNow);

        Assert.Equal(1, await Harness.Worker(d, settings).ProcessResendRequestsAsync(CancellationToken.None));

        var line = File.ReadAllLines(d.Ledger.FilePath).Single();
        Assert.Contains("\"kind\":\"resend\"", line);
        Assert.Contains("maps/dod_caen2.txt", line);
        Assert.Contains("\"name\":\"game-1\"", line);
        Assert.Empty(ResendCommand.Pending(settings.StateDirectory));
    }

    [Fact]
    public async Task AResendKeepsTheWatchPatternsAndEachTargetsExcludes()
    {
        using var tree = new TempTree();
        var settings = Harness.Settings(tree, "*.cfg", "*.bsp");
        var d = Harness.Distributor(settings, Harness.Unreachable("game-1", "configs/servername.cfg"), Harness.Unreachable("fastdl", "*.cfg"));
        tree.Write("configs/servername.cfg", "per instance");
        tree.Write("configs/dodserver.cfg", "fleet");
        tree.Write("configs/notes.md", "not watched");
        ResendCommand.Write(settings.StateDirectory, "configs/", DateTime.UtcNow);

        await Harness.Worker(d, settings).ProcessResendRequestsAsync(CancellationToken.None);

        var line = File.ReadAllLines(d.Ledger.FilePath).Single();
        Assert.DoesNotContain("notes.md", line);
        var game = d.Retries.All().Where(e => e.Server == "game-1").Select(e => e.Path).ToList();
        Assert.Equal(new[] { "configs/dodserver.cfg" }, game);
        Assert.DoesNotContain(d.Retries.All(), e => e.Server == "fastdl");
    }

    [Fact]
    public async Task AResendOfAPathWithAHeldDeleteCancelsTheHoldLikeAnyUpload()
    {
        using var tree = new TempTree();
        var settings = Harness.Settings(tree);
        var d = Harness.Distributor(settings, Harness.Unreachable("game-1"));
        tree.Write("a.wad", "back");
        d.Holds.Add("a.wad", DateTime.UtcNow, TimeSpan.FromMinutes(10));
        ResendCommand.Write(settings.StateDirectory, "a.wad", DateTime.UtcNow);

        await Harness.Worker(d, settings).ProcessResendRequestsAsync(CancellationToken.None);

        Assert.Equal(0, d.Holds.Count);
    }

    [Fact]
    public async Task AnUnreadableRequestIsRemovedWithoutSending()
    {
        using var tree = new TempTree();
        var settings = Harness.Settings(tree);
        var d = Harness.Distributor(settings, Harness.Unreachable("game-1"));
        tree.Write("a.wad", "x");
        Directory.CreateDirectory(settings.StateDirectory);
        File.WriteAllText(Path.Combine(settings.StateDirectory, ResendCommand.FilePrefix + "bad.json"), "{not json");

        await Harness.Worker(d, settings).ProcessResendRequestsAsync(CancellationToken.None);

        Assert.Empty(ResendCommand.Pending(settings.StateDirectory));
        Assert.False(File.Exists(d.Ledger.FilePath));
    }
}
