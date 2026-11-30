namespace TrebynGibService;

/// <summary>Connection to the GIB e-Beyanname REST API (integrator credentials).</summary>
public sealed class GibOptions
{
    public const string Section = "Gib";

    public string BaseUrl { get; set; } = "";
    public string Token { get; set; } = "";
    public string Channel { get; set; } = "ENTEGRATOR";
    public string Integrator { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 100;

    /// <summary>Taxpayer (MUKELLEF-VKN) used by the GIB connectivity check when the caller gives none.</summary>
    public string ProbeTaxpayerId { get; set; } = "";

    /// <summary>Service that echoes the caller's public IP, used by the connectivity check; empty disables it.</summary>
    public string PublicIpEchoUrl { get; set; } = "https://api.ipify.org";
}

public sealed class BridgeOptions
{
    public const string Section = "Bridge";

    public List<BridgeClient> Clients { get; set; } = [];

    /// <summary>Only GIB paths starting with one of these are forwarded.</summary>
    public List<string> AllowedPathPrefixes { get; set; } = [];

    /// <summary>Paths containing any of these are refused (e.g. "onayla" on a test bridge).</summary>
    public List<string> BlockedPathFragments { get; set; } = [];

    /// <summary>Hours between background refreshes of the GIB reference data (/reference/...); 0 turns it off.</summary>
    public int ReferenceRefreshHours { get; set; } = 6;

    /// <summary>Folder the reference data is also kept in, so it survives a restart; empty keeps it in memory only.</summary>
    public string ReferenceDataPath { get; set; } = "";

    /// <summary>Folder of the metadata packages (*.json) served in /reference/bundle.</summary>
    public string PackagePath { get; set; } = "/app/packages";

    /// <summary>Also log request/response bodies. Bodies hold taxpayer data - keep off in production.</summary>
    public bool LogBodies { get; set; }

    /// <summary>Seconds the clients read from the database are used before they are read again.</summary>
    public int ClientRefreshSeconds { get; set; } = 30;

    /// <summary>Days request_log entries are kept.</summary>
    public int RequestLogRetentionDays { get; set; } = 90;

    /// <summary>
    /// Networks of the proxies whose X-Forwarded-For is believed (the bridge's own nginx
    /// on the Docker network); from anywhere else the connection's address counts.
    /// </summary>
    public List<string> TrustedProxyNetworks { get; set; } = ["172.16.0.0/12"];
}

/// <summary>A customer IFS installation allowed to use the bridge.</summary>
public sealed class BridgeClient
{
    public string Id { get; set; } = "";

    /// <summary>Customer name, for people (admin panel, logs).</summary>
    public string Name { get; set; } = "";

    /// <summary>Hex SHA-256 of the client's secret; the secret itself is never stored.</summary>
    public string SecretSha256 { get; set; } = "";

    /// <summary>VKN/TCKN values this client may file for; "*" allows any.</summary>
    public List<string> TaxpayerIds { get; set; } = [];

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The IFS installation our metadata is maintained in: only it may publish metadata
    /// packages (POST /reference/packages), and it does not apply them itself.
    /// </summary>
    public bool MetadataMaster { get; set; }

    /// <summary>When on, calls are accepted only from <see cref="AllowedIps"/>.</summary>
    public bool IpRestrictionEnabled { get; set; }

    /// <summary>Addresses ("203.0.113.10") or networks ("203.0.113.0/24") the client calls from.</summary>
    public List<string> AllowedIps { get; set; } = [];
}
