using System.Net;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace TrebynGibService;

/// <summary>
/// The clients (customer IFS installations) allowed to use the bridge. With a
/// database they are those maintained in the TrebynAdmin panel, re-read every
/// Bridge:ClientRefreshSeconds so a change there needs no restart; without one,
/// those of the configuration (Bridge:Clients).
/// </summary>
public sealed class ClientStore(BridgeDatabase database, IOptionsMonitor<BridgeOptions> options, ILogger<ClientStore> logger)
{
    private readonly SemaphoreSlim refreshing = new(1, 1);
    private IReadOnlyList<BridgeClient> clients = [];
    private DateTimeOffset readAt = DateTimeOffset.MinValue;

    public IReadOnlyList<BridgeClient> Clients
    {
        get
        {
            if (!database.Enabled)
            {
                return options.CurrentValue.Clients;
            }
            if (DateTimeOffset.UtcNow - readAt > TimeSpan.FromSeconds(Math.Max(1, options.CurrentValue.ClientRefreshSeconds)))
            {
                Refresh();
            }
            return clients;
        }
    }

    // Keeps the clients read last when the database cannot be reached.
    private void Refresh()
    {
        if (!refreshing.Wait(0))
        {
            return;
        }
        try
        {
            clients = database.ReadClientsAsync(CancellationToken.None).GetAwaiter().GetResult();
            readAt = DateTimeOffset.UtcNow;
        }
        catch (Exception ex) when (ex is Npgsql.NpgsqlException or TimeoutException or InvalidOperationException)
        {
            logger.LogError(ex, "Clients could not be read from the database; the {Count} read last stay in use", clients.Count);
            readAt = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(Math.Max(1, options.CurrentValue.ClientRefreshSeconds) / 2.0);
        }
        finally
        {
            refreshing.Release();
        }
    }
}

/// <summary>Where a call comes from, and whether a client may call from there.</summary>
public static class ClientAddress
{
    /// <summary>
    /// The caller's address. X-Forwarded-For is believed only when the call comes from
    /// a trusted proxy (the bridge's own nginx, Bridge:TrustedProxyNetworks): from
    /// anywhere else it could be made up.
    /// </summary>
    public static IPAddress? Of(HttpContext context, BridgeOptions options)
    {
        var peer = context.Connection.RemoteIpAddress;
        if (peer is { IsIPv4MappedToIPv6: true })
        {
            peer = peer.MapToIPv4();
        }
        if (peer is null || !options.TrustedProxyNetworks.Any(network => InNetwork(peer, network)))
        {
            return peer;
        }

        var forwarded = context.Request.Headers["X-Forwarded-For"].ToString()
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault();
        return IPAddress.TryParse(forwarded, out var original) ? original : peer;
    }

    /// <summary>True when the client has no IP rule on, or the address is one of its allowed IPs / networks.</summary>
    public static bool IsAllowed(BridgeClient client, IPAddress? address) =>
        !client.IpRestrictionEnabled
        || (address is not null && client.AllowedIps.Any(allowed => InNetwork(address, allowed)));

    // "203.0.113.10" or "203.0.113.0/24".
    private static bool InNetwork(IPAddress address, string network)
    {
        if (network.Contains('/'))
        {
            return IPNetwork.TryParse(network.Trim(), out var range) && range.Contains(address);
        }
        return IPAddress.TryParse(network.Trim(), out var single) && single.Equals(address);
    }
}

/// <summary>
/// Writes request_log in the background (in batches, the calls do not wait for the
/// database) and removes entries older than Bridge:RequestLogRetentionDays once a day.
/// </summary>
public sealed class RequestLog(BridgeDatabase database, IOptionsMonitor<BridgeOptions> options, ILogger<RequestLog> logger)
    : BackgroundService
{
    private readonly Channel<RequestRecord> queue =
        Channel.CreateBounded<RequestRecord>(new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropOldest });

    public void Add(RequestRecord record)
    {
        if (database.Enabled)
        {
            queue.Writer.TryWrite(record);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!database.Enabled)
        {
            return;
        }

        var nextCleanup = DateTimeOffset.UtcNow.AddMinutes(1);
        var batch = new List<RequestRecord>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                wait.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    while (batch.Count < 500 && await queue.Reader.WaitToReadAsync(wait.Token))
                    {
                        while (batch.Count < 500 && queue.Reader.TryRead(out var record))
                        {
                            batch.Add(record);
                        }
                    }
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    // Five seconds passed: write what came.
                }

                await FlushAsync(batch, stoppingToken);
                if (DateTimeOffset.UtcNow >= nextCleanup)
                {
                    await CleanupAsync(stoppingToken);
                    nextCleanup = DateTimeOffset.UtcNow.AddDays(1);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            while (queue.Reader.TryRead(out var record))
            {
                batch.Add(record);
            }
            await FlushAsync(batch, CancellationToken.None);
        }
    }

    private async Task FlushAsync(List<RequestRecord> batch, CancellationToken cancellationToken)
    {
        if (batch.Count == 0)
        {
            return;
        }
        try
        {
            await database.WriteRequestsAsync(batch, cancellationToken);
        }
        catch (Exception ex) when (ex is Npgsql.NpgsqlException or TimeoutException or InvalidOperationException)
        {
            logger.LogWarning(ex, "{Count} request log entries could not be written", batch.Count);
        }
        batch.Clear();
    }

    private async Task CleanupAsync(CancellationToken cancellationToken)
    {
        try
        {
            var days = Math.Max(1, options.CurrentValue.RequestLogRetentionDays);
            var removed = await database.DeleteRequestsBeforeAsync(DateTimeOffset.UtcNow.AddDays(-days), cancellationToken);
            logger.LogInformation("Request log cleanup: {Removed} entries older than {Days} days removed", removed, days);
        }
        catch (Exception ex) when (ex is Npgsql.NpgsqlException or TimeoutException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Request log cleanup failed");
        }
    }
}

/// <summary>Creates the database tables (and takes over the configured clients) at start.</summary>
public sealed class DatabaseInitializer(BridgeDatabase database, IOptions<BridgeOptions> options, ILogger<DatabaseInitializer> logger)
    : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!database.Enabled)
        {
            logger.LogInformation("No database (ConnectionStrings:Bridge): clients come from the configuration, requests are not logged");
            return;
        }

        // The database container may still be starting.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await database.EnsureSchemaAsync(options.Value.Clients, cancellationToken);
                logger.LogInformation("Database schema ready");
                return;
            }
            catch (Exception ex) when (ex is Npgsql.NpgsqlException or System.Net.Sockets.SocketException && attempt < 30)
            {
                logger.LogWarning("Database not reachable yet ({Message}); retrying", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
