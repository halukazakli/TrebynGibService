using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace TrebynGibService;

/// <summary>
/// One kind of GIB reference data the bridge keeps: where GIB serves it and how
/// its answer is turned into the bridge's own format (a JSON array of items).
/// </summary>
public sealed record ReferenceSource(string Name, string GibPath, Func<JsonNode?, JsonArray> Convert);

/// <summary>
/// The GIB reference data customer IFS installations keep their tables in line with:
/// tax offices, countries, declaration versions, code lists and rates. GIB's formats
/// differ per declaration type; here they become one format so IFS does not depend
/// on GIB's paths or field names.
/// </summary>
public static class ReferenceSources
{
    // GIB's tax code of KDV2, needed in its paths.
    private const string Kdv2TaxCode = "4017";

    // MUHSGK serves each code list on its own path (/muhsgk/enum/<name>); KDV1 and
    // KDV2 serve all of theirs in one list, grouped by category (referansAlan).
    private static readonly string[] MuhsgkEnums =
    [
        "amator-profesyonel", "belge-tur", "belgenin-mahiyeti", "calisanin-egitim-durum", "eksik-gun-neden",
        "faaliyet-konu", "isten-cikis-neden", "isyerinin-bulundugu-bolge", "kanun-no", "kdv-tevkifat",
        "kimlik-tur", "kimlik-tur-sgk", "kultur-tesvikine-konu-belge-tur", "odemeye-ait-duzenlenen-belgenin-turu",
        "personel-tur", "serbest-bolge", "spor-faaliyet", "tahakkuk-neden", "tur-kod", "tur-kod-istisna", "ulke-kod",
    ];

    public static readonly IReadOnlyList<ReferenceSource> All =
    [
        new("taxOffices", "/kdv1/common/vergi-dairesi", TaxOffices),
        new("countries", "/kdv1/ulke", CodeNames),
        new("districts", "/kdv1/ilIlce", Districts),
        new("versions/KDV1", "/kdv1/beyanname/versiyonlar", Versions),
        new("versions/KDV2", $"/kdv2/beyanname/{Kdv2TaxCode}/versiyonlar", Versions),
        new("versions/MUHSGK", "/muhsgk/beyanname/versiyonlar", Versions),
        new("codes/KDV1", "/kdv1/referansAlan", Codes),
        new("codes/KDV2", $"/kdv2/referansAlan/{Kdv2TaxCode}", Codes),
        new("rates/KDV1", "/kdv1/referansAlanOran", Rates),
        new("rates/KDV2", $"/kdv2/referansAlanOran/{Kdv2TaxCode}", Rates),
        .. MuhsgkEnums.Select(name => new ReferenceSource($"codes/MUHSGK/{name}", $"/muhsgk/enum/{name}", data => CodesOf(name, data))),
        new("professions/MUHSGK", "/muhsgk/meslek-kod/tum-meslek-kodlari", CodeNames),
        new("sgkProvinces/MUHSGK", "/muhsgk/sicil/il", CodeNames),
        new("sgkDistricts/MUHSGK", "/muhsgk/sicil/tum-ilceler", SgkDistricts),
    ];

