using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RepoVouch.Core.Contracts;
using RepoVouch.Core.Domain;
using RepoVouch.Infrastructure.Data;
using RepoVouch.Infrastructure.Services;

namespace RepoVouch.Api.Http;

public enum CallerKind { Anonymous, Token, Invalid }

/// <summary>The resolved caller of an /api/v1 request (SM 10.2).</summary>
public sealed record Caller(CallerKind Kind, ApiTokenRecord? Token, string ClientKey)
{
    public bool IsAnonymous => Kind == CallerKind.Anonymous;
    public bool IsInvalid => Kind == CallerKind.Invalid;

    public Requester Requester => Token is null ? Requester.Anonymous : new Requester(RequesterKind.Token, Token.Id);
}

/// <summary>Endpoint metadata describing who may call it.</summary>
public enum AccessKind
{
    /// <summary>No authentication, no rate limit (GET /info).</summary>
    Public,
    /// <summary>Scope read, or anonymous when anonymousRead is true.</summary>
    Read,
    /// <summary>Any valid token (GET /token).</summary>
    AnyToken,
    /// <summary>Anonymous allowed (subject to anonymousRead), tokens allowed (POST /challenges).</summary>
    Challenge,
    /// <summary>Scope admin.</summary>
    Admin,
    /// <summary>POST /check-requests: authentication, authorization and rate limiting follow mcp-api.md 6.3 order inside the handler.</summary>
    Submission,
}

public sealed record AccessPolicy(AccessKind Kind);

public static class ApiHttp
{
    public const int MaxBodyBytes = 16 * 1024;
    private const string CallerKey = "rv.caller";
    private const string RateLimitKey = "rv.ratelimit";
    private static readonly byte[] IpSalt = RandomNumberGenerator.GetBytes(16);

    public static TBuilder WithAccess<TBuilder>(this TBuilder builder, AccessKind kind) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new AccessPolicy(kind));

    public static Caller GetCaller(this HttpContext ctx) =>
        ctx.Items.TryGetValue(CallerKey, out var c) && c is Caller caller ? caller : new Caller(CallerKind.Anonymous, null, ClientKey(ctx));

    public static void SetCaller(this HttpContext ctx, Caller caller) => ctx.Items[CallerKey] = caller;

    public static void SetRateLimit(this HttpContext ctx, BucketSnapshot snapshot) => ctx.Items[RateLimitKey] = snapshot;

    public static BucketSnapshot? GetRateLimit(this HttpContext ctx) =>
        ctx.Items.TryGetValue(RateLimitKey, out var s) ? s as BucketSnapshot : null;

    /// <summary>
    /// Salted hash of the client address (IPv4 address or IPv6 /64), taken after trusted-proxy processing (SM 10.4).
    /// Raw addresses are never stored (admin.md 3.5).
    /// </summary>
    public static string ClientKey(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        string material;
        if (ip is null) material = "unknown";
        else
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                var bytes = ip.GetAddressBytes();
                for (var i = 8; i < 16; i++) bytes[i] = 0;
                material = new IPAddress(bytes) + "/64";
            }
            else material = ip.ToString();
        }
        var hash = HMACSHA256.HashData(IpSalt, Encoding.UTF8.GetBytes(material));
        return "ip:" + Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
    }

    public static IResult Json(object value, int status = StatusCodes.Status200OK) =>
        Results.Json(value, RepoVouchJson.Options, "application/json; charset=utf-8", status);

    /// <summary>Reads a JSON body with the 16 KB limit (SM 10.1); malformed or mistyped input is invalid_request.</summary>
    public static async Task<T> ReadJsonBodyAsync<T>(HttpContext ctx, CancellationToken ct) where T : class
    {
        var contentType = ctx.Request.ContentType;
        if (!string.IsNullOrEmpty(contentType) && !IsJson(contentType))
            throw new ProblemException(ProblemCodes.InvalidRequest, "The request body must be application/json.", statusOverride: 415);
        if (ctx.Request.ContentLength > MaxBodyBytes) throw BodyTooLarge();

        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await ctx.Request.Body.ReadAsync(chunk, ct)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxBodyBytes) throw BodyTooLarge();
        }
        if (buffer.Length == 0) throw ProblemException.InvalidRequest("A JSON request body is required.");

        try
        {
            return JsonSerializer.Deserialize<T>(buffer.ToArray(), RepoVouchJson.Options)
                   ?? throw ProblemException.InvalidRequest("The request body must be a JSON object.");
        }
        catch (JsonException ex)
        {
            var field = ex.Path is { Length: > 2 } p && p.StartsWith("$.", StringComparison.Ordinal) ? p[2..] : null;
            throw new ProblemException(ProblemCodes.InvalidRequest, "The request body is not valid JSON or has a field of the wrong type.",
                new Dictionary<string, string[]> { [field ?? "body"] = [field is null ? "Malformed JSON." : "The value has the wrong type or format."] });
        }
    }

    private static bool IsJson(string contentType)
    {
        var media = contentType.Split(';')[0].Trim();
        return media.Equals("application/json", StringComparison.OrdinalIgnoreCase) || media.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }

    private static ProblemException BodyTooLarge() =>
        ProblemException.InvalidRequest($"The request body is larger than {MaxBodyBytes} bytes.", "body", "Too large.");

    // ---- Query parameters ----

    public static int ParseLimit(HttpRequest req, int maxPageSize)
    {
        var raw = req.Query["limit"].ToString();
        if (string.IsNullOrEmpty(raw)) return 20;
        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1 || n > maxPageSize)
            throw ProblemException.InvalidRequest($"limit must be an integer from 1 to {maxPageSize}.", "limit", $"Must be between 1 and {maxPageSize}.");
        return n;
    }

    public static bool ParseBool(HttpRequest req, string name, bool def)
    {
        var raw = req.Query[name].ToString();
        if (string.IsNullOrEmpty(raw)) return def;
        return raw.ToLowerInvariant() switch
        {
            "true" => true,
            "false" => false,
            _ => throw ProblemException.InvalidRequest($"{name} must be true or false.", name, "Must be true or false."),
        };
    }

    public static string Cursor(DateTime time, string id) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{time.Ticks.ToString(CultureInfo.InvariantCulture)}|{id}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static (DateTime Time, string Id)? ParseCursor(HttpRequest req)
    {
        var raw = req.Query["cursor"].ToString();
        if (string.IsNullOrEmpty(raw)) return null;
        try
        {
            var b64 = raw.Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
            var parts = text.Split('|');
            if (parts.Length == 2 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) &&
                ticks > 0 && ticks <= DateTime.MaxValue.Ticks && parts[1].Length is > 0 and <= 64)
                return (new DateTime(ticks, DateTimeKind.Utc), parts[1]);
        }
        catch (FormatException)
        {
        }
        throw ProblemException.InvalidRequest("The cursor is invalid or has expired.", "cursor", "Invalid cursor.");
    }
}
