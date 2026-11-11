using System.Text.Json;
using System.Text.Json.Serialization;

namespace TrebynGibService;

/// <summary>What IFS sends: one GIB call to make on behalf of a taxpayer.</summary>
public sealed record GibRequest(string? Method, string? Path, string? TaxpayerId, JsonElement? Body);

/// <summary>
/// What IFS gets back, always with HTTP 200 once the call reached GIB:
/// GIB's own status code and response body, unchanged.
/// </summary>
public sealed record GibResponse(int Status, JsonElement? Body)
{
    /// <summary>Size of a file answer (PDF) GIB sent; null for JSON answers.</summary>
    [JsonIgnore]
    public int? BinaryLength { get; init; }
}

/// <summary>A file GIB answered with, base64 encoded so it fits the JSON envelope.</summary>
public sealed record BinaryBody(string ContentType, string? FileName, string Base64);