    public static ReferenceSource? Find(string name) =>
        All.FirstOrDefault(source => source.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<JsonNode> Items(JsonNode? data) =>
        (data as JsonArray ?? new JsonArray()).OfType<JsonNode>();

    // First of the given fields GIB filled; GIB names the same field differently per declaration.
    private static JsonNode? First(JsonNode item, params string[] names) =>
        names.Select(name => item[name]).FirstOrDefault(value => value is not null)?.DeepClone();

    private static JsonArray TaxOffices(JsonNode? data) =>
        new(Items(data)
            .Select(x => (JsonNode)new JsonObject { ["code"] = First(x, "kod"), ["name"] = First(x, "ad") })
            .ToArray());

    // Plain { kod, ad | aciklama } lists: countries, professions, provinces.
    private static JsonArray CodeNames(JsonNode? data) =>
        new(Items(data)
            .Select(x => (JsonNode)new JsonObject { ["code"] = First(x, "kod"), ["name"] = First(x, "ad", "aciklama") })
            .ToArray());

    private static JsonArray Districts(JsonNode? data) =>
        new(Items(data)
            .Select(x => (JsonNode)new JsonObject
            {
                ["code"] = First(x, "ilIlceKodu"),
                ["name"] = First(x, "ilce"),
                ["provinceCode"] = First(x, "ilKodu"),
                ["provinceName"] = First(x, "il"),
            })
            .ToArray());

    private static JsonArray SgkDistricts(JsonNode? data) =>
        new(Items(data)
            .Select(x => (JsonNode)new JsonObject
            {
                ["code"] = First(x, "kod"),
                ["name"] = First(x, "ad"),
                ["provinceCode"] = First(x, "ilKodu"),
            })
            .ToArray());

    // One MUHSGK code list in the format of the KDV code lists; its category is the list's name.
    private static JsonArray CodesOf(string category, JsonNode? data) =>
        new(Items(data)
            .Select(x => (JsonNode)new JsonObject
            {
                ["category"] = category,
                ["code"] = First(x, "kod"),
                ["name"] = First(x, "aciklama", "ad"),
                ["validFrom"] = null,
                ["validTo"] = null,
            })
            .ToArray());

    // KDV1: baslangicTarihi/bitisTarihi/durum, KDV2: gecerlilikBaslangicTarihi/gecerlilikBitisTarihi/durum,
    // MUHSGK: { versiyonlar: [ { vergiKod, baslangicTarih, bitisTarih, versiyon } ] } with no status.
    private static JsonArray Versions(JsonNode? data) =>
        new(Items(data is JsonObject muhsgk ? muhsgk["versiyonlar"] : data)
            .Select(x => (JsonNode)new JsonObject
            {
                ["taxCode"] = First(x, "vergiKod"),
                ["version"] = First(x, "versiyon"),
                ["validFrom"] = First(x, "baslangicTarihi", "gecerlilikBaslangicTarihi", "baslangicTarih"),
                ["validTo"] = First(x, "bitisTarihi", "gecerlilikBitisTarihi", "bitisTarih"),
                ["active"] = x["durum"]?.GetValue<string>() is not { } status || status == "AKTIF",
            })
            .ToArray());

    private static JsonArray Codes(JsonNode? data) =>
        new(Items(data)
            .Select(x => (JsonNode)new JsonObject
            {
                ["category"] = First(x, "kategori"),
                ["code"] = First(x, "kod"),
                ["name"] = First(x, "gorunenAd"),
                ["validFrom"] = First(x, "gecerlilikBaslangicTarihi"),
                ["validTo"] = First(x, "gecerlilikBitisTarihi"),
            })
            .ToArray());

    private static JsonArray Rates(JsonNode? data) =>
        new(Items(data)
            .Select(x => (JsonNode)new JsonObject
            {
                ["category"] = First(x, "kategori"),
                ["code"] = First(x, "kod"),
                ["rate"] = First(x, "oran"),
                ["validFrom"] = First(x, "gecerlilikBaslangicTarihi"),
                ["validTo"] = First(x, "gecerlilikBitisTarihi"),
            })
            .ToArray());
}

/// <summary>
/// Last successfully fetched items of a source, and the last failure since. Hash
/// identifies the items: IFS sends the hash it has and gets the items only when
/// they changed.
/// </summary>
public sealed record ReferenceSnapshot(JsonArray? Items, string? Hash, DateTimeOffset? FetchedAt, string? LastError, DateTimeOffset? LastErrorAt)
{
    public static string HashOf(JsonArray items) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(items.ToJsonString())))[..16];
}

