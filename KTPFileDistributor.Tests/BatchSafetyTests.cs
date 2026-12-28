using System.Security.Cryptography;
using System.Text;
using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using KTPFileDistributor.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace KTPFileDistributor.Tests;

public sealed class TempTree : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "ktpfd-test-" + Guid.NewGuid().ToString("N"));
    public string Watch => Path.Combine(Root, "watch");
    public string Snapshots => Path.Combine(Root, "snapshots");

    public TempTree()
    {
        Directory.CreateDirectory(Watch);
    }

    public FileChangeEvent Write(string relative, string content, WatcherChangeTypes type = WatcherChangeTypes.Changed)
    {
        var full = Path.Combine(Watch, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return Event(relative, type);
    }

    public FileChangeEvent Event(string relative, WatcherChangeTypes type) => new()
    {
        FullPath = Path.Combine(Watch, relative),
        RelativePath = relative,
        ChangeType = type
    };

    public void Dispose()
    {
        try { Directory.Delete(Root, true); } catch (IOException) { }
    }
}

public class BatchSnapshotTests
{
    private static string Md5(string s) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    [Fact]
    public void AnExistingFileIsSnapshottedHashedAndUploaded()
    {
        using var tree = new TempTree();
        var change = tree.Write("maps/a.bsp", "version one");

        using var snap = BatchSnapshot.Create(new[] { change }, tree.Snapshots, NullLogger.Instance);

        var f = Assert.Single(snap.Files);
        Assert.Equal(FileOperation.Upload, f.Operation);
        Assert.Equal(Md5("version one"), f.Md5);
        Assert.Equal(11, f.FileSize);
        Assert.True(BatchSnapshot.IsUnder(f.SnapshotPath!, tree.Snapshots));

        // The snapshot, not the live file, is what every host gets.
        File.WriteAllText(change.FullPath, "version two");
        Assert.Equal("version one", File.ReadAllText(f.SnapshotPath!));
    }

    [Fact]
    public void ADeleteEventForAFileThatCameBackIsAnUpload()
    {
        using var tree = new TempTree();
        tree.Write("foo.wad", "back again");

        using var snap = BatchSnapshot.Create(
            new[] { tree.Event("foo.wad", WatcherChangeTypes.Deleted) }, tree.Snapshots, NullLogger.Instance);

        Assert.Equal(FileOperation.Upload, Assert.Single(snap.Files).Operation);
    }

    [Fact]
    public void ADeleteEventForAMissingFileIsADelete()
    {
        using var tree = new TempTree();

        using var snap = BatchSnapshot.Create(
            new[] { tree.Event("gone.cfg", WatcherChangeTypes.Deleted) }, tree.Snapshots, NullLogger.Instance);

        var f = Assert.Single(snap.Files);
        Assert.Equal(FileOperation.Delete, f.Operation);
        Assert.Null(f.Md5);
    }

    // A directory moved out of the tree under a pending edit must not delete fleet-wide.
    [Fact]
    public void AChangeEventForAFileThatIsGoneIsReportedNotDeleted()
    {
        using var tree = new TempTree();

        using var snap = BatchSnapshot.Create(
            new[] { tree.Event("maps/foo.bsp", WatcherChangeTypes.Changed) }, tree.Snapshots, NullLogger.Instance);

        Assert.Empty(snap.Files);
        Assert.Equal("maps/foo.bsp", Assert.Single(snap.Failures).File.RelativePath);
    }

    [Fact]
    public void AFileThatChangesDuringTheCopyIsDeferredNotSent()
    {
        using var tree = new TempTree();
        var change = tree.Write("maps/big.bsp", "partial");

        using var snap = BatchSnapshot.Create(new[] { change }, tree.Snapshots, NullLogger.Instance,
            afterCopy: c => File.AppendAllText(c.FullPath, " and the rest"));

        Assert.Empty(snap.Files);
        Assert.Single(snap.Deferred);
    }

    [Fact]
    public void DisposeRemovesTheSnapshot()
    {
        using var tree = new TempTree();
        var snap = BatchSnapshot.Create(new[] { tree.Write("a.cfg", "x") }, tree.Snapshots, NullLogger.Instance);
        Assert.True(Directory.Exists(snap.Directory));

        snap.Dispose();

        Assert.False(Directory.Exists(snap.Directory));
    }

    [Theory]
    [InlineData("/home/dod/distribute/tmp", "/home/dod/distribute", true)]
    [InlineData("/home/dod/distribute", "/home/dod/distribute", true)]
    [InlineData("/home/dod/distribute2", "/home/dod/distribute", false)]
    [InlineData("/tmp/snap", "/home/dod/distribute", false)]
    public void IsUnderMatchesWholePathSegments(string candidate, string root, bool expected)
    {
        Assert.Equal(expected, BatchSnapshot.IsUnder(candidate, root));
    }

