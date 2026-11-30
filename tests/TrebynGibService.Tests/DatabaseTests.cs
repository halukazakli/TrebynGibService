using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace TrebynGibService.Tests;

/// <summary>
/// The bridge on a real PostgreSQL database (clients maintained in the admin panel,
/// request log). Runs when TREBYN_TEST_POSTGRES holds a connection string to a server
/// where it may create databases, e.g.
/// Host=127.0.0.1;Port=55432;Username=postgres;Password=test - skipped otherwise.
/// Every test gets a database of its own.
/// </summary>
public sealed class DatabaseTests : IAsyncLifetime
{
    private const string Taxpayer = "8600897228";
    private const string Secret = "s3cret";

    private static readonly string? Server = Environment.GetEnvironmentVariable("TREBYN_TEST_POSTGRES");
    private readonly string database = "trebyn_test_" + Guid.NewGuid().ToString("N")[..12];
    private readonly FakeGibHandler gib = new();
    private WebApplicationFactory<Program>? factory;

    private static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private string ConnectionString => new NpgsqlConnectionStringBuilder(Server) { Database = database }.ConnectionString;

    public async Task InitializeAsync()
    {
        if (Server is null)
        {
            return;
        }
        await using (var admin = new NpgsqlConnection(Server))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin);
            await create.ExecuteNonQueryAsync();
        }

        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Bridge"] = ConnectionString,
                ["Gib:BaseUrl"] = "https://gib.test",
                ["Gib:Token"] = "gib-token",
                ["Gib:PublicIpEchoUrl"] = "",
                ["Bridge:ReferenceRefreshHours"] = "0",
                ["Bridge:PackagePath"] = "",
                ["Bridge:ClientRefreshSeconds"] = "1",
                // Taken over into the empty database at the first start.
                ["Bridge:Clients:0:Id"] = "ifs-demo",
                ["Bridge:Clients:0:SecretSha256"] = Hash(Secret),
                ["Bridge:Clients:0:TaxpayerIds:0"] = Taxpayer,
                ["Bridge:Clients:0:MetadataMaster"] = "true",
            }));
            builder.ConfigureServices(services =>
                services.AddHttpClient<GibForwarder>().ConfigurePrimaryHttpMessageHandler(() => gib));
        });
        _ = factory.Server; // starts the host: schema + takeover
    }

    public async Task DisposeAsync()
    {
        if (factory is not null)
        {
            await factory.DisposeAsync();
        }
        if (Server is null)
        {
            return;
        }
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(Server);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {database} WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }

    private HttpClient Client(string id, string secret = Secret)
    {
        var client = factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{id}:{secret}")));
        return client;
    }

    private static object Envelope(string path) => new { method = "GET", path, taxpayerId = Taxpayer };

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    // Waits for the request log writer (it writes every few seconds).
    private async Task<long> LoggedRequestsAsync(long atLeast)
    {
        long count = 0;
        for (var i = 0; i < 40 && count < atLeast; i++)
        {
            await Task.Delay(250);
            count = await ScalarAsync<long>("SELECT count(*) FROM request_log");
        }
        return count;
    }

    [Fact]
    public async Task Takes_over_the_configured_clients_and_authenticates_from_the_database()
    {
        if (Server is null)
        {
            return;
        }
        gib.Respond(HttpStatusCode.OK, """{"data":"TASLAK"}""");

        var response = await Client("ifs-demo").PostAsJsonAsync("/api/gib", Envelope("/kdv1/beyanname/durum"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(await ScalarAsync<bool>("SELECT metadata_master FROM clients WHERE client_id = 'ifs-demo'"));
    }

    [Fact]
    public async Task Picks_up_clients_added_and_disabled_in_the_panel_without_a_restart()
    {
        if (Server is null)
        {
            return;
        }
        gib.Respond(HttpStatusCode.OK, """{"data":"TASLAK"}""");
        await ExecuteAsync("INSERT INTO clients (client_id, name, secret_sha256, taxpayer_ids) VALUES ('acme', 'ACME', @hash, @taxpayers)",
            ("hash", Hash("acme-secret")), ("taxpayers", new[] { Taxpayer }));
        await Task.Delay(1200);

        var added = await Client("acme", "acme-secret").PostAsJsonAsync("/api/gib", Envelope("/kdv1/beyanname/durum"));
        await ExecuteAsync("UPDATE clients SET enabled = false WHERE client_id = 'acme'");
        await Task.Delay(1200);
        var disabled = await Client("acme", "acme-secret").PostAsJsonAsync("/api/gib", Envelope("/kdv1/beyanname/durum"));

        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, disabled.StatusCode);
    }

    [Fact]
    public async Task Refuses_calls_from_addresses_a_client_with_an_ip_rule_does_not_allow()
    {
        if (Server is null)
        {
            return;
        }
        await ExecuteAsync("UPDATE clients SET ip_restriction_enabled = true, allowed_ips = @ips WHERE client_id = 'ifs-demo'",
            ("ips", new[] { "203.0.113.10" }));
        await Task.Delay(1200);

        var response = await Client("ifs-demo").PostAsJsonAsync("/api/gib", Envelope("/kdv1/beyanname/durum"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(gib.Requests);
    }

    [Fact]
    public async Task Logs_every_call_with_its_outcome()
    {
        if (Server is null)
        {
            return;
        }
        gib.Respond(HttpStatusCode.UnprocessableEntity, """{"messages":{"errorMessages":[{"message":"hata var"}]}}""");

        await Client("ifs-demo").PostAsJsonAsync("/api/gib", Envelope("/kdv1/beyanname/durum"));
        await Client("ifs-demo", "wrong").PostAsJsonAsync("/api/gib", Envelope("/kdv1/beyanname/durum"));

        Assert.Equal(2, await LoggedRequestsAsync(2));
        Assert.Equal(422, await ScalarAsync<int>("SELECT gib_status FROM request_log WHERE client_id = 'ifs-demo'"));
        Assert.Equal("hata var", await ScalarAsync<string>("SELECT error FROM request_log WHERE client_id = 'ifs-demo'"));
        Assert.Equal(401, await ScalarAsync<int>("SELECT http_status FROM request_log WHERE client_id IS NULL"));
    }
}

public sealed class ClientAddressTests
{
    [Theory]
    [InlineData(false, "", "198.51.100.7", true)]
    [InlineData(true, "203.0.113.10", "203.0.113.10", true)]
    [InlineData(true, "203.0.113.10", "203.0.113.11", false)]
    [InlineData(true, "203.0.113.0/24", "203.0.113.200", true)]
    [InlineData(true, "203.0.113.0/24", "198.51.100.7", false)]
    [InlineData(true, "", "203.0.113.10", false)]
    public void Ip_rule_allows_only_the_listed_addresses_and_networks(bool restricted, string allowed, string caller, bool expected)
    {
        var client = new BridgeClient
        {
            IpRestrictionEnabled = restricted,
            AllowedIps = allowed.Length == 0 ? [] : [allowed],
        };

        Assert.Equal(expected, ClientAddress.IsAllowed(client, IPAddress.Parse(caller)));
    }
}
