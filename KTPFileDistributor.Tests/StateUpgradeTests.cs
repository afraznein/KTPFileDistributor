using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using KTPFileDistributor.Services;
using Xunit;

namespace KTPFileDistributor.Tests;

/// <summary>
/// Starts on state files exactly as 1.3.1 wrote them. The literals are the old format: don't build
/// them with today's classes.
/// </summary>
public class StateUpgradeTests
{
    private static readonly string[] Targets = { "game-1", "game-2" };

    private static AppSettings Settings(TempTree tree)
    {
        var settings = Harness.Settings(tree);
        Directory.CreateDirectory(settings.StateDirectory);
        return settings;
    }

    private static void WriteState(AppSettings settings, string name, string json) =>
        File.WriteAllText(Path.Combine(settings.StateDirectory, name), json);

    private static void WriteOldLastSent(TempTree tree, AppSettings settings, params string[] paths) =>
        WriteState(settings, "last-sent.json", "[" + string.Join(",", paths.Select(p => $$"""
            {
              "path": "{{p}}",
              "md5": "{{BatchSnapshot.Md5Hex(Path.Combine(tree.Watch, p))}}",
              "targets": [ "game-1", "game-2" ]
            }
            """)) + "]");

    private static ServerConfig[] Servers() => Targets.Select(t => Harness.Unreachable(t)).ToArray();

    [Fact]
    public async Task AnUpgradeResendsNothingAndTheNextStartDoesNotEither()
    {
        using var tree = new TempTree();
        var settings = Settings(tree);
        var changes = new[] { tree.Write("a.wad", "a"), tree.Write("configs/b.cfg", "b") };
        WriteOldLastSent(tree, settings, "a.wad", "configs/b.cfg");

        for (var start = 0; start < 2; start++)
        {
            var result = await Harness.Distributor(settings, Servers()).DistributeAsync(changes);
            Assert.Empty(result.ServerResults);
            Assert.Equal(2, result.Unchanged.Count);
        }
    }

    [Fact]
    public async Task AnUpgradeKeepsAHeldDeleteAndAppliesItOnlyAfterANewWarningAndItsHold()
    {
        using var tree = new TempTree();
        var settings = Settings(tree);
        var due = new DateTime(2030, 1, 1, 0, 10, 0, DateTimeKind.Utc);
        WriteState(settings, "delete-holds.json", """
            [
              {
                "path": "maps/gone.bsp",
                "heldAtUtc": "2030-01-01T00:00:00Z",
                "dueUtc": "2030-01-01T00:10:00Z"
              }
            ]
            """);
        var d = Harness.Distributor(settings, Servers());
        var worker = Harness.Worker(d, settings);

        Assert.Equal(due, d.Holds.Get("maps/gone.bsp")!.DueUtc);
        // The old file cannot say whether anybody was warned.
        Assert.Empty((await worker.ReleaseDueHoldsAsync(due, CancellationToken.None)).Released);

        d.Holds.MarkAnnounced(d.Holds.All(), due.AddMinutes(-10), TimeSpan.FromMinutes(10));
        Assert.Empty((await worker.ReleaseDueHoldsAsync(due.AddSeconds(-1), CancellationToken.None)).Released);
        Assert.Equal(1, d.Holds.Count);

        Assert.Equal("maps/gone.bsp", Assert.Single((await worker.ReleaseDueHoldsAsync(due, CancellationToken.None)).Released));
        // Both targets are down, so the delete they missed has to be waiting in the queue.
        Assert.Equal(Targets, d.Retries.All().Where(e => e.Operation == FileOperation.Delete).Select(e => e.Server).Order());
    }

