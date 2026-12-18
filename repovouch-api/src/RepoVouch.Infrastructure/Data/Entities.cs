using RepoVouch.Core.Domain;

namespace RepoVouch.Infrastructure.Data;

// Database schema is private to repovouch-api (README "Deployment sketch" notes); it is not part of any contract.
// All DateTime values are UTC.

public class RepositoryRecord
{
    public string Id { get; set; } = null!;
    public string Host { get; set; } = null!;
    public string Owner { get; set; } = null!;
    public string Name { get; set; } = null!;
    /// <summary>Lowercase host/owner/name for case-insensitive identity (SM 2.1).</summary>
    public string HostKey { get; set; } = null!;
    public string OwnerKey { get; set; } = null!;
    public string NameKey { get; set; } = null!;
    public string? DefaultBranch { get; set; }
    public DateTime CreatedAt { get; set; }

    public RepositoryIdentity Identity => new(Host, Owner, Name);

    public void SetIdentity(string host, string owner, string name)
    {
        Host = host;
        Owner = owner;
        Name = name;
        HostKey = host.ToLowerInvariant();
        OwnerKey = owner.ToLowerInvariant();
        NameKey = name.ToLowerInvariant();
    }
}

/// <summary>Observation "branch/tag pointed at commit at time" (SM 3.4).</summary>
public class RefPointerRecord
{
    public long Id { get; set; }
    public string RepositoryId { get; set; } = null!;
    /// <summary>Branch or Tag only.</summary>
    public RefType Type { get; set; }
    public string Name { get; set; } = null!;
    public string CommitSha { get; set; } = null!;
    public DateTime ObservedAt { get; set; }
}

public class ReportRecord
{
    public string Id { get; set; } = null!;
    public string RepositoryId { get; set; } = null!;
    public string CommitSha { get; set; } = null!;
    public DateTime? CommitDate { get; set; }
    public Verdict Verdict { get; set; }
    public string Summary { get; set; } = null!;
    public Coverage Coverage { get; set; }
    public int FilesReviewed { get; set; }
    public int FilesSkipped { get; set; }
    /// <summary>The model that wrote the representative review (SM 6.8); it can be a fallback model.</summary>
    public string Model { get; set; } = null!;
    public string EngineVersion { get; set; } = null!;
    /// <summary>Whether this is the latest report of its commit (SM 7.2). Maintained by the worker.</summary>
    public bool IsLatest { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime CompletedAt { get; set; }
    /// <summary>JSON array of Reason (SM 5.1), already tidied and ordered.</summary>
    public string ReasonsJson { get; set; } = "[]";
    /// <summary>JSON array of SkippedPath (SM 7.5), at most 100 entries.</summary>
    public string SkippedJson { get; set; } = "[]";
    /// <summary>JSON array of the member model review IDs in member order (SM 6.8). Summary, reasons and coverage above are the representative's.</summary>
    public string ReviewIdsJson { get; set; } = "[]";
}

/// <summary>One model's review of one commit, completed or failed (SM 7.6). Immutable.</summary>
public class ModelReviewRecord
{
    public string Id { get; set; } = null!;
    public string RepositoryId { get; set; } = null!;
    public string CommitSha { get; set; } = null!;
    /// <summary>The check request that ran it (null for reviews migrated from single-model reports).</summary>
    public string? CheckRequestId { get; set; }
    /// <summary>Configured model ID that was asked.</summary>
    public string ModelId { get; set; } = null!;
    public string Provider { get; set; } = null!;
    /// <summary>The model that answered, as reported by the provider; null when no answer came.</summary>
    public string? Model { get; set; }
    public ModelReviewStatus Status { get; set; }
    public Verdict? Verdict { get; set; }
    public string? Summary { get; set; }
    public Coverage? Coverage { get; set; }
    public int FilesReviewed { get; set; }
    public int FilesSkipped { get; set; }
    public string ReasonsJson { get; set; } = "[]";
    public string SkippedJson { get; set; } = "[]";
    public string? FailureCode { get; set; }
    public string? FailureMessage { get; set; }
    public string EngineVersion { get; set; } = null!;
    public DateTime StartedAt { get; set; }
    public DateTime FinishedAt { get; set; }
}

public class CheckRequestRecord
{
    public string Id { get; set; } = null!;
    public CheckStatus Status { get; set; }
    public string RepositoryId { get; set; } = null!;
    public RefType RefType { get; set; }
    /// <summary>Comma-separated model IDs in request order (SM 8.2). Empty for requests from before multi-model support: the default model.</summary>
    public string Models { get; set; } = string.Empty;
    /// <summary>Ref key name part: empty for default_branch (SM 3.4).</summary>
    public string RefName { get; set; } = string.Empty;
    /// <summary>Untyped name auto-detected as branch without evidence (SM 3.3 step 5.4).</summary>
    public bool RefTentative { get; set; }
    public string? ResolvedCommitSha { get; set; }
    public string? ReportId { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureMessage { get; set; }
    public bool? FailureRetryable { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public int Attempts { get; set; }
    public bool Forced { get; set; }
    public RequesterKind RequesterKind { get; set; }
    public string? RequesterTokenId { get; set; }
    /// <summary>Earliest time the worker may (re)start the request after a transient error.</summary>
    public DateTime? NotBefore { get; set; }

    public List<string> ModelList(string defaultModelId) =>
        string.IsNullOrEmpty(Models) ? [defaultModelId] : Models.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
}

public class ApiTokenRecord
{
    public string Id { get; set; } = null!;
    public string Name { get; set; } = null!;
    /// <summary>First 12 characters of the secret.</summary>
    public string Prefix { get; set; } = null!;
    /// <summary>Lowercase hex SHA-256 of the secret. The secret itself is never stored.</summary>
    public string SecretHash { get; set; } = null!;
    /// <summary>Comma-separated scopes.</summary>
    public string Scopes { get; set; } = null!;
    public int ReadsPerMinute { get; set; }
    public int ChecksPerDay { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }

    public IReadOnlyList<string> ScopeList => Scopes.Split(',', StringSplitOptions.RemoveEmptyEntries);

    public bool HasScope(string scope) => ScopeList.Contains(TokenScopes.Admin) || ScopeList.Contains(scope);

    public bool IsValidAt(DateTime now) => RevokedAt is null && (ExpiresAt is null || ExpiresAt > now);
}
