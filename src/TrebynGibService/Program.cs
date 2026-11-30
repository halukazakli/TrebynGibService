using System.Diagnostics;
using Microsoft.Extensions.Options;
using TrebynGibService;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<GibOptions>(builder.Configuration.GetSection(GibOptions.Section));
builder.Services.Configure<BridgeOptions>(builder.Configuration.GetSection(BridgeOptions.Section));
builder.Services.AddSingleton<BridgeDatabase>();
builder.Services.AddSingleton<ClientStore>();
builder.Services.AddSingleton<ClientAuthenticator>();
builder.Services.AddHostedService<DatabaseInitializer>();
builder.Services.AddSingleton<RequestLog>();
builder.Services.AddHostedService(services => services.GetRequiredService<RequestLog>());
builder.Services.AddTransient<GibConnectivityCheck>();
builder.Services.AddSingleton<ReferenceStore>();
builder.Services.AddSingleton<MetadataPackages>();
builder.Services.AddTransient<ReferenceFetcher>();
builder.Services.AddTransient<ReferenceData>();
builder.Services.AddHostedService<ReferenceRefresher>();
builder.Services.AddHttpClient<GibForwarder>((services, http) =>
{
    var gib = services.GetRequiredService<IOptions<GibOptions>>().Value;
    http.BaseAddress = new Uri(gib.BaseUrl);
    http.Timeout = TimeSpan.FromSeconds(gib.TimeoutSeconds);
});
builder.Services.AddProblemDetails();

var app = builder.Build();

app.UseExceptionHandler();

app.MapGet("/health", () => Results.Ok("OK"));