    [Fact]
    public void ASnapshotDirectoryInsideTheWatchTreeFallsBackToTemp()
    {
        var settings = new AppSettings { WatchDirectory = "/home/dod/distribute", SnapshotDirectory = "/home/dod/distribute/.snap" };
        var svc = new SftpDistributorService(NullLogger<SftpDistributorService>.Instance,
            Options.Create(settings), Options.Create(new List<ServerConfig>()));

        Assert.False(BatchSnapshot.IsUnder(svc.SnapshotRoot, settings.WatchDirectory));
    }
}

public class HostKeyPolicyTests
{
    private const string Key = "ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og";

    [Theory]
    [InlineData(Key)]
    [InlineData("SHA256:" + Key)]
    [InlineData(Key + "=")]
    [InlineData("  sha256:" + Key + "=  ")]
    public void APinInAnyCommonSpellingMatches(string pinned)
    {
        Assert.Equal(HostKeyDecision.Match, HostKeyPolicy.Decide(pinned, Key, requirePinned: true));
    }

    [Fact]
    public void ADifferentKeyIsRefused()
    {
        Assert.Equal(HostKeyDecision.Mismatch,
            HostKeyPolicy.Decide(Key, "AAAA" + Key[4..], requirePinned: false));
    }

    [Fact]
    public void CaseMattersInBase64()
    {
        Assert.Equal(HostKeyDecision.Mismatch,
            HostKeyPolicy.Decide(Key.ToLowerInvariant(), Key, requirePinned: false));
    }

    [Fact]
    public void AnUnpinnedTargetIsAcceptedUnlessPinsAreRequired()
    {
        Assert.Equal(HostKeyDecision.Unpinned, HostKeyPolicy.Decide(null, Key, requirePinned: false));
        Assert.Equal(HostKeyDecision.UnpinnedRefused, HostKeyPolicy.Decide("", Key, requirePinned: true));
    }

    [Fact]
    public void AnUnpinnedTargetIsRefusedUnlessTheSettingIsTurnedOff()
    {
        AppSettings Load(string json)
        {
            using var tree = new TempTree();
            File.WriteAllText(Path.Combine(tree.Root, "appsettings.json"), json);
            return AppSettings.LoadFromInstallDirectory(tree.Root);
        }

        Assert.True(Load("{\"AppSettings\":{\"WatchDirectory\":\"/w\"}}").RequireHostKeys);
        Assert.False(Load("{\"AppSettings\":{\"RequireHostKeys\":false}}").RequireHostKeys);
    }

    [Fact]
    public void ARefusalSaysWhetherThePinIsMissingOrWrong()
    {
        Assert.StartsWith("not pinned, set hostKeySha256 (offered SHA256:", HostKeyPolicy.Refusal(null, Key));
        Assert.StartsWith("host key does not match its pin", HostKeyPolicy.Refusal("SHA256:other", Key));
    }
}

public class ChangeDebouncerStopTests
{
    [Fact]
    public async Task StopReturnsWhatWasStillDebouncingAndNeverFires()
    {
        var fired = 0;
        var debouncer = new ChangeDebouncer(NullLogger<ChangeDebouncer>.Instance, debounceDelayMs: 200);
        debouncer.OnBatchReady += _ => { Interlocked.Increment(ref fired); return Task.CompletedTask; };

        debouncer.AddChange(new FileChangeEvent { RelativePath = "dodserver.cfg" });
        var drained = debouncer.StopAndDrain();
        await Task.Delay(500);

        Assert.Equal("dodserver.cfg", Assert.Single(drained).RelativePath);
        Assert.Equal(0, fired);
    }

    [Fact]
    public async Task AChangeAfterStopIsNeverQueued()
    {
        var fired = 0;
        var debouncer = new ChangeDebouncer(NullLogger<ChangeDebouncer>.Instance, debounceDelayMs: 100);
        debouncer.OnBatchReady += _ => { Interlocked.Increment(ref fired); return Task.CompletedTask; };

        debouncer.StopAndDrain();
        debouncer.AddChange(new FileChangeEvent { RelativePath = "late.cfg" });
        await Task.Delay(300);

        Assert.Empty(debouncer.StopAndDrain());
        Assert.Equal(0, fired);
    }
}

public class ServerConfigLoaderTests
{
    [Fact]
    public void AMissingFileGivesNoTargetsAndWritesNothing()
    {
        using var tree = new TempTree();
        var path = Path.Combine(tree.Root, "servers.json");
        string? warning = null;

        var servers = ServerConfigLoader.Load(path, w => warning = w);

        Assert.Empty(servers);
        Assert.False(File.Exists(path));
        Assert.Empty(Directory.GetFiles(tree.Root));
        Assert.NotNull(warning);
    }