/// <summary>
/// Holds the reference data between refreshes. A failed refresh keeps the last good
/// items, so IFS keeps getting data while GIB is down. With Bridge:ReferenceDataPath
/// set the items are also kept on disk and survive a restart.
/// </summary>
public sealed class ReferenceStore
{
    private readonly ConcurrentDictionary<string, ReferenceSnapshot> snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? path;
    private readonly ILogger<ReferenceStore> logger;

    public ReferenceStore(IOptions<BridgeOptions> options, ILogger<ReferenceStore> logger)
    {
        this.logger = logger;
        path = string.IsNullOrWhiteSpace(options.Value.ReferenceDataPath) ? null : options.Value.ReferenceDataPath;
        if (path is not null)
        {
            Load(path);
        }
    }

    public ReferenceSnapshot? Get(string name) => snapshots.GetValueOrDefault(name);

    public void Succeeded(string name, JsonArray items)
    {
        var snapshot = new ReferenceSnapshot(items, ReferenceSnapshot.HashOf(items), DateTimeOffset.UtcNow, null, null);
        snapshots[name] = snapshot;
        if (path is not null)
        {
            try
            {
                Directory.CreateDirectory(path);
                File.WriteAllText(FileOf(path, name), JsonSerializer.Serialize(snapshot));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Reference data {Source} could not be written to {Path}", name, path);
            }
        }
    }

    public void Failed(string name, string error) =>
        snapshots.AddOrUpdate(name,
            _ => new ReferenceSnapshot(null, null, null, error, DateTimeOffset.UtcNow),
            (_, old) => old with { LastError = error, LastErrorAt = DateTimeOffset.UtcNow });

    private static string FileOf(string folder, string name) => Path.Combine(folder, name.Replace('/', '_') + ".json");

