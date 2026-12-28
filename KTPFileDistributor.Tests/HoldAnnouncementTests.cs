using System.Net;
using System.Net.Sockets;
using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using KTPFileDistributor.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace KTPFileDistributor.Tests;

public class HoldAnnouncementTests
{
    private sealed class Relay : HttpMessageHandler
    {
        public TaskCompletionSource HoldPosted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Collections.Concurrent.ConcurrentQueue<string> Bodies { get; } = new();
        public TaskCompletionSource ResultPosted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            Bodies.Enqueue(body);
            if (body.Contains("DELETE pending")) HoldPosted.TrySetResult();
            if (body.Contains("File Distribution")) ResultPosted.TrySetResult();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task TheDeleteWarningIsPostedWhileTheRestOfTheBatchIsStillBeingSent()
    {
        using var tree = new TempTree();
        // Accepts the connection and never answers, so the send lasts the whole timeout.
        var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var settings = Harness.Settings(tree);
        settings.DebounceDelayMs = 300;
        settings.ConnectionTimeoutSeconds = 5;
        var server = Harness.Unreachable("game-1");
        server.Port = ((IPEndPoint)silent.LocalEndpoint).Port;
        tree.Write("old.wad", "x");

        var relay = new Relay();
        var d = Harness.Distributor(settings, server);
        var worker = new FileWatcherWorker(NullLogger<FileWatcherWorker>.Instance, Options.Create(settings),
            Options.Create(new List<ServerConfig> { server }), d,
            new DiscordNotificationService(NullLogger<DiscordNotificationService>.Instance,
                Options.Create(new DiscordSettings { RelayUrl = "http://relay.invalid/", ChannelId = "1", AuthSecret = "x" }),
                new HttpClient(relay)),
            NullLogger<ChangeDebouncer>.Instance);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 100 && worker.Watcher is not { EnableRaisingEvents: true }; i++)
                await Task.Delay(50);
            File.Move(Path.Combine(tree.Watch, "old.wad"), Path.Combine(tree.Watch, "new.wad"));

