using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using RepoVouch.Core.Domain;

namespace RepoVouch.Infrastructure.Configuration;

public enum DatabaseProvider { Postgres, Sqlite }

/// <summary>
/// Operator configuration (admin.md section 5), read from <c>REPOVOUCH_*</c> environment variables / configuration keys.
/// Invalid values throw at startup.
/// </summary>
public sealed partial class RepoVouchSettings
{
    // 5.1 Core
    public string DbConnection { get; init; } = string.Empty;
    public DatabaseProvider DbProvider { get; init; } = DatabaseProvider.Postgres;
    public string InstanceName { get; init; } = "RepoVouch";
    public string? InstanceDescription { get; init; }
    public string? OperatorContact { get; init; }
    public string? WebBaseUrl { get; init; }
    public IReadOnlyList<string> CorsAllowedOrigins { get; init; } = [];
    public bool CorsAllowAny => CorsAllowedOrigins.Contains("*");
    public IReadOnlyList<string> TrustedProxies { get; init; } = [];
    public string? BootstrapAdminToken { get; init; }

    // 5.2 Access and limits
    public bool AnonymousRead { get; init; } = true;
    public AnonymousSubmissionMode AnonymousSubmission { get; init; } = AnonymousSubmissionMode.ProofOfWork;
    public int PowDifficulty { get; init; } = 18;
    public int AnonymousReadsPerMinute { get; init; } = 60;
    public int AnonymousChecksPerDay { get; init; } = 3;
    public int AnonymousChecksPerDayGlobal { get; init; } = 50;
    public int TokenDefaultReadsPerMinute { get; init; } = 120;
    public int TokenDefaultChecksPerDay { get; init; } = 50;
    public int MaxQueueLength { get; init; } = 500;
    public int MaxPageSize { get; init; } = 100;

    // 5.3 Worker and review
    public int WorkerConcurrency { get; init; } = 2;
    public int CheckTimeoutSeconds { get; init; } = 900;
    public int MaxRepositorySizeMb { get; init; } = 500;
    public long RefFreshnessSeconds { get; init; } = 86400;
    public string? GitHubToken { get; init; }
    /// <summary>ANTHROPIC_API_KEY. Never logged or published.</summary>
    public string? AnthropicApiKey { get; init; }
    public string LlmModel { get; init; } = "claude-opus-5-5";
    public string LlmEffort { get; init; } = "high";
    public long LlmInputBudgetTokens { get; init; } = 750_000;
    /// <summary>REPOVOUCH_LLM_MODELS_FILE, or null when the implicit model of the variables above is used.</summary>
    public string? LlmModelsFile { get; init; }

    /// <summary>
    /// The review models (admin.md 5.3, 5.4): from the models file, or one implicit Anthropic model defined by ANTHROPIC_API_KEY and
    /// REPOVOUCH_LLM_*. Exactly one is the default.
    /// </summary>
    public IReadOnlyList<LlmModelConfig> LlmModels
    {
        get => _llmModels ??= [ImplicitModel()];
        init => _llmModels = value;
    }

    private IReadOnlyList<LlmModelConfig>? _llmModels;

    public LlmModelConfig DefaultModel => LlmModels.Single(m => m.IsDefault);

    private LlmModelConfig ImplicitModel() => new()
    {
        Id = Configuration.LlmModelsFile.DeriveId(LlmModel),
        Provider = ModelProviders.Anthropic,
        Model = LlmModel,
        ApiKeyEnv = "ANTHROPIC_API_KEY",
        ApiKey = AnthropicApiKey,
        Effort = LlmEffort,
        InputBudgetTokens = LlmInputBudgetTokens,
        IsDefault = true,
    };

    // Extensions beyond admin.md (documented in README): endpoints for forks/tests and worker tuning.
    public string GitHubApiBaseUrl { get; init; } = "https://api.github.com";
    public int WorkerPollIntervalMs { get; init; } = 2000;
    public int MaxSnapshotFiles { get; init; } = 200_000;

