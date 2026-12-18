using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using RepoVouch.Core.Hosts;
using RepoVouch.Core.Review;
using RepoVouch.Infrastructure.Configuration;
using RepoVouch.Infrastructure.Data;
using RepoVouch.Infrastructure.Hosts;
using RepoVouch.Infrastructure.Review;
using RepoVouch.Infrastructure.Services;
using RepoVouch.Infrastructure.Worker;

namespace RepoVouch.Infrastructure;

public static class DependencyInjection
{
    /// <summary>Settings, database and domain services (used by both the web host and the CLI).</summary>
    public static IServiceCollection AddRepoVouchData(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(sp => RepoVouchSettings.Load(sp.GetRequiredService<IConfiguration>()));
        services.AddDbContext<RepoVouchDbContext>((sp, options) =>
        {
            var settings = sp.GetRequiredService<RepoVouchSettings>();
            if (string.IsNullOrWhiteSpace(settings.DbConnection))
                throw new InvalidOperationException("REPOVOUCH_DB_CONNECTION is required.");
            if (settings.DbProvider == DatabaseProvider.Sqlite) options.UseSqlite(settings.DbConnection);
            else options.UseNpgsql(settings.DbConnection);
        });
        services.TryAddSingleton<RunningChecks>();
        services.TryAddSingleton<WorkerSignal>();
        services.AddScoped<ReadModel>();
        services.AddScoped<LookupService>();
        services.AddScoped<CheckRequestService>();
        services.AddScoped<TokenService>();
        return services;
    }

    /// <summary>Everything the API process needs: data services, rate limits, challenges, the host adapter, the reviewer and the worker.</summary>
    public static IServiceCollection AddRepoVouchInfrastructure(this IServiceCollection services)
    {
        services.AddRepoVouchData();
        services.TryAddSingleton<RateLimiter>();
        services.TryAddSingleton<ChallengeService>();

        services.AddHttpClient<ISourceHostClient, GitHubClient>(GitHubClient.HttpClientName,
            (sp, http) => GitHubClient.Configure(http, sp.GetRequiredService<RepoVouchSettings>()));
        services.AddHttpClient(OpenAiHttpClientName, (sp, http) =>
            {
                http.Timeout = TimeSpan.FromSeconds(sp.GetRequiredService<RepoVouchSettings>().CheckTimeoutSeconds);
                http.MaxResponseContentBufferSize = 32 * 1024 * 1024;
            })
            // The key goes only to the configured base URL: never follow a redirect elsewhere.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.TryAddSingleton<IReviewerRegistry>(sp => CreateReviewers(sp));
        services.AddScoped<CheckProcessor>();
        services.AddHostedService<CheckWorker>();
        return services;
    }

    public const string OpenAiHttpClientName = "openai-compatible";

    /// <summary>One reviewer per configured model (admin.md 5.4).</summary>
    public static IReviewerRegistry CreateReviewers(IServiceProvider sp)
    {
        var settings = sp.GetRequiredService<RepoVouchSettings>();
        var logs = sp.GetRequiredService<ILoggerFactory>();
        var http = sp.GetRequiredService<IHttpClientFactory>();
        return new ReviewerRegistry(settings.LlmModels.Select(m => new ReviewModel(m.Id, m.Provider, m.Model, m.IsDefault, m.InputBudgetTokens,
            m.Provider == Core.Domain.ModelProviders.OpenAiCompatible
                ? new OpenAiCompatibleReviewer(m, http.CreateClient(OpenAiHttpClientName), logs.CreateLogger<OpenAiCompatibleReviewer>())
                : new ClaudeRepositoryReviewer(m, settings.CheckTimeoutSeconds, logs.CreateLogger<ClaudeRepositoryReviewer>()))));
    }
}

public static class DatabaseInitializer
{
    /// <summary>
    /// Applies migrations (PostgreSQL) or creates the schema (SQLite, dev/test), then registers the bootstrap admin token.
    /// Retries the connection for a while so that the API can start before the database container is ready.
    /// </summary>
    public static async Task InitializeAsync(IServiceProvider services, CancellationToken ct = default)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var settings = sp.GetRequiredService<RepoVouchSettings>();
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("RepoVouch.Database");
        var db = sp.GetRequiredService<RepoVouchDbContext>();

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (settings.DbProvider == DatabaseProvider.Sqlite) await db.Database.EnsureCreatedAsync(ct);
                else await db.Database.MigrateAsync(ct);
                break;
            }
            catch (Exception ex) when (attempt < 15 && IsTransientConnectionError(ex))
            {
                log.LogWarning("Database not reachable yet (attempt {Attempt}): {Message}", attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }

        if (settings.BootstrapAdminToken is { } secret)
        {
            var created = await sp.GetRequiredService<TokenService>().EnsureBootstrapTokenAsync(secret, ct);
            if (created) log.LogInformation("Registered the bootstrap admin token from REPOVOUCH_BOOTSTRAP_ADMIN_TOKEN");
        }
    }

    private static bool IsTransientConnectionError(Exception ex) =>
        ex is System.Net.Sockets.SocketException or TimeoutException or System.Data.Common.DbException
        ||(ex.InnerException is not null && IsTransientConnectionError(ex.InnerException));

    /// <summary>Readiness: database reachable and schema up to date (admin.md 6).</summary>
    public static async Task<bool> IsReadyAsync(RepoVouchDbContext db, RepoVouchSettings settings, CancellationToken ct)
    {
        try
        {
            if (!await db.Database.CanConnectAsync(ct)) return false;
            if (settings.DbProvider == DatabaseProvider.Postgres)
                return !(await db.Database.GetPendingMigrationsAsync(ct)).Any();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

public static class ReviewAvailability
{
    /// <summary>Whether new checks can run: the default model's reviewer is configured (LLM key) and the worker is enabled (<c>review.available</c>).</summary>
    public static bool ChecksAvailable(RepoVouchSettings settings, IReviewerRegistry reviewers) =>
        settings.WorkerConcurrency > 0 && reviewers.Default.Reviewer.IsConfigured;
}
