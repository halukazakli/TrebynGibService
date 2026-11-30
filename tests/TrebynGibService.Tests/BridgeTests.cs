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

namespace TrebynGibService.Tests;

public sealed class BridgeTests : IDisposable
{
    private const string ClientId = "ifs-demo";
    private const string CustomerId = "customer";
    private const string Secret = "s3cret";
    private const string Taxpayer = "8600897228";

    private readonly FakeGibHandler gib = new();
    private readonly WebApplicationFactory<Program> factory;
    private readonly string packageFolder = Directory.CreateTempSubdirectory("trebyn-packages-").FullName;

    public BridgeTests()
    {
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Gib:BaseUrl"] = "https://gib.test",
                ["Gib:Token"] = "gib-token",
                ["Gib:Integrator"] = "8920229035-IFS KURUMSAL",
                ["Gib:PublicIpEchoUrl"] = "",
                ["Bridge:BlockedPathFragments:0"] = "onayla",
                ["Bridge:ReferenceRefreshHours"] = "0",
                ["Bridge:PackagePath"] = packageFolder,
                ["Bridge:Clients:0:Id"] = ClientId,
                ["Bridge:Clients:0:SecretSha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Secret))),
                ["Bridge:Clients:0:TaxpayerIds:0"] = Taxpayer,
                ["Bridge:Clients:0:MetadataMaster"] = "true",
                ["Bridge:Clients:1:Id"] = CustomerId,
                ["Bridge:Clients:1:SecretSha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Secret))),
                ["Bridge:Clients:1:TaxpayerIds:0"] = Taxpayer,
            }));
            builder.ConfigureServices(services =>
                services.AddHttpClient<GibForwarder>().ConfigurePrimaryHttpMessageHandler(() => gib));
        });
    }

    public void Dispose()
    {
        factory.Dispose();
        Directory.Delete(packageFolder, recursive: true);
    }

    private HttpClient CreateClient(string? secret = Secret, string clientId = ClientId)
    {
        var client = factory.CreateClient();
        if (secret is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{secret}")));
        }
        return client;
    }

    private static object Package(string type, int version) =>
        new { format = "TREBYN_METADATA_PACKAGE", declarationTypeCode = type, packageVersion = version, tabs = Array.Empty<object>() };

    private static object Envelope(string method, string path, string taxpayer = Taxpayer, object? body = null) =>
        new { method, path, taxpayerId = taxpayer, body };

    [Fact]
    public async Task Forwards_call_with_integrator_headers_and_returns_gib_status_and_body()
    {
        gib.Respond(HttpStatusCode.UnprocessableEntity, """{"messages":{"errorMessages":[{"message":"hata"}]}}""");

        var response = await CreateClient().PostAsJsonAsync("/api/gib",
            Envelope("DELETE", "/kdv1/beyanname/toplu/kismiSil", body: new { beyannameId = "467735", sekmeAdi = "MATRAH" }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(422, result.GetProperty("status").GetInt32());
        Assert.Equal("hata", result.GetProperty("body").GetProperty("messages").GetProperty("errorMessages")[0].GetProperty("message").GetString());

        var sent = Assert.Single(gib.Requests);
        Assert.Equal(HttpMethod.Delete, sent.Method);
        Assert.Equal("https://gib.test/kdv1/beyanname/toplu/kismiSil", sent.Uri);
        Assert.Equal("Bearer gib-token", sent.Headers["Authorization"]);
        Assert.Equal("ENTEGRATOR", sent.Headers["CHANNEL"]);
        Assert.Equal("8920229035-IFS KURUMSAL", sent.Headers["ENTEGRATOR"]);
        Assert.Equal(Taxpayer, sent.Headers["MUKELLEF-VKN"]);
        Assert.Equal("""{"beyannameId":"467735","sekmeAdi":"MATRAH"}""", sent.Body);
    }

    [Fact]
    public async Task Keeps_query_string_and_sends_no_body_on_get()
    {
        gib.Respond(HttpStatusCode.OK, """{"data":"TASLAK"}""");

        var response = await CreateClient().PostAsJsonAsync("/api/gib", Envelope("GET", "/kdv1/beyanname/durum?beyannameId=467735"));

        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("TASLAK", result.GetProperty("body").GetProperty("data").GetString());
        var sent = Assert.Single(gib.Requests);
        Assert.Equal("https://gib.test/kdv1/beyanname/durum?beyannameId=467735", sent.Uri);
        Assert.Null(sent.Body);
    }

    [Fact]
    public async Task Passes_a_non_json_gib_answer_on_as_text()
    {
        gib.Respond(HttpStatusCode.BadGateway, "<html>gateway error</html>");

        var response = await CreateClient().PostAsJsonAsync("/api/gib", Envelope("GET", "/kdv1/beyanname/durum?beyannameId=1"));

        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(502, result.GetProperty("status").GetInt32());
        Assert.Equal("<html>gateway error</html>", result.GetProperty("body").GetString());
    }

    [Fact]
    public async Task Passes_a_pdf_answer_on_base64_encoded()
    {
        byte[] pdf = [0x25, 0x50, 0x44, 0x46, 0x2D, 0xE2, 0xE3, 0xCF, 0xD3, 0x00, 0xFF];
        gib.RespondFile(HttpStatusCode.OK, pdf, "application/pdf", "beyanname.pdf");

        var response = await CreateClient().PostAsJsonAsync("/api/gib", Envelope("GET", "/kdv1/beyanname/pdf?beyannameId=482585"));

        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(200, result.GetProperty("status").GetInt32());
        var body = result.GetProperty("body");
        Assert.Equal("application/pdf", body.GetProperty("contentType").GetString());
        Assert.Equal("beyanname.pdf", body.GetProperty("fileName").GetString());
        Assert.Equal(pdf, Convert.FromBase64String(body.GetProperty("base64").GetString()!));
        Assert.False(result.TryGetProperty("binaryLength", out _));
    }

    [Fact]
    public async Task Answers_tax_offices_in_its_own_format_and_caches_them()
    {
        gib.Respond(HttpStatusCode.OK, """{"data":[{"kod":"055202","ad":"Bafra Vergi Dairesi Müdürlüğü"}],"messages":null}""");
        var client = CreateClient();

        var first = await client.PostAsJsonAsync("/api/gib", Envelope("GET", "/reference/taxOffices"));
        var second = await client.PostAsJsonAsync("/api/gib", Envelope("GET", "/reference/taxOffices"));

        var result = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(200, result.GetProperty("status").GetInt32());
        var office = Assert.Single(result.GetProperty("body").GetProperty("data").EnumerateArray());
        Assert.Equal("055202", office.GetProperty("code").GetString());
        Assert.Equal("Bafra Vergi Dairesi Müdürlüğü", office.GetProperty("name").GetString());
        var sent = Assert.Single(gib.Requests);
        Assert.Equal("https://gib.test/kdv1/common/vergi-dairesi", sent.Uri);
        Assert.Equal(Taxpayer, sent.Headers["MUKELLEF-VKN"]);
    }

    [Theory]
    [InlineData("KDV1", "/kdv1/beyanname/versiyonlar",
        """{"data":[{"versiyon":45,"baslangicTarihi":"2026-03-01","bitisTarihi":"2999-01-01","durum":"AKTIF"}]}""", null, "2999-01-01")]
    [InlineData("KDV2", "/kdv2/beyanname/4017/versiyonlar",
        """{"data":[{"versiyon":45,"gecerlilikBaslangicTarihi":"2026-03-01","gecerlilikBitisTarihi":"2999-01-01","durum":"AKTIF"}]}""", null, "2999-01-01")]
    [InlineData("MUHSGK", "/muhsgk/beyanname/versiyonlar",
        """{"data":{"versiyonlar":[{"vergiKod":"0003","baslangicTarih":"2026-03-01","bitisTarih":null,"versiyon":45}]}}""", "0003", null)]
    public async Task Answers_declaration_versions_in_one_format_for_every_type(
        string type, string gibPath, string gibAnswer, string? taxCode, string? validTo)
    {
        gib.Respond(HttpStatusCode.OK, gibAnswer);

        var response = await CreateClient().PostAsJsonAsync("/api/gib", Envelope("GET", $"/reference/versions/{type}"));

        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        var version = Assert.Single(result.GetProperty("body").GetProperty("data").EnumerateArray());
        Assert.Equal(45, version.GetProperty("version").GetInt32());
        Assert.Equal("2026-03-01", version.GetProperty("validFrom").GetString());
        Assert.Equal(validTo, version.GetProperty("validTo").ValueKind == JsonValueKind.Null ? null : version.GetProperty("validTo").GetString());
        Assert.Equal(taxCode, version.GetProperty("taxCode").ValueKind == JsonValueKind.Null ? null : version.GetProperty("taxCode").GetString());
        Assert.True(version.GetProperty("active").GetBoolean());
        Assert.Equal("https://gib.test" + gibPath, Assert.Single(gib.Requests).Uri);
    }

    [Fact]
    public async Task Answers_code_lists_and_rates()
    {
        gib.Respond(HttpStatusCode.OK, """{"data":[{"kod":"KDV1_601","gorunenAd":"Yapım İşleri","oran":0.4,"kategori":"EK_KISMI_TEVKIFAT_ISLEM_TURU","gecerlilikBaslangicTarihi":"2023-01-01","gecerlilikBitisTarihi":"2999-01-01"}]}""");
        var client = CreateClient();

        var codes = await (await client.PostAsJsonAsync("/api/gib", Envelope("GET", "/reference/codes/KDV1"))).Content.ReadFromJsonAsync<JsonElement>();
        var rates = await (await client.PostAsJsonAsync("/api/gib", Envelope("GET", "/reference/rates/KDV2"))).Content.ReadFromJsonAsync<JsonElement>();

        var code = Assert.Single(codes.GetProperty("body").GetProperty("data").EnumerateArray());
        Assert.Equal("EK_KISMI_TEVKIFAT_ISLEM_TURU", code.GetProperty("category").GetString());
        Assert.Equal("KDV1_601", code.GetProperty("code").GetString());
        Assert.Equal("Yapım İşleri", code.GetProperty("name").GetString());
        Assert.Equal("2999-01-01", code.GetProperty("validTo").GetString());
        var rate = Assert.Single(rates.GetProperty("body").GetProperty("data").EnumerateArray());
        Assert.Equal(0.4, rate.GetProperty("rate").GetDouble());
        Assert.Equal(["https://gib.test/kdv1/referansAlan", "https://gib.test/kdv2/referansAlanOran/4017"], gib.Requests.Select(r => r.Uri));
    }

    [Fact]
    public async Task Passes_gib_errors_on_reference_data_through_without_caching_them()
    {
        gib.Respond(HttpStatusCode.ServiceUnavailable, """{"messages":{"errorMessages":[{"message":"bakim"}]}}""");
        var client = CreateClient();

        var failed = await (await client.PostAsJsonAsync("/api/gib", Envelope("GET", "/reference/taxOffices"))).Content.ReadFromJsonAsync<JsonElement>();
        gib.Respond(HttpStatusCode.OK, """{"data":[]}""");
        var retried = await (await client.PostAsJsonAsync("/api/gib", Envelope("GET", "/reference/taxOffices"))).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(503, failed.GetProperty("status").GetInt32());
        Assert.Equal(200, retried.GetProperty("status").GetInt32());
        Assert.Equal(2, gib.Requests.Count);
    }

    [Fact]
    public async Task Bundle_carries_every_source_with_its_hash_and_the_published_packages()
    {
        gib.Respond(HttpStatusCode.OK, """{"data":[{"kod":"1","ad":"Bir","aciklama":"Bir"}]}""");
        File.WriteAllText(Path.Combine(packageFolder, "kdv1.json"),
            """{"format":"TREBYN_METADATA_PACKAGE","declarationTypeCode":"KDV1","packageVersion":3,"sections":[]}""");
        File.WriteAllText(Path.Combine(packageFolder, "broken.json"), """{"format":"SOMETHING_ELSE"}""");

        var response = await CreateClient().PostAsJsonAsync("/api/gib", Envelope("GET", "/reference/bundle"));

        var data = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("body").GetProperty("data");
        var sources = data.GetProperty("sources");
        Assert.Equal(ReferenceSources.All.Count, sources.EnumerateObject().Count());
        var offices = sources.GetProperty("taxOffices");
        Assert.False(offices.GetProperty("unchanged").GetBoolean());
        Assert.Equal(16, offices.GetProperty("hash").GetString()!.Length);
        Assert.Equal("Bir", offices.GetProperty("items")[0].GetProperty("name").GetString());
        var muhsgk = sources.GetProperty("codes/MUHSGK/eksik-gun-neden").GetProperty("items")[0];
        Assert.Equal("eksik-gun-neden", muhsgk.GetProperty("category").GetString());
        Assert.Equal("1", muhsgk.GetProperty("code").GetString());
        var package = Assert.Single(data.GetProperty("packages").EnumerateArray());
        Assert.Equal(3, package.GetProperty("packageVersion").GetInt32());
        Assert.Equal(ReferenceSources.All.Count, gib.Requests.Count);
        Assert.Contains(gib.Requests, r => r.Uri == "https://gib.test/muhsgk/enum/eksik-gun-neden");
    }

    [Fact]
    public async Task Bundle_leaves_out_the_items_of_sources_ifs_already_has()
    {
        gib.Respond(HttpStatusCode.OK, """{"data":[{"kod":"034272","ad":"Kadikoy"}]}""");
        var client = CreateClient();
        var first = (await (await client.PostAsJsonAsync("/api/gib", Envelope("GET", "/reference/bundle")))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("body").GetProperty("data").GetProperty("sources");
        var hash = first.GetProperty("taxOffices").GetProperty("hash").GetString();

        var second = (await (await client.PostAsJsonAsync("/api/gib", Envelope("GET", $"/reference/bundle?known=taxOffices:{hash},countries:OLDHASH")))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("body").GetProperty("data").GetProperty("sources");

        Assert.True(second.GetProperty("taxOffices").GetProperty("unchanged").GetBoolean());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("taxOffices").GetProperty("items").ValueKind);
        Assert.False(second.GetProperty("countries").GetProperty("unchanged").GetBoolean());
        Assert.Equal(JsonValueKind.Array, second.GetProperty("countries").GetProperty("items").ValueKind);
        Assert.Equal(ReferenceSources.All.Count, gib.Requests.Count);
    }

    [Fact]
    public async Task Bundle_leaves_out_a_package_whose_version_ifs_has_installed()
    {
        gib.Respond(HttpStatusCode.OK, """{"data":[]}""");
        File.WriteAllText(Path.Combine(packageFolder, "kdv1.json"),
            """{"format":"TREBYN_METADATA_PACKAGE","declarationTypeCode":"KDV1","packageVersion":3}""");
        File.WriteAllText(Path.Combine(packageFolder, "kdv2.json"),
            """{"format":"TREBYN_METADATA_PACKAGE","declarationTypeCode":"KDV2","packageVersion":2}""");
        var client = CreateClient();

        var data = (await (await client.PostAsJsonAsync("/api/gib", Envelope("GET", "/reference/bundle?known=PACKAGE/KDV1:3,PACKAGE/KDV2:1")))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("body").GetProperty("data");

        var package = Assert.Single(data.GetProperty("packages").EnumerateArray());
        Assert.Equal("KDV2", package.GetProperty("declarationTypeCode").GetString());
    }

    [Fact]
    public async Task Master_publishes_packages_that_customers_then_get_in_the_bundle()
    {
        gib.Respond(HttpStatusCode.OK, """{"data":[]}""");
        var master = CreateClient();

        var published = await (await master.PostAsJsonAsync("/api/gib", Envelope("POST", "/reference/packages", body: Package("KDV1", 4))))
            .Content.ReadFromJsonAsync<JsonElement>();
        var lower = await (await master.PostAsJsonAsync("/api/gib", Envelope("POST", "/reference/packages", body: Package("KDV1", 4))))
            .Content.ReadFromJsonAsync<JsonElement>();
        var list = await (await master.PostAsJsonAsync("/api/gib", Envelope("GET", "/reference/packages")))
            .Content.ReadFromJsonAsync<JsonElement>();
        var bundle = (await (await CreateClient(clientId: CustomerId).PostAsJsonAsync("/api/gib", Envelope("GET", "/reference/bundle")))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("body").GetProperty("data");

        Assert.Equal(200, published.GetProperty("status").GetInt32());
        Assert.True(File.Exists(Path.Combine(packageFolder, "kdv1.json")));
        Assert.Equal(409, lower.GetProperty("status").GetInt32());
        Assert.Contains("Version 4 of KDV1 is published", lower.GetProperty("body").GetProperty("messages").GetProperty("errorMessages")[0].GetProperty("message").GetString());
        Assert.Equal(4, list.GetProperty("body").GetProperty("data")[0].GetProperty("packageVersion").GetInt32());
        Assert.Equal(4, Assert.Single(bundle.GetProperty("packages").EnumerateArray()).GetProperty("packageVersion").GetInt32());
        Assert.False(bundle.GetProperty("client").GetProperty("metadataMaster").GetBoolean());
        Assert.Equal(CustomerId, bundle.GetProperty("client").GetProperty("id").GetString());
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("GET")]
    public async Task Only_the_metadata_master_may_use_the_packages_path(string method)
    {
        var response = await (await CreateClient(clientId: CustomerId).PostAsJsonAsync("/api/gib",
            Envelope(method, "/reference/packages", body: method == "POST" ? Package("KDV1", 9) : null))).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(403, response.GetProperty("status").GetInt32());
        Assert.False(File.Exists(Path.Combine(packageFolder, "kdv1.json")));
    }

    [Fact]
    public async Task Bundle_tells_the_master_that_it_is_the_master()
    {
        gib.Respond(HttpStatusCode.OK, """{"data":[]}""");

        var bundle = (await (await CreateClient().PostAsJsonAsync("/api/gib", Envelope("GET", "/reference/bundle")))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("body").GetProperty("data");

        Assert.True(bundle.GetProperty("client").GetProperty("metadataMaster").GetBoolean());
    }

    [Fact]
    public async Task Background_refresh_fills_the_store_and_keeps_the_last_good_data_when_gib_fails()
    {
        gib.Respond(HttpStatusCode.OK, """{"data":[{"kod":"034272","ad":"Kadikoy"}]}""");
        var refresher = factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<ReferenceRefresher>().Single();
        var store = factory.Services.GetRequiredService<ReferenceStore>();

        await refresher.RefreshAllAsync(CancellationToken.None);
        gib.Respond(HttpStatusCode.ServiceUnavailable, """{"messages":{"errorMessages":[{"message":"bakim"}]}}""");
        await refresher.RefreshAllAsync(CancellationToken.None);

        var offices = store.Get("taxOffices")!;
        Assert.Equal("034272", offices.Items![0]!["code"]!.GetValue<string>());
        Assert.Contains("503", offices.LastError);
        Assert.All(gib.Requests, r => Assert.Equal(Taxpayer, r.Headers["MUKELLEF-VKN"]));
        Assert.Equal(2 * ReferenceSources.All.Count, gib.Requests.Count);
    }

    [Theory]
    [InlineData("GET", "/reference/unknown")]
    [InlineData("GET", "/reference/codes/MUHSGK")]
    [InlineData("GET", "/reference/versions/KDV9")]
    [InlineData("POST", "/reference/taxOffices")]
    public async Task Rejects_unknown_or_writing_reference_calls(string method, string path)
    {
        var response = await CreateClient().PostAsJsonAsync("/api/gib", Envelope(method, path));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(gib.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong")]
    public async Task Rejects_unknown_client(string? secret)
    {
        var response = await CreateClient(secret).PostAsJsonAsync("/api/gib", Envelope("GET", "/kdv1/beyanname/durum"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(gib.Requests);
    }

    [Fact]
    public async Task Rejects_taxpayer_the_client_may_not_file_for()
    {
        var response = await CreateClient().PostAsJsonAsync("/api/gib", Envelope("GET", "/kdv1/beyanname/durum", taxpayer: "1111111111"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(gib.Requests);
    }

    [Theory]
    [InlineData("POST", "/admin/users")]
    [InlineData("POST", "https://evil.example/kdv1/beyanname")]
    [InlineData("POST", "/kdv1/../admin")]
    [InlineData("PATCH", "/kdv1/beyanname/toplu/onayla")]
    [InlineData("TRACE", "/kdv1/beyanname")]
    public async Task Rejects_paths_and_methods_that_are_not_allowed(string method, string path)
    {
        var response = await CreateClient().PostAsJsonAsync("/api/gib", Envelope(method, path));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(gib.Requests);
    }

    [Fact]
    public async Task Gib_check_reports_reachable_when_gib_accepts_the_call()
    {
        gib.Respond(HttpStatusCode.OK, """{"data":[{"versiyon":44}]}""");

        var response = await CreateClient().GetAsync("/health/gib");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(result.GetProperty("gibReachable").GetBoolean());
        var sent = Assert.Single(gib.Requests);
        Assert.Equal(HttpMethod.Get, sent.Method);
        Assert.Equal("https://gib.test/kdv1/beyanname/versiyonlar", sent.Uri);
        Assert.Equal(Taxpayer, sent.Headers["MUKELLEF-VKN"]);
    }

    [Fact]
    public async Task Gib_check_returns_503_with_gib_answer_when_gib_refuses()
    {
        gib.Respond(HttpStatusCode.Forbidden, """{"message":"IP not allowed"}""");

        var response = await CreateClient().GetAsync("/health/gib");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(result.GetProperty("gibReachable").GetBoolean());
        Assert.Equal(403, result.GetProperty("gibStatus").GetInt32());
        Assert.Contains("IP not allowed", result.GetProperty("gibAnswer").GetString());
    }

    [Fact]
    public async Task Gib_check_needs_client_credentials()
    {
        var response = await CreateClient(secret: null).GetAsync("/health/gib");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var challenge = Assert.Single(response.Headers.WwwAuthenticate);
        Assert.Equal("Basic", challenge.Scheme);
        Assert.Empty(gib.Requests);
    }

    [Fact]
    public async Task Health_needs_no_credentials()
    {
        var response = await CreateClient(secret: null).GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}

internal sealed record SentRequest(HttpMethod Method, string Uri, Dictionary<string, string> Headers, string? Body);

internal sealed class FakeGibHandler : HttpMessageHandler
{
    private HttpStatusCode status = HttpStatusCode.OK;
    private string content = "{}";
    private (byte[] Bytes, string MediaType, string FileName)? file;

    public List<SentRequest> Requests { get; } = [];

    public void Respond(HttpStatusCode status, string content)
    {
        this.status = status;
        this.content = content;
        file = null;
    }

    public void RespondFile(HttpStatusCode status, byte[] bytes, string mediaType, string fileName)
    {
        this.status = status;
        file = (bytes, mediaType, fileName);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add(new SentRequest(request.Method, request.RequestUri!.ToString(), headers, body));
        if (file is { } f)
        {
            var binary = new ByteArrayContent(f.Bytes);
            binary.Headers.ContentType = new MediaTypeHeaderValue(f.MediaType);
            binary.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = f.FileName };
            return new HttpResponseMessage(status) { Content = binary };
        }
        return new HttpResponseMessage(status) { Content = new StringContent(content, Encoding.UTF8) };
    }
}