    private void Load(string folder)
    {
        foreach (var source in ReferenceSources.All)
        {
            var file = FileOf(folder, source.Name);
            try
            {
                if (File.Exists(file) && JsonSerializer.Deserialize<ReferenceSnapshot>(File.ReadAllText(file)) is { Items: not null } snapshot)
                {
                    snapshots[source.Name] = snapshot;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Stored reference data {File} could not be read", file);
            }
        }
    }
}

/// <summary>Fetches one reference source from GIB into the store.</summary>
public sealed class ReferenceFetcher(GibForwarder forwarder, ReferenceStore store, ILogger<ReferenceFetcher> logger)
{
    /// <returns>The GIB answer when GIB refused the call, otherwise null.</returns>
    public async Task<GibResponse?> FetchAsync(ReferenceSource source, string taxpayerId, CancellationToken cancellationToken)
    {
        GibResponse answer;
        try
        {
            answer = await forwarder.ForwardAsync(new GibRequest("GET", source.GibPath, taxpayerId, null), cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            store.Failed(source.Name, $"GIB could not be reached: {ex.Message}");
            throw;
        }

        if (answer.Status != StatusCodes.Status200OK || answer.Body is not { ValueKind: JsonValueKind.Object } body)
        {
            var error = $"GIB answered {answer.Status}: {Truncate(answer.Body?.GetRawText())}";
            store.Failed(source.Name, error);
            logger.LogWarning("Reference data {Source} not refreshed: {Error}", source.Name, error);
            return answer;
        }

        var items = Sorted(source.Convert(JsonNode.Parse(body.GetRawText())?["data"]));
        store.Succeeded(source.Name, items);
        logger.LogInformation("Reference data {Source} refreshed: {Count} items", source.Name, items.Count);
        return null;
    }

    private static string? Truncate(string? text) => text is { Length: > 500 } ? text[..500] : text;

    // GIB does not always list items in the same order; sorted, the same data always
    // gets the same hash and IFS is not sent unchanged data again.
    private static JsonArray Sorted(JsonArray items) =>
        new(items
            .OfType<JsonNode>()
            .OrderBy(item => Key(item, "taxCode"), StringComparer.Ordinal)
            .ThenBy(item => Key(item, "category"), StringComparer.Ordinal)
            .ThenBy(item => Key(item, "code"), StringComparer.Ordinal)
            .ThenBy(item => Key(item, "version").PadLeft(10, '0'), StringComparer.Ordinal)
            .ThenBy(item => item.ToJsonString(), StringComparer.Ordinal)
            .Select(item => item.DeepClone())
            .ToArray());

    private static string Key(JsonNode item, string name) => item[name]?.ToJsonString().Trim('"') ?? "";
}

/// <summary>
/// Refreshes all reference sources from GIB in the background: shortly after start and
/// then every Bridge:ReferenceRefreshHours. GIB is called with Gib:ProbeTaxpayerId
/// (or the first taxpayer of the first client): the data is the same for everyone.
/// </summary>
public sealed class ReferenceRefresher(
    IServiceScopeFactory scopes,
    IOptionsMonitor<BridgeOptions> bridgeOptions,
    ClientStore clientStore,
    IOptions<GibOptions> gibOptions,
    ILogger<ReferenceRefresher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (bridgeOptions.CurrentValue.ReferenceRefreshHours <= 0)
        {
            logger.LogInformation("Background refresh of reference data is off (Bridge:ReferenceRefreshHours <= 0)");
            return;
        }

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                await RefreshAllAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromHours(Math.Max(1, bridgeOptions.CurrentValue.ReferenceRefreshHours)), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task RefreshAllAsync(CancellationToken cancellationToken)
    {
        var taxpayer = ProbeTaxpayer();
        if (taxpayer is null)
        {
            logger.LogWarning("Reference data not refreshed: configure Gib:ProbeTaxpayerId or a client with a taxpayer");
            return;
        }

        using var scope = scopes.CreateScope();
        var fetcher = scope.ServiceProvider.GetRequiredService<ReferenceFetcher>();
        foreach (var source in ReferenceSources.All)
        {
            try
            {
                await fetcher.FetchAsync(source, taxpayer, cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Reference data {Source} not refreshed", source.Name);
            }
        }
    }

    private string? ProbeTaxpayer()
    {
        var probe = gibOptions.Value.ProbeTaxpayerId;
        return !string.IsNullOrEmpty(probe)
            ? probe
            : clientStore.Clients.Where(client => client.Enabled).SelectMany(client => client.TaxpayerIds).FirstOrDefault(id => id != "*");
    }
}

/// <summary>
/// Metadata packages we publish ourselves (declaration types, tabs, sections, fields,
/// code lists GIB does not serve, setup templates): one &lt;type&gt;.json file per
/// declaration type in Bridge:PackagePath. The master IFS publishes them
/// (POST /reference/packages); a file copied there works as well.
/// </summary>
public sealed partial class MetadataPackages(IOptionsMonitor<BridgeOptions> options, ILogger<MetadataPackages> logger)
{
    public const string Format = "TREBYN_METADATA_PACKAGE";

    public List<JsonObject> Read()
    {
        var packages = new List<JsonObject>();
        var folder = options.CurrentValue.PackagePath;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return packages;
        }

        foreach (var file in Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(file)) is JsonObject package
                    && package["format"]?.GetValue<string>() == Format
                    && package["declarationTypeCode"] is not null
                    && package["packageVersion"] is not null)
                {
                    packages.Add(package);
                }
                else
                {
                    logger.LogWarning("{File} is not a {Format} file (format, declarationTypeCode, packageVersion); skipped", file, Format);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
            {
                logger.LogWarning(ex, "Metadata package {File} could not be read; skipped", file);
            }
        }
        return packages;
    }

    /// <summary>Version and export time of the package published for each declaration type.</summary>
    public JsonArray Published() =>
        new(Read()
            .Select(package => (JsonNode)new JsonObject
            {
                ["declarationTypeCode"] = package["declarationTypeCode"]?.DeepClone(),
                ["packageVersion"] = package["packageVersion"]?.DeepClone(),
                ["exportedAt"] = package["exportedAt"]?.DeepClone(),
            })
            .ToArray());

