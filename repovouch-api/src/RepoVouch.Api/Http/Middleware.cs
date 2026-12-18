using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using RepoVouch.Core.Contracts;
using RepoVouch.Core.Domain;
using RepoVouch.Infrastructure.Configuration;
using RepoVouch.Infrastructure.Services;

namespace RepoVouch.Api.Http;

/// <summary>
/// First middleware: assigns <c>X-Request-Id</c> and registers the response finalizer that writes request ID,
/// default <c>Cache-Control</c>, <c>RateLimit-*</c> and CORS headers on every response (also on errors).
/// </summary>
public sealed class RequestContextMiddleware(RequestDelegate next)
{
    internal const string CorsOriginKey = "rv.cors";

    public Task InvokeAsync(HttpContext ctx)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        ctx.TraceIdentifier = id;
        ctx.Response.OnStarting(() =>
        {
            var h = ctx.Response.Headers;
            h["X-Request-Id"] = id;
            if (!h.ContainsKey("Cache-Control")) h.CacheControl = "no-store";
            if (ctx.GetRateLimit() is { } rl)
            {
                h["RateLimit-Limit"] = rl.Limit.ToString(CultureInfo.InvariantCulture);
                h["RateLimit-Remaining"] = rl.Remaining.ToString(CultureInfo.InvariantCulture);
                h["RateLimit-Reset"] = rl.ResetSeconds.ToString(CultureInfo.InvariantCulture);
            }
            if (ctx.Items.TryGetValue(CorsOriginKey, out var o) && o is string allowOrigin)
            {
                h.AccessControlAllowOrigin = allowOrigin;
                if (allowOrigin != "*") h.Append("Vary", "Origin");
                h.AccessControlExposeHeaders = Cors.ExposeHeaders;
            }
            return Task.CompletedTask;
        });
        return next(ctx);
    }
}

/// <summary>Turns exceptions and bodiless error statuses into RFC 9457 problem documents (SM 10.3).</summary>
public sealed class ProblemMiddleware(RequestDelegate next, ILogger<ProblemMiddleware> log)
{
    public async Task InvokeAsync(HttpContext ctx)
    {
        try
        {
            await next(ctx);
        }
        catch (ProblemException ex)
        {
            await WriteAsync(ctx, ex);
            return;
        }
        catch (BadHttpRequestException ex)
        {
            await WriteAsync(ctx, new ProblemException(ProblemCodes.InvalidRequest, "The request could not be read.",
                new Dictionary<string, string[]>(), statusOverride: ex.StatusCode == 413 ? 400 : ex.StatusCode is >= 400 and < 500 ? ex.StatusCode : 400));
            return;
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (IsDatabaseUnavailable(ex))
        {
            log.LogError(ex, "Database unavailable");
            await WriteAsync(ctx, new ProblemException(ProblemCodes.ServiceUnavailable, "The service cannot serve requests right now. Try again later."));
            return;
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Unhandled exception");
            await WriteAsync(ctx, new ProblemException(ProblemCodes.InternalError, "An unexpected error occurred."));
            return;
        }

        // Framework-produced errors without a body (unknown route, wrong method, wrong media type).
        if (!ctx.Response.HasStarted && ctx.Response.StatusCode >= 400 && string.IsNullOrEmpty(ctx.Response.ContentType) &&
            ctx.Response.ContentLength is null or 0)
        {
            var status = ctx.Response.StatusCode;
            var problem = status switch
            {
                404 => new ProblemException(ProblemCodes.NotFound, "No such resource or route."),
                405 => new ProblemException(ProblemCodes.InvalidRequest, $"Method {ctx.Request.Method} is not allowed for this resource.",
                    new Dictionary<string, string[]>(), statusOverride: 405),
                415 => new ProblemException(ProblemCodes.InvalidRequest, "Unsupported media type.", new Dictionary<string, string[]>(), statusOverride: 415),
                401 => new ProblemException(ProblemCodes.Unauthorized, "Authentication required."),
                403 => new ProblemException(ProblemCodes.Forbidden, "Forbidden."),
                >= 500 => new ProblemException(ProblemCodes.InternalError, "An unexpected error occurred.", statusOverride: status),
                _ => new ProblemException(ProblemCodes.InvalidRequest, "The request is invalid.", new Dictionary<string, string[]>(), statusOverride: status),
            };
            await WriteAsync(ctx, problem);
        }
    }

    private static bool IsDatabaseUnavailable(Exception ex) =>
        ex is DbException || (ex.InnerException is not null && IsDatabaseUnavailable(ex.InnerException));

    public static async Task WriteAsync(HttpContext ctx, ProblemException ex)
    {
        if (ctx.Response.HasStarted) return;
        var headers = ctx.Response.Headers;
        ctx.Response.Clear();
        ctx.Response.StatusCode = ex.Status;
        ctx.Response.ContentType = "application/problem+json";
        headers.CacheControl = "no-store";
        if (ex.Status == 401) headers.WWWAuthenticate = "Bearer";
        if (ex.Headers is not null)
            foreach (var (k, v) in ex.Headers) headers[k] = v;

        var body = new Dictionary<string, object?>
        {
            ["type"] = $"urn:repovouch:problem:{ex.Code}",
            ["title"] = ProblemCodes.TitleFor(ex.Code),
            ["status"] = ex.Status,
            ["detail"] = ex.Detail,
            ["instance"] = (ctx.Request.PathBase + ctx.Request.Path).ToString(),
            ["code"] = ex.Code,
            ["traceId"] = ctx.TraceIdentifier,
            ["errors"] = ex.Code == ProblemCodes.InvalidRequest ? ex.Errors ?? new Dictionary<string, string[]>() : null,
        };
        if (ex.Extensions is not null)
            foreach (var (k, v) in ex.Extensions) body[k] = v;

        await ctx.Response.WriteAsync(JsonSerializer.Serialize(body, RepoVouchJson.Options));
    }
}

/// <summary>CORS for cross-origin website deployments (api-web.md 6.2). Not applied to /api/v1/admin.</summary>
public sealed class Cors(RequestDelegate next, RepoVouchSettings settings)
{
    public const string ExposeHeaders = "RateLimit-Limit, RateLimit-Remaining, RateLimit-Reset, Retry-After, Location, X-Request-Id";