    public IReadOnlyList<SupportedHost> SupportedHosts { get; } = [SupportedHost.GitHub];
    public string DefaultHost => "github.com";

    public long MaxRepositorySizeBytes => MaxRepositorySizeMb * 1024L * 1024L;

    [GeneratedRegex(@"^rvk_[A-Za-z0-9_-]{43}$")]
    private static partial Regex TokenSecretFormat();

    public static bool IsValidTokenSecret(string? s) => s is not null && TokenSecretFormat().IsMatch(s);

    public static RepoVouchSettings Load(IConfiguration c)
    {
        string? Str(string key)
        {
            var v = c[key];
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }

        int Int(string key, int def, int min, int max)
        {
            var v = Str(key);
            if (v is null) return def;
            if (!int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < min || n > max)
                throw new InvalidOperationException($"{key} must be an integer between {min} and {max}.");
            return n;
        }

        long Long(string key, long def, long min)
        {
            var v = Str(key);
            if (v is null) return def;
            if (!long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < min)
                throw new InvalidOperationException($"{key} must be an integer >= {min}.");
            return n;
        }

        bool Bool(string key, bool def)
        {
            var v = Str(key);
            if (v is null) return def;
            return v.ToLowerInvariant() switch
            {
                "true" or "1" or "yes" => true,
                "false" or "0" or "no" => false,
                _ => throw new InvalidOperationException($"{key} must be true or false."),
            };
        }

        static List<string> List(string? v) =>
            v is null ? [] : v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        var connection = Str("REPOVOUCH_DB_CONNECTION") ?? string.Empty;
        var providerText = Str("REPOVOUCH_DB_PROVIDER")?.ToLowerInvariant();
        var provider = providerText switch
        {
            null => LooksLikeSqlite(connection) ? DatabaseProvider.Sqlite : DatabaseProvider.Postgres,
            "postgres" or "postgresql" or "npgsql" => DatabaseProvider.Postgres,
            "sqlite" => DatabaseProvider.Sqlite,
            _ => throw new InvalidOperationException("REPOVOUCH_DB_PROVIDER must be postgres or sqlite."),
        };

        var submission = Str("REPOVOUCH_ANONYMOUS_SUBMISSION")?.ToLowerInvariant() switch
        {
            "open" => AnonymousSubmissionMode.Open,
            null or "proof_of_work" => AnonymousSubmissionMode.ProofOfWork,
            "disabled" => AnonymousSubmissionMode.Disabled,
            _ => throw new InvalidOperationException("REPOVOUCH_ANONYMOUS_SUBMISSION must be open, proof_of_work or disabled."),
        };

        var bootstrap = Str("REPOVOUCH_BOOTSTRAP_ADMIN_TOKEN");
        if (bootstrap is not null && !IsValidTokenSecret(bootstrap))
            throw new InvalidOperationException("REPOVOUCH_BOOTSTRAP_ADMIN_TOKEN is malformed: expected rvk_ followed by 43 base64url characters.");

        var effort = Str("REPOVOUCH_LLM_EFFORT")?.ToLowerInvariant() ?? "high";
        if (effort is not ("low" or "medium" or "high" or "xhigh" or "max"))
            throw new InvalidOperationException("REPOVOUCH_LLM_EFFORT must be low, medium, high, xhigh or max.");

        var contact = Str("REPOVOUCH_OPERATOR_CONTACT");
        if (contact is not null && !contact.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) &&
            !contact.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("REPOVOUCH_OPERATOR_CONTACT must be a mailto: or https: URL.");

        var budget = Long("REPOVOUCH_LLM_INPUT_BUDGET_TOKENS", 750_000, 1_000);
        var modelsFile = Str("REPOVOUCH_LLM_MODELS_FILE");
        var models = modelsFile is null ? null : Configuration.LlmModelsFile.Load(modelsFile, Str, budget);

        return new RepoVouchSettings
        {
            DbConnection = connection,
            DbProvider = provider,
            InstanceName = Str("REPOVOUCH_INSTANCE_NAME") ?? "RepoVouch",
            InstanceDescription = Str("REPOVOUCH_INSTANCE_DESCRIPTION"),
            OperatorContact = contact,
            WebBaseUrl = Str("REPOVOUCH_WEB_BASE_URL")?.TrimEnd('/'),
            CorsAllowedOrigins = List(Str("REPOVOUCH_CORS_ALLOWED_ORIGINS")).Select(o => o == "*" ? o : o.TrimEnd('/')).ToList(),
            TrustedProxies = List(Str("REPOVOUCH_TRUSTED_PROXIES")),
            BootstrapAdminToken = bootstrap,
            AnonymousRead = Bool("REPOVOUCH_ANONYMOUS_READ", true),
            AnonymousSubmission = submission,
            PowDifficulty = Int("REPOVOUCH_POW_DIFFICULTY", 18, 1, 32),
            AnonymousReadsPerMinute = Int("REPOVOUCH_ANONYMOUS_READS_PER_MINUTE", 60, 0, 1_000_000),
            AnonymousChecksPerDay = Int("REPOVOUCH_ANONYMOUS_CHECKS_PER_DAY", 3, 0, 1_000_000),
            AnonymousChecksPerDayGlobal = Int("REPOVOUCH_ANONYMOUS_CHECKS_PER_DAY_GLOBAL", 50, 0, 100_000_000),
            TokenDefaultReadsPerMinute = Int("REPOVOUCH_TOKEN_DEFAULT_READS_PER_MINUTE", 120, 1, 100_000),
            TokenDefaultChecksPerDay = Int("REPOVOUCH_TOKEN_DEFAULT_CHECKS_PER_DAY", 50, 0, 100_000),
            MaxQueueLength = Int("REPOVOUCH_MAX_QUEUE_LENGTH", 500, 0, 10_000_000),
            MaxPageSize = Int("REPOVOUCH_MAX_PAGE_SIZE", 100, 1, 10_000),
            WorkerConcurrency = Int("REPOVOUCH_WORKER_CONCURRENCY", 2, 0, 256),
            CheckTimeoutSeconds = Int("REPOVOUCH_CHECK_TIMEOUT_SECONDS", 900, 1, 86_400),
            MaxRepositorySizeMb = Int("REPOVOUCH_MAX_REPOSITORY_SIZE_MB", 500, 1, 100_000),
            RefFreshnessSeconds = Long("REPOVOUCH_REF_FRESHNESS_SECONDS", 86400, 0),
            GitHubToken = Str("REPOVOUCH_GITHUB_TOKEN") ?? Str("GITHUB_TOKEN"),
            GitHubApiBaseUrl = (Str("REPOVOUCH_GITHUB_API_URL") ?? "https://api.github.com").TrimEnd('/'),
            AnthropicApiKey = Str("ANTHROPIC_API_KEY"),
            LlmModel = Str("REPOVOUCH_LLM_MODEL") ?? "claude-opus-5-5",
            LlmEffort = effort,
            LlmInputBudgetTokens = budget,
            LlmModelsFile = modelsFile,
            LlmModels = models!,
            WorkerPollIntervalMs = Int("REPOVOUCH_WORKER_POLL_INTERVAL_MS", 2000, 10, 600_000),
        };
    }

    private static bool LooksLikeSqlite(string connection)
    {
        var c = connection.Trim();
        return c.StartsWith("Data Source=", StringComparison.OrdinalIgnoreCase) && !c.Contains("Host=", StringComparison.OrdinalIgnoreCase)
               || c.StartsWith("Filename=", StringComparison.OrdinalIgnoreCase)
               || c.EndsWith(".db", StringComparison.OrdinalIgnoreCase) || c.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase);
    }
}