    /// <summary>
    /// Publishes a package: it replaces the one of its declaration type, whose version
    /// it must exceed (customers apply a package only when its version is above theirs).
    /// </summary>
    /// <returns>An error message, or null when published.</returns>
    public string? Publish(JsonObject package)
    {
        var folder = options.CurrentValue.PackagePath;
        if (string.IsNullOrWhiteSpace(folder))
        {
            return "This bridge has no package folder (Bridge:PackagePath).";
        }
        if (package["format"]?.GetValue<string>() != Format)
        {
            return $"Not a {Format} document.";
        }
        if (package["declarationTypeCode"]?.GetValue<string>() is not { } type || !TypeCodePattern().IsMatch(type))
        {
            return "declarationTypeCode must be 1-20 upper-case letters, digits or _.";
        }
        if (package["packageVersion"] is not JsonValue versionValue || !versionValue.TryGetValue(out int version) || version <= 0)
        {
            return "packageVersion must be a whole number above 0.";
        }

        var published = Read().FirstOrDefault(p => p["declarationTypeCode"]?.GetValue<string>() == type);
        if (published?["packageVersion"] is JsonValue current && current.TryGetValue(out int currentVersion) && version <= currentVersion)
        {
            return $"Version {currentVersion} of {type} is published; a new package needs a higher version.";
        }

        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, type.ToLowerInvariant() + ".json");
        var temporary = file + ".tmp";
        File.WriteAllText(temporary, package.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, file, overwrite: true);
        logger.LogInformation("Metadata package {Type} version {Version} published to {File}", type, version, file);
        return null;
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Z0-9_]{1,20}$")]
    private static partial System.Text.RegularExpressions.Regex TypeCodePattern();
}

/// <summary>
/// Answers the /reference/ paths of the /api/gib envelope:
/// /reference/bundle[?known=name:hash,name:hash] - everything IFS refreshes from, in
/// one answer; sources whose hash IFS already has come without items (unchanged),
/// and a package whose version IFS has (known=PACKAGE/KDV1:3) is left out;
/// /reference/{source} - one source, e.g. /reference/taxOffices or /reference/codes/KDV1;
/// GET /reference/packages - the published packages (master only);
/// POST /reference/packages - publishes the package in the body (master only).
/// Items come from the store; a source never fetched yet is fetched from GIB first.
/// Answers have GIB's shape ({ "data": ... }) so IFS reads them like GIB answers.
/// </summary>
public sealed class ReferenceData(ReferenceStore store, ReferenceFetcher fetcher, MetadataPackages packages)
{
    public const string PathPrefix = "/reference/";

    private const string PackagesPath = PathPrefix + "packages";

    public static bool IsReferencePath(string? path) =>
        path is not null && path.StartsWith(PathPrefix, StringComparison.OrdinalIgnoreCase);

    public static bool IsPublishPath(string? path) =>
        path is not null && path.Split('?')[0].TrimEnd('/').Equals(PackagesPath, StringComparison.OrdinalIgnoreCase);

    /// <returns>null when the path is not a known reference path.</returns>
    public async Task<GibResponse?> AnswerAsync(GibRequest request, BridgeClient client, CancellationToken cancellationToken)
    {
        var path = request.Path!;
        var taxpayerId = request.TaxpayerId!;
        if (IsPublishPath(path))
        {
            if (!client.MetadataMaster)
            {
                return Refused(StatusCodes.Status403Forbidden, "Only the metadata master may read or publish metadata packages.");
            }
            if (request.Method!.Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                return Answer(packages.Published());
            }
            if (request.Body is not { ValueKind: JsonValueKind.Object } body || JsonNode.Parse(body.GetRawText()) is not JsonObject package)
            {
                return Refused(StatusCodes.Status400BadRequest, "The body must be a metadata package.");
            }
            return packages.Publish(package) is { } error
                ? Refused(StatusCodes.Status409Conflict, error)
                : Answer(new JsonObject
                {
                    ["declarationTypeCode"] = package["declarationTypeCode"]?.DeepClone(),
                    ["packageVersion"] = package["packageVersion"]?.DeepClone(),
                });
        }

        var parts = path[PathPrefix.Length..].Split('?', 2);
        var name = parts[0].Trim('/');
        if (name.Equals("bundle", StringComparison.OrdinalIgnoreCase))
        {
            return await BundleAsync(client, taxpayerId, KnownHashes(parts.Length > 1 ? parts[1] : ""), cancellationToken);
        }

        if (ReferenceSources.Find(name) is not { } source)
        {
            return null;
        }

        if (store.Get(source.Name)?.Items is null && await fetcher.FetchAsync(source, taxpayerId, cancellationToken) is { } refused)
        {
            return refused;
        }
        return Answer(store.Get(source.Name)!.Items!.DeepClone());
    }