    [Fact]
    public async Task AnUpgradeKeepsTheRetryQueueAndSendsOnlyItsPairs()
    {
        using var tree = new TempTree();
        var settings = Settings(tree);
        tree.Write("a.wad", "a");
        tree.Write("other.wad", "other");
        WriteState(settings, "retry-queue.json", """
            [
              {
                "server": "game-2",
                "path": "a.wad",
                "operation": 0,
                "firstFailedUtc": "2026-01-02T03:04:05Z",
                "lastFailedUtc": "2026-01-02T03:09:05Z",
                "failures": 2,
                "alerted": true
              }
            ]
            """);
        var d = Harness.Distributor(settings, Servers());

        var pass = await Harness.Worker(d, settings).RetryFailedAsync(CancellationToken.None);

        Assert.Equal(new[] { "game-2" }, Harness.Given(pass.Result!));
        Assert.Equal("a.wad", Assert.Single(pass.Result!.Files).RelativePath);
        Assert.Empty(pass.Result.RetryFirstFailures);
        Assert.Equal(3, Assert.Single(d.Retries.All()).Failures);
    }

    [Theory]
    [InlineData("127.0.0.2", 1, "/")]
    [InlineData("127.0.0.1", 2, "/")]
    [InlineData("127.0.0.1", 1, "/srv/new")]
    public async Task ATargetMovedUnderTheSameNameIsSentTheFileAgainAndTheOthersAreNot(string host, int port, string basePath)
    {
        using var tree = new TempTree();
        var settings = Settings(tree);
        var change = tree.Write("a.wad", "a");
        WriteOldLastSent(tree, settings, "a.wad");
        Harness.Distributor(settings, Servers());

        var moved = Servers();
        moved[1].Host = host;
        moved[1].Port = port;
        moved[1].RemoteBasePath = basePath;
        var result = await Harness.Distributor(settings, moved).DistributeAsync(new[] { change });

        Assert.Equal(new[] { "game-2" }, Harness.Given(result));
    }

    [Fact]
    public async Task ATargetMovedWhileDisabledOrAbsentIsStillNoticed()
    {
        using var tree = new TempTree();
        var settings = Settings(tree);
        var change = tree.Write("a.wad", "a");
        WriteOldLastSent(tree, settings, "a.wad");
        var disabled = Servers();
        disabled[1].Enabled = false;
        Harness.Distributor(settings, disabled);
        Harness.Distributor(settings, Servers()[0]);

        var moved = Servers();
        moved[1].RemoteBasePath = "/srv/new";
        var result = await Harness.Distributor(settings, moved).DistributeAsync(new[] { change });

        Assert.Equal(new[] { "game-2" }, Harness.Given(result));
    }

    [Fact]
    public async Task ATargetAddedDuringARollbackIsNotForgottenByTheNextUpgrade()
    {
        using var tree = new TempTree();
        var settings = Settings(tree);
        var change = tree.Write("a.wad", "a");
        Harness.Distributor(settings, Servers()[0]);
        // The older binary recorded sends to game-2 without touching the address file.
        WriteOldLastSent(tree, settings, "a.wad");

        Assert.Empty((await Harness.Distributor(settings, Servers()).DistributeAsync(new[] { change })).ServerResults);
    }

    [Fact]
    public async Task ATargetMissingFromTheConfigAtTheUpgradeIsNotTrustedWhenItReturns()
    {
        using var tree = new TempTree();
        var settings = Settings(tree);
        var change = tree.Write("a.wad", "a");
        WriteOldLastSent(tree, settings, "a.wad");
        Harness.Distributor(settings, Servers()[0]);

        var result = await Harness.Distributor(settings, Servers()).DistributeAsync(new[] { change });

        Assert.Equal(new[] { "game-2" }, Harness.Given(result));
    }

    [Fact]
    public async Task ADisabledEntryKeptUnderTheSameNameDoesNotHideAMove()
    {
        using var tree = new TempTree();
        var settings = Settings(tree);
        var change = tree.Write("a.wad", "a");
        WriteOldLastSent(tree, settings, "a.wad");
        Harness.Distributor(settings, Servers());

        var old = Harness.Unreachable("game-2");
        old.Enabled = false;
        var moved = Harness.Unreachable("game-2");
        moved.RemoteBasePath = "/srv/new";
        var result = await Harness.Distributor(settings, Servers()[0], moved, old).DistributeAsync(new[] { change });

        Assert.Equal(new[] { "game-2" }, Harness.Given(result));
    }