    public Task InvokeAsync(HttpContext ctx)
    {
        var path = ctx.Request.Path;
        if (!path.StartsWithSegments("/api/v1")) return next(ctx);

        var isAdmin = path.StartsWithSegments("/api/v1/admin");
        var allowOrigin = isAdmin ? null : AllowedOrigin(ctx.Request.Headers.Origin.ToString());

        if (HttpMethods.IsOptions(ctx.Request.Method))
        {
            // Preflight: 204, no authentication, no rate limit.
            if (allowOrigin is not null)
            {
                ctx.Items[RequestContextMiddleware.CorsOriginKey] = allowOrigin;
                var h = ctx.Response.Headers;
                h.AccessControlAllowMethods = "GET, POST, OPTIONS";
                h.AccessControlAllowHeaders = "Accept, Content-Type, Authorization";
                h.AccessControlMaxAge = "600";
            }
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        }

        if (allowOrigin is not null) ctx.Items[RequestContextMiddleware.CorsOriginKey] = allowOrigin;
        return next(ctx);
    }

    private string? AllowedOrigin(string origin)
    {
        if (settings.CorsAllowedOrigins.Count == 0 || string.IsNullOrEmpty(origin)) return null;
        if (settings.CorsAllowAny) return "*";
        return settings.CorsAllowedOrigins.Any(o => string.Equals(o, origin, StringComparison.OrdinalIgnoreCase)) ? origin : null;
    }
}

/// <summary>
/// Resolves the caller, applies the <c>read</c> bucket and enforces the endpoint's <see cref="AccessPolicy"/>
/// for every /api/v1 request (SM 10.2, 10.4). Runs after routing so endpoint metadata is available.
/// </summary>
public sealed class ApiGate(RequestDelegate next, RepoVouchSettings settings, ApiRateLimits limits)
{
    public async Task InvokeAsync(HttpContext ctx, TokenService tokens)
    {
        if (!ctx.Request.Path.StartsWithSegments("/api/v1"))
        {
            await next(ctx);
            return;
        }

        var policy = ctx.GetEndpoint()?.Metadata.GetMetadata<AccessPolicy>();
        if (policy?.Kind == AccessKind.Public)
        {
            await next(ctx);
            return;
        }

        var caller = await ResolveCallerAsync(ctx, tokens);
        ctx.SetCaller(caller);
        if (policy?.Kind == AccessKind.Submission)
        {
            await next(ctx);
            return;
        }

        // Contract gap: SM 10.4 does not say which bucket a request with an invalid token uses. It is counted against
        // the client address (anonymous read bucket), which also slows down token guessing.
        var (allowed, snapshot) = limits.ConsumeRead(caller);
        ctx.SetRateLimit(snapshot);
        if (!allowed) throw ApiRateLimits.RateLimited(snapshot);
        if (caller.IsInvalid) throw InvalidToken();

        switch (policy?.Kind)
        {
            case AccessKind.Read:
                if (caller.IsAnonymous && !settings.AnonymousRead) throw TokenRequired();
                if (caller.Token is { } t && !t.HasScope(TokenScopes.Read)) throw MissingScope(TokenScopes.Read);
                break;
            case AccessKind.Challenge:
                if (caller.IsAnonymous && !settings.AnonymousRead) throw TokenRequired();
                break;
            case AccessKind.AnyToken:
                if (caller.IsAnonymous) throw TokenRequired();
                break;
            case AccessKind.Admin:
                if (caller.IsAnonymous) throw TokenRequired();
                if (!caller.Token!.HasScope(TokenScopes.Admin)) throw MissingScope(TokenScopes.Admin);
                break;
        }
        await next(ctx);
    }

    public static async Task<Caller> ResolveCallerAsync(HttpContext ctx, TokenService tokens)
    {
        var clientKey = ApiHttp.ClientKey(ctx);
        if (!ctx.Request.Headers.TryGetValue("Authorization", out var values)) return new Caller(CallerKind.Anonymous, null, clientKey);
        var header = values.ToString();
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return new Caller(CallerKind.Invalid, null, clientKey);
        var token = await tokens.AuthenticateAsync(header[prefix.Length..].Trim(), ctx.RequestAborted);
        return token is null ? new Caller(CallerKind.Invalid, null, clientKey) : new Caller(CallerKind.Token, token, clientKey);
    }

    public static ProblemException InvalidToken() =>
        new(ProblemCodes.Unauthorized, "The Authorization header is malformed, or the token is unknown, expired or revoked.");

    public static ProblemException TokenRequired() =>
        new(ProblemCodes.Unauthorized, "This endpoint requires an API token: send Authorization: Bearer rvk_...");

    public static ProblemException MissingScope(string scope) =>
        new(ProblemCodes.Forbidden, $"The token lacks the '{scope}' scope required for this endpoint.");
}