    // Every source with its items (null when it never succeeded) and the time GIB
    // gave them, the published metadata packages, and what the calling client is.
    private async Task<GibResponse> BundleAsync(BridgeClient client, string taxpayerId, Dictionary<string, string> known, CancellationToken cancellationToken)
    {
        var sources = new JsonObject();
        foreach (var source in ReferenceSources.All)
        {
            if (store.Get(source.Name)?.Items is null)
            {
                try
                {
                    await fetcher.FetchAsync(source, taxpayerId, cancellationToken);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    // Recorded in the store; the source goes out with its error.
                }
            }

            var snapshot = store.Get(source.Name);
            var unchanged = snapshot?.Hash is { } hash && known.GetValueOrDefault(source.Name) == hash;
            sources[source.Name] = new JsonObject
            {
                ["fetchedAt"] = snapshot?.FetchedAt?.ToString("O"),
                ["hash"] = snapshot?.Hash,
                ["unchanged"] = unchanged,
                ["error"] = snapshot?.LastError,
                ["items"] = unchanged ? null : snapshot?.Items?.DeepClone(),
            };
        }

        return Answer(new JsonObject
        {
            ["generatedAt"] = DateTimeOffset.UtcNow.ToString("O"),
            ["client"] = new JsonObject { ["id"] = client.Id, ["metadataMaster"] = client.MetadataMaster },
            ["sources"] = sources,
            ["packages"] = NewPackages(known),
        });
    }

    // The published packages, except those whose version IFS reports as installed.
    private JsonArray NewPackages(Dictionary<string, string> known) =>
        new(packages.Read()
            .Where(package => known.GetValueOrDefault(PackagePrefix + package["declarationTypeCode"]?.GetValue<string>())
                              != package["packageVersion"]?.ToJsonString())
            .Select(package => (JsonNode)package)
            .ToArray());

    private const string PackagePrefix = "PACKAGE/";

    // known=taxOffices:1A2B...,codes/KDV1:3C4D... (URL encoded or not).
    private static Dictionary<string, string> KnownHashes(string query)
    {
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in query.Split('&'))
        {
            var pair = parameter.Split('=', 2);
            if (pair.Length == 2 && pair[0] == "known")
            {
                foreach (var entry in Uri.UnescapeDataString(pair[1]).Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var separator = entry.LastIndexOf(':');
                    if (separator > 0)
                    {
                        known[entry[..separator]] = entry[(separator + 1)..];
                    }
                }
            }
        }
        return known;
    }

    // Refusals in GIB's shape, so IFS shows them like GIB errors.
    private static GibResponse Refused(int status, string message) =>
        new(status, JsonSerializer.SerializeToElement(new JsonObject
        {
            ["messages"] = new JsonObject
            {
                ["errorMessages"] = new JsonArray(new JsonObject { ["message"] = message, ["messageType"] = "ERROR" }),
            },
        }));

    private static GibResponse Answer(JsonNode data) =>
        new(StatusCodes.Status200OK, JsonSerializer.SerializeToElement(new JsonObject { ["data"] = data }));
}
