using System.Collections.Concurrent;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RepoVouch.Core.Contracts;
using RepoVouch.Core.Domain;
using RepoVouch.Core.Hosts;
using RepoVouch.Core.Review;
using RepoVouch.Infrastructure.Configuration;
using RepoVouch.Infrastructure.Data;
using RepoVouch.Infrastructure.Services;
using RepoVouch.Infrastructure.Worker;

namespace RepoVouch.Api.Tests;

/// <summary>
/// Test host: SQLite in a temp file, fake clock, fake GitHub and LLM reviewer (no external HTTP), worker loop not started
/// (tests drive <see cref="CheckProcessor"/> explicitly).
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public const string TestIpHeader = "X-Test-Client-IP";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), "repovouch-tests", $"api-{Guid.NewGuid():N}.db");

    public Dictionary<string, string?> Settings { get; }
    public FakeClock Clock { get; } = new();
    public FakeSourceHost Host { get; } = new();
    /// <summary>The fake reviewer of the default model.</summary>
    public FakeReviewer Reviewer { get; } = new();
    /// <summary>Fake reviewers by model ID; the default model's is <see cref="Reviewer"/>.</summary>
    public ConcurrentDictionary<string, FakeReviewer> Reviewers { get; } = new();

    /// <summary>The fake reviewer of a configured model (created on first use).</summary>
    public FakeReviewer ReviewerFor(string modelId) => Reviewers.GetOrAdd(modelId, _ => new FakeReviewer { Model = modelId });

    public ApiFactory(Dictionary<string, string?>? overrides = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);
        Settings = new Dictionary<string, string?>
        {
            ["REPOVOUCH_DB_CONNECTION"] = $"Data Source={_dbPath}",
            ["REPOVOUCH_WORKER_CONCURRENCY"] = "1",
            ["REPOVOUCH_ANONYMOUS_SUBMISSION"] = "open",
            ["REPOVOUCH_ANONYMOUS_READS_PER_MINUTE"] = "1000",
            ["REPOVOUCH_ANONYMOUS_CHECKS_PER_DAY"] = "1000",
            ["REPOVOUCH_ANONYMOUS_CHECKS_PER_DAY_GLOBAL"] = "100000",
            ["REPOVOUCH_INSTANCE_NAME"] = "RepoVouch test",
            ["REPOVOUCH_WEB_BASE_URL"] = "https://repovouch.example.org/",
        };
        if (overrides is not null)
            foreach (var (k, v) in overrides) Settings[k] = v;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureTestServices(services =>
        {
            var settings = RepoVouchSettings.Load(new ConfigurationBuilder().AddInMemoryCollection(Settings).Build());
            services.RemoveAll<RepoVouchSettings>();
            services.AddSingleton(settings);
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
            services.RemoveAll<ISourceHostClient>();
            services.AddSingleton<ISourceHostClient>(Host);
            Reviewers[settings.DefaultModel.Id] = Reviewer;
            services.RemoveAll<IReviewerRegistry>();
            services.AddSingleton<IReviewerRegistry>(new ReviewerRegistry(settings.LlmModels.Select(m =>
            {
                var fake = ReviewerFor(m.Id);
                fake.Model = m.Model; // answers as the configured model unless a test scripts otherwise
                return new ReviewModel(m.Id, m.Provider, m.Model, m.IsDefault, m.InputBudgetTokens, fake);
            })));
            // The worker counts as enabled, but tests drive CheckProcessor themselves.
            services.Remove(services.Single(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) && d.ImplementationType == typeof(CheckWorker)));
            services.AddSingleton<IStartupFilter, TestClientIpStartupFilter>();
        });
    }

    public HttpClient Client(string? token = null, string ip = "198.51.100.10")
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(TestIpHeader, ip);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        using var scope = Services.CreateScope();
        return await action(scope.ServiceProvider);
    }

    public Task<string> CreateTokenAsync(string[]? scopes = null, int? readsPerMinute = null, int? checksPerDay = null, string name = "test") =>
        WithScopeAsync(async sp =>
        {
            var created = await sp.GetRequiredService<TokenService>().CreateAsync(new CreateTokenInput
            {
                Name = name,
                Scopes = scopes?.ToList(),
                Limits = new TokenLimitsInput { ReadsPerMinute = readsPerMinute, ChecksPerDay = checksPerDay },
            }, CancellationToken.None);
            return created.Secret;
        });

    /// <summary>Runs the worker until the queue has nothing eligible.</summary>
    public async Task<int> DrainQueueAsync()
    {
        var processed = 0;
        while (await WithScopeAsync(sp => sp.GetRequiredService<CheckProcessor>().ProcessNextAsync(CancellationToken.None)))
            processed++;
        return processed;
    }

    /// <summary>Stores a report (and optionally a pointer) directly.</summary>
    public Task<(string RepositoryId, string ReportId)> SeedReportAsync(string owner, string name, string sha,
        Verdict verdict = Verdict.Scary, DateTime? completedAt = null, string? branch = null, DateTime? observedAt = null,
        string? defaultBranch = "main", string? engineVersion = null, string? tag = null, string model = "claude-opus-5-5",
        IReadOnlyList<(string ModelId, Verdict? Verdict)>? reviewers = null) =>
        WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<RepoVouchDbContext>();
            var now = Clock.GetUtcNow().UtcDateTime;
            var repo = db.Repositories.SingleOrDefault(r => r.OwnerKey == owner.ToLower() && r.NameKey == name.ToLower());
            if (repo is null)
            {
                repo = new RepositoryRecord { Id = Ids.NewRepositoryId(), CreatedAt = now, DefaultBranch = defaultBranch };
                repo.SetIdentity("github.com", owner, name);
                db.Repositories.Add(repo);
            }
            foreach (var old in db.Reports.Where(r => r.RepositoryId == repo.Id && r.CommitSha == sha)) old.IsLatest = false;
            var reasons = verdict == Verdict.Safe
                ? new List<ReasonDto>()
                :
                [
                    new()
                    {
                        Level = verdict == Verdict.Unsafe ? ReasonLevel.Unsafe : ReasonLevel.Scary, Category = "remote_code_execution",
                        Title = "Installing the package downloads and runs a prebuilt binary", Explanation = "The postinstall script runs it.",
                        Locations =
                        [
                            new()
                            {
                                Path = "scripts/install.js", StartLine = 12, EndLine = 38,
                                Url = $"https://github.com/{owner}/{name}/blob/{sha}/scripts/install.js#L12-L38",
                            },
                        ],
                    },
                ];
            var completed = completedAt ?? now;
            // One model review per reviewer (default: one completed review by the model with the report's verdict); null verdict = failed.
            // The default member is the default model ID answered by `model` (which can be a fallback model).
            var members = (reviewers ?? [("claude-opus-5-5", verdict)]).Select(m => new ModelReviewRecord
            {
                Id = Ids.NewReviewId(new DateTimeOffset(completed)), RepositoryId = repo.Id, CommitSha = sha, ModelId = m.ModelId,
                Provider = ModelProviders.Anthropic, Model = reviewers is null ? model : m.ModelId,
                Status = m.Verdict is null ? ModelReviewStatus.Failed : ModelReviewStatus.Completed,
                Verdict = m.Verdict, Summary = m.Verdict is null ? null : "A JSON parsing library.",
                Coverage = m.Verdict is null ? null : Coverage.Full, FilesReviewed = 10, FilesSkipped = 1,
                ReasonsJson = JsonSerializer.Serialize(m.Verdict is null or Verdict.Safe ? [] : ReasonsFor(m.Verdict.Value, owner, name, sha), RepoVouchJson.Options),
                FailureCode = m.Verdict is null ? FailureCodes.ReviewInvalid : null,
                FailureMessage = m.Verdict is null ? "The reviewer's answer was unusable twice." : null,
                EngineVersion = engineVersion ?? ReviewPrompt.EngineVersion, StartedAt = completed.AddSeconds(-30), FinishedAt = completed,
            }).ToList();
            db.ModelReviews.AddRange(members);
            var report = new ReportRecord
            {
                Id = Ids.NewReportId(new DateTimeOffset(completed)), RepositoryId = repo.Id, CommitSha = sha, CommitDate = completed.AddDays(-1),
                Verdict = verdict, Summary = "A JSON parsing library.", Coverage = Coverage.Full, FilesReviewed = 10, FilesSkipped = 1,
                Model = model, EngineVersion = engineVersion ?? ReviewPrompt.EngineVersion, IsLatest = true, StartedAt = completed.AddSeconds(-30),
                CompletedAt = completed,
                ReasonsJson = JsonSerializer.Serialize(reasons, RepoVouchJson.Options),
                SkippedJson = JsonSerializer.Serialize(new[] { new SkippedPathDto { Path = "docs/logo.png", Reason = "binary", Files = 1 } },
                    RepoVouchJson.Options),
                ReviewIdsJson = JsonSerializer.Serialize(members.Select(m => m.Id), RepoVouchJson.Options),
            };
            db.Reports.Add(report);
            if (branch is not null) Upsert(db, repo.Id, RefType.Branch, branch, sha, observedAt ?? now);
            if (tag is not null) Upsert(db, repo.Id, RefType.Tag, tag, sha, observedAt ?? now);
            await db.SaveChangesAsync();
            return (repo.Id, report.Id);
        });

    private static List<ReasonDto> ReasonsFor(Verdict verdict, string owner, string name, string sha) =>
    [
        new()
        {
            Level = verdict == Verdict.Unsafe ? ReasonLevel.Unsafe : ReasonLevel.Scary, Category = "remote_code_execution",
            Title = "Installing the package downloads and runs a prebuilt binary", Explanation = "The postinstall script runs it.",
            Locations = [new() { Path = "scripts/install.js", StartLine = 12, EndLine = 38, Url = $"https://github.com/{owner}/{name}/blob/{sha}/scripts/install.js#L12-L38" }],
        },
    ];

    private static void Upsert(RepoVouchDbContext db, string repoId, RefType type, string name, string sha, DateTime observedAt)
    {
        var p = db.RefPointers.SingleOrDefault(x => x.RepositoryId == repoId && x.Type == type && x.Name == name);
        if (p is null) db.RefPointers.Add(new RefPointerRecord { RepositoryId = repoId, Type = type, Name = name, CommitSha = sha, ObservedAt = observedAt });
        else
        {
            p.CommitSha = sha;
            p.ObservedAt = observedAt;
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        SqliteConnection.ClearAllPools();
        try
        {
            File.Delete(_dbPath);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Lets tests choose the client address (the per-IP rate limit key).</summary>
internal sealed class TestClientIpStartupFilter : IStartupFilter
{
    public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
    {
        app.Use((ctx, nextMw) =>
        {
            if (ctx.Request.Headers.TryGetValue(ApiFactory.TestIpHeader, out var ip) && IPAddress.TryParse(ip.ToString(), out var addr))
                ctx.Connection.RemoteIpAddress = addr;
            return nextMw(ctx);
        });
        next(app);
    };
}

public sealed class FakeClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public DateTime UtcNow => _now.UtcDateTime;
    public void Advance(TimeSpan by) => _now = _now.Add(by);
}

/// <summary>Fake LLM reviewer: answers "safe" unless a test scripts something else. Never calls a real API.</summary>
public sealed class FakeReviewer : IRepositoryReviewer
{
    public const string SafeJson = """{"verdict":"safe","summary":"A small example repository. Nothing concerning was found.","reasons":[]}""";

    public bool Configured { get; set; } = true;
    public bool IsConfigured => Configured;
    public string Model { get; set; } = "claude-opus-5-5";
    public Func<ReviewRequest, ReviewerAnswer>? Answer { get; set; }
    public ConcurrentQueue<ReviewRequest> Requests { get; } = new();

    public Task<ReviewerAnswer> ReviewAsync(ReviewRequest request, CancellationToken cancellationToken)
    {
        Requests.Enqueue(request);
        return Task.FromResult(Answer?.Invoke(request) ?? new ReviewerAnswer(ReviewerAnswerKind.Answered, Model, SafeJson));
    }
}

/// <summary>In-memory GitHub: repositories, branches, tags and tarballs.</summary>
public sealed class FakeSourceHost : ISourceHostClient
{
    public sealed class Repo
    {
        public required HostRepository Meta { get; set; }
        public Dictionary<string, string> Branches { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Tags { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, byte[]> Snapshots { get; } = new(StringComparer.Ordinal);
    }

    private readonly ConcurrentDictionary<string, Repo> _repos = new(StringComparer.OrdinalIgnoreCase);
    public int TransientFailuresRemaining { get; set; }
    public int Downloads { get; private set; }

    public string Kind => "github";

    public Repo AddRepository(string owner, string name, string defaultBranch = "main", string? canonicalOwner = null,
        string? canonicalName = null)
    {
        var repo = new Repo
        {
            Meta = new HostRepository
            {
                Owner = canonicalOwner ?? owner, Name = canonicalName ?? name, DefaultBranch = defaultBranch,
            },
        };
        _repos[$"{owner}/{name}"] = repo;
        return repo;
    }

    /// <summary>Adds a commit whose snapshot contains the given files and points the branch/tag at it.</summary>
    public string AddCommit(Repo repo, Dictionary<string, string> files, string? branch = null, string? tag = null, string? sha = null)
    {
        sha ??= Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString()))).ToLowerInvariant();
        repo.Snapshots[sha] = BuildTarball($"{repo.Meta.Owner}-{repo.Meta.Name}-{sha[..7]}", files);
        if (branch is not null) repo.Branches[branch] = sha;
        if (tag is not null) repo.Tags[tag] = sha;
        return sha;
    }

    public static byte[] BuildTarball(string prefix, Dictionary<string, string> files)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, prefix + "/"));
            foreach (var (path, content) in files)
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"{prefix}/{path}") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) });
        }
        return ms.ToArray();
    }

    private Repo Get(string owner, string name)
    {
        if (TransientFailuresRemaining > 0)
        {
            TransientFailuresRemaining--;
            throw new SourceHostException(SourceHostErrorKind.Unavailable, "GitHub answered with HTTP 502.");
        }
        return _repos.TryGetValue($"{owner}/{name}", out var r)
            ? r
            : _repos.Values.FirstOrDefault(x => string.Equals(x.Meta.Owner, owner, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Meta.Name, name, StringComparison.OrdinalIgnoreCase))
              ?? throw new SourceHostException(SourceHostErrorKind.RepositoryNotFound, $"The repository {owner}/{name} does not exist on GitHub or is not publicly readable.");
    }

    public Task<HostRepository> GetRepositoryAsync(string owner, string name, CancellationToken ct) => Task.FromResult(Get(owner, name).Meta);

    public Task<string> ResolveBranchAsync(string owner, string name, string branch, CancellationToken ct) =>
        Get(owner, name).Branches.TryGetValue(branch, out var sha)
            ? Task.FromResult(sha)
            : throw new SourceHostException(SourceHostErrorKind.RefNotFound, $"No branch named '{branch}'.");

    public Task<string> ResolveTagAsync(string owner, string name, string tag, CancellationToken ct) =>
        Get(owner, name).Tags.TryGetValue(tag, out var sha)
            ? Task.FromResult(sha)
            : throw new SourceHostException(SourceHostErrorKind.RefNotFound, $"No tag named '{tag}'.");

    public Task<HostCommit> GetCommitAsync(string owner, string name, string sha, CancellationToken ct) =>
        Get(owner, name).Snapshots.ContainsKey(sha)
            ? Task.FromResult(new HostCommit(sha, new DateTime(2026, 12, 10, 17, 2, 11, DateTimeKind.Utc)))
            : throw new SourceHostException(SourceHostErrorKind.RefNotFound, $"The commit {sha} does not exist.");

    public async Task DownloadSnapshotAsync(string owner, string name, string sha, Stream destination, long maxBytes, CancellationToken ct)
    {
        Downloads++;
        var data = Get(owner, name).Snapshots[sha];
        if (data.Length > maxBytes) throw new SourceHostException(SourceHostErrorKind.TooLarge, "too large");
        await destination.WriteAsync(data, ct);
    }
}

public static class Http
{
    public static async Task<JsonNode> JsonAsync(this HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonNode.Parse(text) ?? throw new InvalidOperationException("empty body");
    }

    public static StringContent Body(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    public static string Header(this HttpResponseMessage r, string name) =>
        r.Headers.TryGetValues(name, out var v) ? string.Join(",", v)
        : r.Content.Headers.TryGetValues(name, out var c) ? string.Join(",", c) : "";

    public static async Task AssertProblemAsync(HttpResponseMessage r, int status, string code)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(status == (int)r.StatusCode, $"Expected {status}, got {(int)r.StatusCode}: {body}");
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
        var json = JsonNode.Parse(body)!;
        Assert.Equal(code, (string?)json["code"]);
        Assert.Equal($"urn:repovouch:problem:{code}", (string?)json["type"]);
        Assert.Equal(status, (int?)json["status"]);
        Assert.Equal(r.Header("X-Request-Id"), (string?)json["traceId"]);
        Assert.NotNull(json["title"]);
        Assert.NotNull(json["detail"]);
        Assert.NotNull(json["instance"]);
        Assert.True(json.AsObject().ContainsKey("errors"));
    }

    public const string Sha1 = "3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b";
    public const string Sha2 = "9b8e7d6c5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c";
}
