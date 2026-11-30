using Npgsql;
using NpgsqlTypes;

namespace TrebynGibService;

/// <summary>
/// The PostgreSQL database the bridge shares with the TrebynAdmin panel: the clients
/// (customer IFS installations) the panel maintains, and the request log the panel
/// shows. The bridge owns the schema (<see cref="EnsureSchemaAsync"/>); the panel
/// adds its own tables. Without ConnectionStrings:Bridge the bridge runs on the
/// clients of its configuration and logs nothing (development, tests).
/// </summary>
public sealed class BridgeDatabase : IAsyncDisposable
{
    public BridgeDatabase(IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Bridge");
        DataSource = string.IsNullOrWhiteSpace(connectionString) ? null : NpgsqlDataSource.Create(connectionString);
    }

    public NpgsqlDataSource? DataSource { get; }

    public bool Enabled => DataSource is not null;

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS clients (
            client_id              text        PRIMARY KEY,
            name                   text        NOT NULL DEFAULT '',
            secret_sha256          text        NOT NULL,
            taxpayer_ids           text[]      NOT NULL DEFAULT '{}',
            enabled                boolean     NOT NULL DEFAULT true,
            ip_restriction_enabled boolean     NOT NULL DEFAULT false,
            allowed_ips            text[]      NOT NULL DEFAULT '{}',
            metadata_master        boolean     NOT NULL DEFAULT false,
            notes                  text        NOT NULL DEFAULT '',
            created_at             timestamptz NOT NULL DEFAULT now(),
            updated_at             timestamptz NOT NULL DEFAULT now()
        );
        -- One metadata master at most.
        CREATE UNIQUE INDEX IF NOT EXISTS clients_single_metadata_master ON clients (metadata_master) WHERE metadata_master;

        CREATE TABLE IF NOT EXISTS request_log (
            id             bigserial   PRIMARY KEY,
            at             timestamptz NOT NULL DEFAULT now(),
            client_id      text,
            taxpayer_id    text,
            method         text,
            path           text,
            http_status    integer     NOT NULL,
            gib_status     integer,
            duration_ms    integer,
            response_bytes integer,
            remote_ip      text,
            error          text
        );
        CREATE INDEX IF NOT EXISTS request_log_at ON request_log (at);
        CREATE INDEX IF NOT EXISTS request_log_client_at ON request_log (client_id, at);
        """;

    /// <summary>
    /// Creates the tables when missing. When there are no clients yet, the clients of
    /// the configuration (Bridge:Clients, the former way) are taken over once.
    /// </summary>
    public async Task EnsureSchemaAsync(IEnumerable<BridgeClient> configuredClients, CancellationToken cancellationToken)
    {
        if (DataSource is null)
        {
            return;
        }

        await using var connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await using (var create = new NpgsqlCommand(Schema, connection))
        {
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var count = new NpgsqlCommand("SELECT count(*) FROM clients", connection);
        if ((long)(await count.ExecuteScalarAsync(cancellationToken))! > 0)
        {
            return;
        }

        foreach (var client in configuredClients.Where(c => !string.IsNullOrEmpty(c.Id)))
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO clients (client_id, name, secret_sha256, taxpayer_ids, enabled, metadata_master, notes)
                VALUES (@id, @name, @secret, @taxpayers, @enabled, @master, 'Taken over from the bridge configuration')
                ON CONFLICT (client_id) DO NOTHING
                """, connection);
            insert.Parameters.AddWithValue("id", client.Id);
            insert.Parameters.AddWithValue("name", string.IsNullOrEmpty(client.Name) ? client.Id : client.Name);
            insert.Parameters.AddWithValue("secret", client.SecretSha256);
            insert.Parameters.AddWithValue("taxpayers", client.TaxpayerIds.ToArray());
            insert.Parameters.AddWithValue("enabled", client.Enabled);
            insert.Parameters.AddWithValue("master", client.MetadataMaster);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task<List<BridgeClient>> ReadClientsAsync(CancellationToken cancellationToken)
    {
        var clients = new List<BridgeClient>();
        await using var command = DataSource!.CreateCommand("""
            SELECT client_id, name, secret_sha256, taxpayer_ids, enabled, ip_restriction_enabled, allowed_ips, metadata_master
              FROM clients
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            clients.Add(new BridgeClient
            {
                Id = reader.GetString(0),
                Name = reader.GetString(1),
                SecretSha256 = reader.GetString(2),
                TaxpayerIds = [.. reader.GetFieldValue<string[]>(3)],
                Enabled = reader.GetBoolean(4),
                IpRestrictionEnabled = reader.GetBoolean(5),
                AllowedIps = [.. reader.GetFieldValue<string[]>(6)],
                MetadataMaster = reader.GetBoolean(7),
            });
        }
        return clients;
    }

    public async Task WriteRequestsAsync(IReadOnlyCollection<RequestRecord> records, CancellationToken cancellationToken)
    {
        await using var connection = await DataSource!.OpenConnectionAsync(cancellationToken);
        await using var writer = await connection.BeginBinaryImportAsync("""
            COPY request_log (at, client_id, taxpayer_id, method, path, http_status, gib_status, duration_ms, response_bytes, remote_ip, error)
            FROM STDIN (FORMAT BINARY)
            """, cancellationToken);
        foreach (var r in records)
        {
            await writer.StartRowAsync(cancellationToken);
            await writer.WriteAsync(r.At, NpgsqlDbType.TimestampTz, cancellationToken);
            await writer.WriteAsync(r.ClientId, NpgsqlDbType.Text, cancellationToken);
            await writer.WriteAsync(r.TaxpayerId, NpgsqlDbType.Text, cancellationToken);
            await writer.WriteAsync(r.Method, NpgsqlDbType.Text, cancellationToken);
            await writer.WriteAsync(r.Path, NpgsqlDbType.Text, cancellationToken);
            await writer.WriteAsync(r.HttpStatus, NpgsqlDbType.Integer, cancellationToken);
            await writer.WriteAsync(r.GibStatus, NpgsqlDbType.Integer, cancellationToken);
            await writer.WriteAsync(r.DurationMs, NpgsqlDbType.Integer, cancellationToken);
            await writer.WriteAsync(r.ResponseBytes, NpgsqlDbType.Integer, cancellationToken);
            await writer.WriteAsync(r.RemoteIp, NpgsqlDbType.Text, cancellationToken);
            await writer.WriteAsync(r.Error, NpgsqlDbType.Text, cancellationToken);
        }
        await writer.CompleteAsync(cancellationToken);
    }

    public async Task<int> DeleteRequestsBeforeAsync(DateTimeOffset before, CancellationToken cancellationToken)
    {
        await using var command = DataSource!.CreateCommand("DELETE FROM request_log WHERE at < @before");
        command.Parameters.AddWithValue("before", before);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (DataSource is not null)
        {
            await DataSource.DisposeAsync();
        }
    }
}

/// <summary>One call to the bridge, as kept in request_log.</summary>
public sealed record RequestRecord(
    DateTimeOffset At,
    string? ClientId,
    string? TaxpayerId,
    string? Method,
    string? Path,
    int HttpStatus,
    int? GibStatus,
    int? DurationMs,
    int? ResponseBytes,
    string? RemoteIp,
    string? Error);
