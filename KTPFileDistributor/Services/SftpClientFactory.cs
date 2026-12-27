using System.Collections.Concurrent;
using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace KTPFileDistributor.Services;

/// <summary>
/// Builds an SFTP client with the target's credentials and host-key pin. `--verify` uses it
/// without the distributor, which would open the running service's state files.
/// </summary>
internal sealed class SftpClientFactory
{
    private readonly ILogger _logger;
    private readonly AppSettings _settings;
    private readonly ConcurrentDictionary<string, byte> _unpinnedLogged = new();

    public SftpClientFactory(ILogger logger, AppSettings settings)
    {
        _logger = logger;
        _settings = settings;
    }

    public SftpClient Create(ServerConfig server, Action<string> onRejected)
    {
        ConnectionInfo connectionInfo;

        if (!string.IsNullOrEmpty(server.PrivateKeyPath))
        {
            // Key-based authentication
            var keyFile = string.IsNullOrEmpty(server.PrivateKeyPassphrase)
                ? new PrivateKeyFile(server.PrivateKeyPath)
                : new PrivateKeyFile(server.PrivateKeyPath, server.PrivateKeyPassphrase);

            connectionInfo = new ConnectionInfo(
                server.Host,
                server.Port,
                server.Username,
                new PrivateKeyAuthenticationMethod(server.Username, keyFile));
        }
        else
        {
            // Password authentication
            connectionInfo = new ConnectionInfo(
                server.Host,
                server.Port,
                server.Username,
                new PasswordAuthenticationMethod(server.Username, server.Password ?? ""));
        }

        connectionInfo.Timeout = TimeSpan.FromSeconds(_settings.ConnectionTimeoutSeconds);

        var client = new SftpClient(connectionInfo);
        client.HostKeyReceived += (_, e) =>
        {
            var offered = e.FingerPrintSHA256;
            switch (HostKeyPolicy.Decide(server.HostKeySha256, offered, _settings.RequireHostKeys))
            {
                case HostKeyDecision.Match:
                    e.CanTrust = true;
                    break;
                case HostKeyDecision.Unpinned:
                    e.CanTrust = true;
                    if (_unpinnedLogged.TryAdd(server.Name, 0))
                        _logger.LogWarning(
                            "{Server} has no hostKeySha256; accepting SHA256:{Offered}. Pin it in servers.json.",
                            server.Name, offered);
                    break;
                default:
                    e.CanTrust = false;
                    onRejected(offered);
                    break;
            }
        };
        return client;
    }
}