    [Fact]
    public void APresentFileLoadsItsTargetsAndHostKey()
    {
        using var tree = new TempTree();
        var path = Path.Combine(tree.Root, "servers.json");
        File.WriteAllText(path, """[{"name":"a","host":"h","hostKeySha256":"SHA256:abc","enabled":true}]""");

        var s = Assert.Single(ServerConfigLoader.Load(path));

        Assert.Equal("SHA256:abc", s.HostKeySha256);
    }
}

public class DeleteAndOverflowEmbedTests
{
    private static DiscordNotificationService Service() =>
        new(NullLogger<DiscordNotificationService>.Instance, Options.Create(new DiscordSettings()), new HttpClient());

    private static object Prop(object o, string name) => o.GetType().GetProperty(name)!.GetValue(o)!;

    private static string Field(object embed, string name)
    {
        foreach (var f in (object[])Prop(embed, "fields"))
            if (((string)Prop(f, "name")).StartsWith(name))
                return (string)Prop(f, "value");
        throw new InvalidOperationException(name);
    }

    private static DistributionResult Result(params FileChangeEvent[] files) => new()
    {
        Files = files.ToList(),
        ServerResults = new List<ServerUploadResult> { new() { ServerName = "game-1", Success = true } }
    };

    [Fact]
    public void ADeleteIsLabelledAndChangesTheTitleAndColour()
    {
        var embed = Service().BuildResultEmbed(Result(
            new FileChangeEvent { RelativePath = "dodserver.cfg", Operation = FileOperation.Delete },
            new FileChangeEvent { RelativePath = "maps/a.bsp", FileSize = 2048 }));

        var files = Field(embed, "Files");
        Assert.Contains("- DELETED `dodserver.cfg`", files);
        Assert.DoesNotContain("dodserver.cfg` (0.0 B)", files);
        Assert.Contains("- UPLOADED `maps/a.bsp` (2.0 KB)", files);
        Assert.Contains("DELETED", (string)Prop(embed, "title"));
        Assert.NotEqual(5763719, (int)Prop(embed, "color"));
    }

    [Fact]
    public void AnUploadOnlyBatchKeepsThePlainTitleAndGreen()
    {
        var embed = Service().BuildResultEmbed(Result(new FileChangeEvent { RelativePath = "a.wad", FileSize = 1 }));

        Assert.Equal("File Distribution: SUCCESS", (string)Prop(embed, "title"));
        Assert.Equal(5763719, (int)Prop(embed, "color"));
    }

    [Fact]
    public void ALongFileListSaysHowManyItDropped()
    {
        var files = Enumerable.Range(0, 100)
            .Select(i => new FileChangeEvent { RelativePath = $"maps/some_long_map_name_{i:D3}.bsp", FileSize = 1 })
            .ToArray();

        var list = Field(Service().BuildResultEmbed(Result(files)), "Files");

        Assert.True(list.Length <= 1000);
        var shown = list.Split('\n').Count(l => l.StartsWith("- "));
        Assert.EndsWith($"... (+{100 - shown} more file(s))", list);
    }

    [Fact]
    public void FilesThatWereNotSentAreNamed()
    {
        var result = Result(new FileChangeEvent { RelativePath = "a.wad", FileSize = 1 });
        result.Deferred.Add(new FileChangeEvent { RelativePath = "maps/big.bsp" });
        result.SnapshotFailures.Add((new FileChangeEvent { RelativePath = "locked.cfg" }, "Permission denied"));

        var embed = Service().BuildResultEmbed(result);
        var notSent = Field(embed, "Not sent");

        Assert.Contains("maps/big.bsp", notSent);
        Assert.Contains("locked.cfg", notSent);
        Assert.Contains("PARTIAL FAILURE", (string)Prop(embed, "title"));
    }

    [Fact]
    public void TheShutdownEmbedNamesUnsentChanges()
    {
        var embed = DiscordNotificationService.BuildShutdownEmbed(new[] { "dodserver.cfg" });

        Assert.Contains("dodserver.cfg", Field(embed, "NOT sent"));
    }

    [Fact]
    public void ADeleteDoesNotCountAsBytesTransferred()
    {
        var result = Result(
            new FileChangeEvent { RelativePath = "a.wad", FileSize = 100 },
            new FileChangeEvent { RelativePath = "b.wad", FileSize = 999, Operation = FileOperation.Delete });

        Assert.Equal(100, result.TotalBytesTransferred);
    }
}