    [Fact]
    public async Task AMoveIsStillKnownAfterASecondRestart()
    {
        using var tree = new TempTree();
        var settings = Settings(tree);
        var change = tree.Write("a.wad", "a");
        WriteOldLastSent(tree, settings, "a.wad");
        Harness.Distributor(settings, Servers());
        var moved = Servers();
        moved[1].RemoteBasePath = "/srv/new";
        Harness.Distributor(settings, moved);

        var result = await Harness.Distributor(settings, moved).DistributeAsync(new[] { change });

        Assert.Equal(new[] { "game-2" }, Harness.Given(result));
    }

    [Fact]
    public async Task TheSameAddressWrittenDifferentlyIsNotAMove()
    {
        using var tree = new TempTree();
        var settings = Settings(tree);
        var change = tree.Write("a.wad", "a");
        WriteOldLastSent(tree, settings, "a.wad");
        var before = Servers();
        before[0].Host = "LocalHost";
        before[1].RemoteBasePath = "/srv/dod/";
        Harness.Distributor(settings, before);

        var after = Servers();
        after[0].Host = " localhost";
        after[1].RemoteBasePath = "/srv/dod";

        Assert.Empty((await Harness.Distributor(settings, after).DistributeAsync(new[] { change })).ServerResults);
    }

    // The md5 is that of the content sent below, so the recorded targets are read, not replaced.
    [Theory]
    [InlineData("""[{"path":"a.wad","md5":"0cc175b9c0f1b6a831c399e269772661","targets":null}]""")]
    [InlineData("""[null,{"path":null},{"path":"a.wad","md5":"0cc175b9c0f1b6a831c399e269772661","targets":[null]}]""")]
    public async Task NullsInTheLastSentFileDoNotStopDistribution(string json)
    {
        using var tree = new TempTree();
        var settings = Settings(tree);
        WriteState(settings, "last-sent.json", json);

        var result = await Harness.Distributor(settings, Servers()).DistributeAsync(new[] { tree.Write("a.wad", "a") });

        Assert.Equal(Targets, Harness.Given(result));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAddressFileItCannotUseDoesNotStopDistribution(bool cannotSave)
    {
        using var tree = new TempTree();
        var settings = Settings(tree);
        var file = Path.Combine(settings.StateDirectory, "target-addresses.json");
        if (cannotSave)
            Directory.CreateDirectory(Path.Combine(file, "in the way"));
        else
            File.WriteAllText(file, "[]");

        var result = await Harness.Distributor(settings, Servers()).DistributeAsync(new[] { tree.Write("a.wad", "a") });

        Assert.Equal(Targets, Harness.Given(result));
    }

    [Fact]
    public void ANamelessEntryDoesNotStopTheStart()
    {
        using var tree = new TempTree();
        var nameless = Harness.Unreachable("x");
        nameless.Name = null!;
        nameless.Enabled = false;

        Assert.Single(Harness.Distributor(Settings(tree), Servers()[0], nameless).Servers);
    }

    [Fact]
    public void TheLastSentFileKeepsTheOldFormatSoARollbackCanReadIt()
    {
        using var tree = new TempTree();
        var settings = Settings(tree);
        tree.Write("a.wad", "a");
        WriteOldLastSent(tree, settings, "a.wad");
        var d = Harness.Distributor(settings, Servers());
        d.LastSent.Record(Harness.Landed("b.wad", "bb", "game-1"));

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(settings.StateDirectory, "last-sent.json")));
        var entry = doc.RootElement.EnumerateArray().Single(e => e.GetProperty("path").GetString() == "a.wad");
        Assert.Equal(Targets, entry.GetProperty("targets").EnumerateArray().Select(t => t.GetString()));
    }
}
