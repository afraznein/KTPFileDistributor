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
        var hung = new TaskCompletionSource();
        var first = d.DistributeAsync(new[] { tree.Event("gone.wad", WatcherChangeTypes.Deleted), tree.Write("a.wad", "a") }, default,
            new DistributeOptions { AnnounceHolds = _ => hung.Task });

        var second = await d.DistributeAsync(new[] { tree.Write("b.wad", "b") }).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(new[] { "game-1" }, Harness.Given(second));

        hung.SetException(new InvalidOperationException("relay"));
        var result = await first.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(new[] { "game-1" }, Harness.Given(result));
        Assert.Equal(1, d.Holds.Count);
    }
}
