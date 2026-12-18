namespace RepoVouch.Core.Domain;

// Enum members serialize as lowercase snake_case (see RepoVouchJson). Closed enums per SM 1.1.

public enum Verdict { Safe, Scary, Unsafe }

/// <summary>Level of a reason (SM 5.1), ordered from less to more serious.</summary>
public enum ReasonLevel { Scary, Unsafe }

public enum RefType { DefaultBranch, Branch, Tag, Commit }

public enum CheckStatus { Queued, Running, Completed, Failed }

public enum Disposition { Created, Joined, AlreadyCurrent }

public enum Coverage { Full, Partial }

public enum LookupMatch { Confirmed, RefUnconfirmed, RepositoryUnchecked }

public enum AnonymousSubmissionMode { Open, ProofOfWork, Disabled }

public enum RequesterKind { Token, Anonymous }

/// <summary>Status of one model's review of a commit (SM 7.6).</summary>
public enum ModelReviewStatus { Completed, Failed }

/// <summary>Open enum values of the model <c>provider</c> (SM 6.6, 7.7).</summary>
public static class ModelProviders
{
    public const string Anthropic = "anthropic";
    public const string OpenAiCompatible = "openai_compatible";
}

/// <summary>Open enum values of <c>LookupResult.reason</c> (SM 9.2).</summary>
public static class LookupReasons
{
    public const string CommitNotChecked = "commit_not_checked";
    public const string RefNotSeen = "ref_not_seen";
    public const string RefStale = "ref_stale";
    public const string RepositoryNotChecked = "repository_not_checked";
}

/// <summary>Open enum values of <c>Failure.code</c> (SM 8.4).</summary>
public static class FailureCodes
{
    public const string RepositoryNotFound = "repository_not_found";
    public const string RefNotFound = "ref_not_found";
    public const string RepositoryEmpty = "repository_empty";
    public const string RepositoryTooLarge = "repository_too_large";
    public const string ReviewDeclined = "review_declined";
    public const string ReviewInvalid = "review_invalid";
    public const string Timeout = "timeout";
    public const string UpstreamUnavailable = "upstream_unavailable";
    public const string Cancelled = "cancelled";
    public const string InternalError = "internal_error";

    public static bool IsRetryable(string code) => code is ReviewInvalid or Timeout or UpstreamUnavailable or Cancelled or InternalError;
}

public static class TokenScopes
{
    public const string Read = "read";
    public const string Request = "request";
    public const string Admin = "admin";

    /// <summary>Known scopes in canonical order.</summary>
    public static readonly string[] All = [Read, Request, Admin];
}
