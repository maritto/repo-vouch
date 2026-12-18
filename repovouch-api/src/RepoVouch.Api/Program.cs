using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using RepoVouch.Api.Cli;
using RepoVouch.Api.Endpoints;
using RepoVouch.Api.Http;
using RepoVouch.Core.Review;
using RepoVouch.Infrastructure;
using RepoVouch.Infrastructure.Configuration;
using RepoVouch.Infrastructure.Data;

// `repovouch-api token ...` runs the operator CLI instead of the web server (admin.md section 4).
if (args.Length > 0 && args[0] == "token") return await TokenCli.RunAsync(args[1..]);

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRepoVouchInfrastructure();
builder.Services.AddSingleton<ApiRateLimits>();
builder.Services.AddOptions<ForwardedHeadersOptions>().Configure<RepoVouchSettings>(ConfigureForwardedHeaders);
builder.WebHost.ConfigureKestrel(o => o.AddServerHeader = false);

var app = builder.Build();

// Fail fast on invalid configuration, then prepare the database.
var settings = app.Services.GetRequiredService<RepoVouchSettings>();
var reviewers = app.Services.GetRequiredService<IReviewerRegistry>();
app.Logger.LogInformation("Review models: {Models}; default {Default}", string.Join(", ", reviewers.Models.Select(m => $"{m.Id} ({m.Provider} {m.Model})")),
    reviewers.Default.Id);
if (!ReviewAvailability.ChecksAvailable(settings, reviewers))
    app.Logger.LogWarning("New checks are unavailable: {Reason}", settings.WorkerConcurrency <= 0
        ? "the worker is disabled (REPOVOUCH_WORKER_CONCURRENCY=0)"
        : "no LLM API key is configured (ANTHROPIC_API_KEY)");
await DatabaseInitializer.InitializeAsync(app.Services);

app.UseForwardedHeaders();
app.UseMiddleware<RequestContextMiddleware>();
app.UseMiddleware<ProblemMiddleware>();
app.UseMiddleware<Cors>();
app.UseRouting();
app.UseMiddleware<ApiGate>();

app.MapPublicEndpoints();
app.MapAdminEndpoints();

// Health endpoints (admin.md section 6): outside /api/v1, no auth, rate limiting or CORS.
app.MapGet("/healthz", () => ApiHttp.Json(new { status = "ok" }));
app.MapGet("/readyz", async (RepoVouchDbContext db, RepoVouchSettings s, IReviewerRegistry reviewer, CancellationToken ct) =>
{
    // "checks" reflects configuration only; /readyz never calls the LLM provider.
    var checks = ReviewAvailability.ChecksAvailable(s, reviewer) ? "available" : "unavailable";
    return await DatabaseInitializer.IsReadyAsync(db, s, ct)
        ? ApiHttp.Json(new { status = "ok", checks })
        : ApiHttp.Json(new { status = "unavailable", checks }, StatusCodes.Status503ServiceUnavailable);
});

await app.RunAsync();
return 0;

static void ConfigureForwardedHeaders(ForwardedHeadersOptions o, RepoVouchSettings s)
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.ForwardLimit = null; // walk back through every trusted proxy
    foreach (var entry in s.TrustedProxies)
    {
        if (entry.Contains('/'))
        {
            var network = System.Net.IPNetwork.Parse(entry);
            o.KnownIPNetworks.Add(network);
            // Kestrel on a dual-stack socket reports IPv4 peers as IPv4-mapped IPv6 addresses.
            if (network.BaseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                o.KnownIPNetworks.Add(new System.Net.IPNetwork(network.BaseAddress.MapToIPv6(), network.PrefixLength + 96));
        }
        else
        {
            var ip = IPAddress.Parse(entry);
            o.KnownProxies.Add(ip);
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) o.KnownProxies.Add(ip.MapToIPv6());
        }
    }
}

/// <summary>Entry point type, exposed for WebApplicationFactory in tests.</summary>
public partial class Program;