// Real GIB round trip with the integrator credentials: 200 when GIB accepts this
// server, 503 otherwise. Needs client credentials so it cannot be used anonymously.
app.MapGet("/health/gib", async (
    string? taxpayerId,
    HttpRequest http,
    ClientAuthenticator authenticator,
    IOptions<GibOptions> gibOptions,
    GibConnectivityCheck check,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    var client = authenticator.Authenticate(http);
    if (client is null)
    {
        return BasicChallenge(http);
    }

    var taxpayer = taxpayerId
        ?? (string.IsNullOrEmpty(gibOptions.Value.ProbeTaxpayerId) ? null : gibOptions.Value.ProbeTaxpayerId)
        ?? client.TaxpayerIds.FirstOrDefault(id => id != "*");
    if (taxpayer is null || !RequestValidator.IsTaxpayerId(taxpayer))
    {
        return Results.Problem("Give a taxpayerId (10 digit VKN / 11 digit TCKN) or configure Gib:ProbeTaxpayerId.", statusCode: StatusCodes.Status400BadRequest);
    }
    if (!ClientAuthenticator.MayFileFor(client, taxpayer))
    {
        return Results.Problem($"Client is not allowed to file for taxpayer {taxpayer}.", statusCode: StatusCodes.Status403Forbidden);
    }

    var result = await check.RunAsync(taxpayer, cancellationToken);
    logger.LogInformation("GIB connectivity check by {Client}: reachable={Reachable} status={Status} publicIp={PublicIp}",
        client.Id, result.GibReachable, result.GibStatus, result.PublicIp);
    return Results.Json(result, statusCode: result.GibReachable ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
});

app.MapPost("/api/gib", async (
    GibRequest request,
    HttpContext context,
    ClientAuthenticator authenticator,
    IOptionsMonitor<BridgeOptions> bridgeOptions,
    GibForwarder forwarder,
    ReferenceData referenceData,
    RequestLog requestLog,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    var http = context.Request;
    var options = bridgeOptions.CurrentValue;
    var watch = Stopwatch.StartNew();
    var remoteIp = ClientAddress.Of(context, options);
    var client = authenticator.Authenticate(http);

    // Every call goes to request_log (the admin panel's monitor), refused ones too.
    IResult Done(IResult result, int httpStatus, int? gibStatus = null, int? bytes = null, string? error = null)
    {
        requestLog.Add(new RequestRecord(DateTimeOffset.UtcNow, client?.Id, request.TaxpayerId, request.Method,
            request.Path is { Length: > 400 } path ? path[..400] : request.Path, httpStatus, gibStatus,
            (int)watch.ElapsedMilliseconds, bytes, remoteIp?.ToString(), error is { Length: > 1000 } ? error[..1000] : error));
        return result;
    }

    if (client is null)
    {
        return Done(BasicChallenge(http), StatusCodes.Status401Unauthorized, error: "Unknown client or wrong secret");
    }

    if (!ClientAddress.IsAllowed(client, remoteIp))
    {
        logger.LogWarning("Client {Client} called from {Address}, which is not one of its allowed IPs", client.Id, remoteIp);
        return Done(Results.Problem($"Calls of client {client.Id} are not accepted from {remoteIp}.", statusCode: StatusCodes.Status403Forbidden),
            StatusCodes.Status403Forbidden, error: $"Address {remoteIp} not allowed");
    }

    var error = RequestValidator.Validate(request, options);
    if (error is not null)
    {
        logger.LogWarning("Rejected request from {Client}: {Error} ({Method} {Path})", client.Id, error, request.Method, request.Path);
        return Done(Results.Problem(error, statusCode: StatusCodes.Status400BadRequest), StatusCodes.Status400BadRequest, error: error);
    }

    if (!ClientAuthenticator.MayFileFor(client, request.TaxpayerId!))
    {
        logger.LogWarning("Client {Client} is not allowed to file for taxpayer {Taxpayer}", client.Id, request.TaxpayerId);
        return Done(Results.Problem($"Client is not allowed to file for taxpayer {request.TaxpayerId}.", statusCode: StatusCodes.Status403Forbidden),
            StatusCodes.Status403Forbidden, error: "Taxpayer not allowed for the client");
    }

    if (options.LogBodies)
    {
        logger.LogInformation("Request body {Method} {Path}: {Body}", request.Method, request.Path, request.Body?.GetRawText());
    }

    GibResponse response;
    try
    {
        if (ReferenceData.IsReferencePath(request.Path))
        {
            var reference = await referenceData.AnswerAsync(request, client, cancellationToken);
            if (reference is null)
            {
                return Done(Results.Problem("Unknown reference data path.", statusCode: StatusCodes.Status400BadRequest),
                    StatusCodes.Status400BadRequest, error: "Unknown reference data path");
            }
            response = reference;
        }
        else
        {
            response = await forwarder.ForwardAsync(request, cancellationToken);
        }
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        logger.LogError(ex, "GIB call failed for {Client}/{Taxpayer}: {Method} {Path}", client.Id, request.TaxpayerId, request.Method, request.Path);
        return Done(Results.Problem($"GIB could not be reached: {ex.Message}", statusCode: StatusCodes.Status502BadGateway),
            StatusCodes.Status502BadGateway, error: "GIB could not be reached: " + ex.Message);
    }

    logger.LogInformation("{Client}/{Taxpayer} {Method} {Path} -> {Status} in {Elapsed} ms{File}",
        client.Id, request.TaxpayerId, request.Method, request.Path, response.Status, watch.ElapsedMilliseconds,
        response.BinaryLength is { } length ? $" (file, {length} bytes)" : "");
    if (options.LogBodies && response.BinaryLength is null)
    {
        logger.LogInformation("Response body {Method} {Path}: {Body}", request.Method, request.Path, response.Body?.GetRawText());
    }

    var bytes = response.BinaryLength ?? response.Body?.GetRawText().Length;
    return Done(Results.Ok(response), StatusCodes.Status200OK, response.Status, bytes,
        response.Status >= 400 ? GibError(response) : null);
});

// First error message of a GIB answer, for the request log.
static string? GibError(GibResponse response)
{
    if (response.Body is { ValueKind: System.Text.Json.JsonValueKind.Object } body
        && body.TryGetProperty("messages", out var messages)
        && messages.ValueKind == System.Text.Json.JsonValueKind.Object
        && messages.TryGetProperty("errorMessages", out var errors)
        && errors.ValueKind == System.Text.Json.JsonValueKind.Array
        && errors.GetArrayLength() > 0
        && errors[0].TryGetProperty("message", out var message))
    {
        return message.ToString();
    }
    return $"GIB answered {response.Status}";
}

app.Run();

// The WWW-Authenticate header makes browsers show their login dialog, so the
// endpoints can also be tried from a browser.
static IResult BasicChallenge(HttpRequest http)
{
    http.HttpContext.Response.Headers.WWWAuthenticate = "Basic realm=\"TrebynGibService\", charset=\"UTF-8\"";
    return Results.Unauthorized();
}

public partial class Program;