            await relay.HoldPosted.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(File.Exists(d.Ledger.FilePath), "the send had already finished when the warning was posted");
            await relay.ResultPosted.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            silent.Stop();
        }
    }

    [Fact]
    public async Task AResendThatCancelsAHeldDeleteSaysSo()
    {
        using var tree = new TempTree();
        var settings = Harness.Settings(tree);
        var d = Harness.Distributor(settings, Harness.Unreachable("game-1"));
        tree.Write("a.wad", "back");
        d.Holds.Add("a.wad", DateTime.UtcNow, TimeSpan.FromMinutes(10));
        ResendCommand.Write(settings.StateDirectory, "a.wad", DateTime.UtcNow);
        var relay = new Relay();
        var worker = new DeferredWorkService(NullLogger<DeferredWorkService>.Instance, Options.Create(settings), d,
            new DiscordNotificationService(NullLogger<DiscordNotificationService>.Instance,
                Options.Create(new DiscordSettings { RelayUrl = "http://relay.invalid/", ChannelId = "1", AuthSecret = "x" }),
                new HttpClient(relay)));

        await worker.ProcessResendRequestsAsync(CancellationToken.None);

        Assert.Single(relay.Bodies, b => b.Contains("held delete cancelled"));
    }

    [Fact]
    public async Task AWarningThatHangsOrFailsDoesNotHoldBackThisBatchOrTheNext()
    {
        using var tree = new TempTree();
        var d = Harness.Distributor(Harness.Settings(tree), Harness.Unreachable("game-1"));
        var hung = new TaskCompletionSource<bool>();
        var first = d.DistributeAsync(new[] { tree.Event("gone.wad", WatcherChangeTypes.Deleted), tree.Write("a.wad", "a") }, default,
            new DistributeOptions { AnnounceHolds = _ => hung.Task });

        var second = await d.DistributeAsync(new[] { tree.Write("b.wad", "b") }).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(new[] { "game-1" }, Harness.Given(second));

        hung.SetException(new InvalidOperationException("relay"));
        var result = await first.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(new[] { "game-1" }, Harness.Given(result));
        Assert.Equal(1, d.Holds.Count);
        Assert.Null(d.Holds.Get("gone.wad")!.AnnouncedAtUtc);
    }

    /// <summary>A relay that answers with a status, or drops the connection when there is none.</summary>
    private sealed class SwitchableRelay : HttpMessageHandler
    {
        public HttpStatusCode? Answer { get; set; }
        public HashSet<string> Refusing { get; } = new();
        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            Bodies.Add(body);
            if (Answer == null)
                throw new HttpRequestException("connection refused");
            return new HttpResponseMessage(Refusing.Any(c => body.Contains($"\"channelId\":\"{c}\"")) ? HttpStatusCode.Forbidden : Answer.Value);
        }
    }

    private static DiscordNotificationService Discord(HttpMessageHandler relay, bool enabled = true) =>
        new(NullLogger<DiscordNotificationService>.Instance,
            Options.Create(new DiscordSettings
            {
                Enabled = enabled, RelayUrl = "http://relay.invalid/", ChannelId = "1", AdditionalChannelIds = new() { "2" }, AuthSecret = "x"
            }),
            new HttpClient(relay));

    private static DeferredWorkService Worker(SftpDistributorService d, AppSettings settings, DiscordNotificationService discord) =>
        new(NullLogger<DeferredWorkService>.Instance, Options.Create(settings), d, discord);

    private static async Task<SftpDistributorService> HeldThroughABatch(
        TempTree tree, AppSettings settings, DiscordNotificationService discord)
    {
        var d = Harness.Distributor(settings, Harness.Unreachable("game-1"));
        await d.DistributeAsync(new[] { tree.Event("gone.wad", WatcherChangeTypes.Deleted) }, default, new DistributeOptions
        {
            AnnounceHolds = r => discord.NotifyDeleteHoldAsync(r.HeldDeletes, r.CancelledHolds, default, r.NoTargetHolds)
        });
        return d;
    }

    [Theory]
    [InlineData(null)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task ADeleteNobodyWasWarnedAboutWaitsAndGetsItsWholeHoldAfterTheWarning(HttpStatusCode? broken)
    {
        using var tree = new TempTree();
        var settings = Harness.Settings(tree);
        var relay = new SwitchableRelay { Answer = broken };
        var discord = Discord(relay);
        var d = await HeldThroughABatch(tree, settings, discord);
        var worker = Worker(d, settings, discord);

        // Hours after it was held, over several passes and a restart, it has still not gone out.
        await worker.WarnAgainAsync(CancellationToken.None);
        var release = await worker.ReleaseDueHoldsAsync(DateTime.UtcNow.AddHours(5), CancellationToken.None);
        Assert.Empty(release.Released);
        d = Harness.Distributor(settings, Harness.Unreachable("game-1"));
        worker = Worker(d, settings, discord);
        Assert.Empty((await worker.ReleaseDueHoldsAsync(DateTime.UtcNow.AddHours(5), CancellationToken.None)).Released);
        Assert.Equal(0, d.Retries.Count);
        Assert.Equal("gone.wad", Assert.Single(d.Holds.All()).Path);

        relay.Answer = HttpStatusCode.OK;
        relay.Bodies.Clear();
        await worker.WarnAgainAsync(CancellationToken.None);
        Assert.Contains(relay.Bodies, b => b.Contains("DELETE pending") && b.Contains("gone.wad"));
        var warned = DateTime.UtcNow;
        Assert.InRange(d.Holds.Get("gone.wad")!.DueUtc, warned.AddMinutes(9.5), warned.AddMinutes(10.1));

        Assert.Empty((await worker.ReleaseDueHoldsAsync(warned.AddMinutes(9), CancellationToken.None)).Released);
        Assert.Equal("gone.wad", Assert.Single(
            (await worker.ReleaseDueHoldsAsync(warned.AddMinutes(11), CancellationToken.None)).Released));
        Assert.True(d.Retries.Contains("game-1", "gone.wad", FileOperation.Delete));
    }

    [Fact]
    public async Task OnceDiscordHasAcceptedAWarningItIsNotPostedAgainEvenIfOneChannelRefused()
    {
        using var tree = new TempTree();
        var settings = Harness.Settings(tree);
        var relay = new SwitchableRelay { Answer = HttpStatusCode.OK };
        relay.Refusing.Add("2");
        var discord = Discord(relay);
        var d = await HeldThroughABatch(tree, settings, discord);
        Assert.Equal(2, relay.Bodies.Count);

        await Worker(d, settings, discord).WarnAgainAsync(CancellationToken.None);

        Assert.Equal(2, relay.Bodies.Count);
        Assert.Single((await Worker(d, settings, discord).ReleaseDueHoldsAsync(DateTime.UtcNow.AddMinutes(11), CancellationToken.None)).Released);
    }

    [Fact]
    public async Task WithDiscordOffAHeldDeleteWaitsUnlessHoldsAreOffToo()
    {
        using var tree = new TempTree();
        var settings = Harness.Settings(tree);
        var discord = Discord(new SwitchableRelay { Answer = HttpStatusCode.OK }, enabled: false);
        var d = await HeldThroughABatch(tree, settings, discord);
        Assert.Empty((await Worker(d, settings, discord).ReleaseDueHoldsAsync(DateTime.UtcNow.AddDays(1), CancellationToken.None)).Released);

        settings.DeleteHoldMinutes = 0;
        Assert.Single((await Worker(d, settings, discord).ReleaseDueHoldsAsync(DateTime.UtcNow.AddDays(1), CancellationToken.None)).Released);
    }

    [Fact]
    public async Task PuttingTheFileBackDuringAnOutageCancelsTheDelete()
    {
        using var tree = new TempTree();
        var settings = Harness.Settings(tree);
        var relay = new SwitchableRelay();
        var discord = Discord(relay);
        var d = await HeldThroughABatch(tree, settings, discord);
        tree.Write("gone.wad", "back");
        relay.Answer = HttpStatusCode.OK;
        relay.Bodies.Clear();
        var worker = Worker(d, settings, discord);

        await worker.WarnAgainAsync(CancellationToken.None);
        Assert.Empty(relay.Bodies);
        var release = await worker.ReleaseDueHoldsAsync(DateTime.UtcNow.AddMinutes(11), CancellationToken.None);

        Assert.Equal("gone.wad", Assert.Single(release.CameBack));
        Assert.Equal(0, d.Holds.Count);
        Assert.Equal(0, d.Retries.Count);
    }

    [Fact]
    public void TheHoldIsCountedFromTheFirstAcceptedWarningNotFromTheDelete()
    {
        using var tree = new TempTree();
        var file = Path.Combine(tree.Root, "holds.json");
        var store = new DeleteHoldStore(file);
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var held = store.Add("a.cfg", t0, TimeSpan.FromMinutes(10));

        store.MarkAnnounced(new[] { held }, t0.AddHours(3), TimeSpan.FromMinutes(10));
        store.MarkAnnounced(store.All(), t0.AddHours(4), TimeSpan.FromMinutes(10));

        var reloaded = new DeleteHoldStore(file).Get("a.cfg")!;
        Assert.Equal(t0.AddHours(3), reloaded.AnnouncedAtUtc);
        Assert.Equal(t0.AddHours(3).AddMinutes(10), reloaded.DueUtc);
    }

    [Fact]
    public void AWarningForAnEarlierHoldDoesNotStartTheClockOfOnePlacedSince()
    {
        using var tree = new TempTree();
        var store = new DeleteHoldStore(Path.Combine(tree.Root, "holds.json"));
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var first = store.Add("a.cfg", t0, TimeSpan.FromMinutes(10));
        store.Cancel("a.cfg");
        store.Add("a.cfg", t0.AddMinutes(1), TimeSpan.FromMinutes(10));

        store.MarkAnnounced(new[] { first }, t0.AddMinutes(1), TimeSpan.FromMinutes(10));

        Assert.Single(store.Unannounced());
    }
}
