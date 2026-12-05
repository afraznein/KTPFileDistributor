using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using KTPFileDistributor.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace KTPFileDistributor.Tests;

public class FanOutTests
{
    // Accepts TCP connections and never sends an SSH banner, so each connect waits out the full timeout.
    private sealed class SilentHosts : IDisposable
    {
        private readonly List<TcpListener> _listeners = new();
        private readonly List<Socket> _accepted = new();

        public SilentHosts(int count)
        {
            for (var i = 0; i < count; i++)
            {
                var l = new TcpListener(IPAddress.Loopback, 0);
                l.Start();
                _listeners.Add(l);
                _ = AcceptLoop(l);
            }
        }

        public IEnumerable<int> Ports => _listeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Port);

        private async Task AcceptLoop(TcpListener l)
        {
            try
            {
                while (true)
                {
                    var s = await l.AcceptSocketAsync();
                    lock (_accepted) _accepted.Add(s);
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException or InvalidOperationException)
            {
            }
        }

        public void Dispose()
        {
            foreach (var l in _listeners) l.Stop();
            lock (_accepted)
                foreach (var s in _accepted) s.Dispose();
        }
    }

    [Fact]
    public async Task UnresponsiveTargetsTimeOutTogetherNotOneAfterAnother()
    {
        const int targets = 4;
        const int timeoutSeconds = 2;
        using var tree = new TempTree();
        using var hosts = new SilentHosts(targets);
        var servers = hosts.Ports.Select((port, i) => new ServerConfig
        {
            Name = $"silent-{i}", Host = "127.0.0.1", Port = port, Username = "nobody", Password = "unused", Enabled = true
        }).ToList();
        var d = new SftpDistributorService(NullLogger<SftpDistributorService>.Instance,
            Options.Create(new AppSettings
            {
                WatchDirectory = tree.Watch,
                SnapshotDirectory = tree.Snapshots,
                StateDirectory = Path.Combine(tree.Root, "state"),
                UploadRetryCount = 1,
                RetryDelayMs = 0,
                ConnectionTimeoutSeconds = timeoutSeconds,
                MaxConcurrentUploads = 1
            }),
            Options.Create(servers));

        var clock = Stopwatch.StartNew();
        var result = await d.DistributeAsync(new[] { tree.Write("maps/a.bsp", "x", WatcherChangeTypes.Created) });
        clock.Stop();

        Assert.Equal(targets, result.FailureCount);
        // One after another this is targets * timeout (8 s); side by side it is about one timeout.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(timeoutSeconds * 2.5),
            $"{targets} silent targets took {clock.Elapsed.TotalSeconds:F1}s");
    }
}
