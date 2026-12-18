using RepoVouch.Core.Domain;

namespace RepoVouch.Core.Hosts;

/// <summary>Repository information from the host API.</summary>
public sealed record HostRepository
{
    /// <summary>Canonical owner (host casing, after renames/transfers).</summary>
    public required string Owner { get; init; }
    /// <summary>Canonical name.</summary>
    public required string Name { get; init; }
    public string? DefaultBranch { get; init; }
}

public sealed record HostCommit(string Sha, DateTime? CommitDate);

public enum SourceHostErrorKind
{
    RepositoryNotFound,
    RefNotFound,
    RepositoryEmpty,
    TooLarge,
    /// <summary>Transient: network error, 5xx or host rate limit.</summary>
    Unavailable,
}

public sealed class SourceHostException(SourceHostErrorKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public SourceHostErrorKind Kind { get; } = kind;

    public string FailureCode => Kind switch
    {
        SourceHostErrorKind.RepositoryNotFound => FailureCodes.RepositoryNotFound,
        SourceHostErrorKind.RefNotFound => FailureCodes.RefNotFound,
        SourceHostErrorKind.RepositoryEmpty => FailureCodes.RepositoryEmpty,
        SourceHostErrorKind.TooLarge => FailureCodes.RepositoryTooLarge,
        _ => FailureCodes.UpstreamUnavailable,
    };

    public bool Transient => Kind == SourceHostErrorKind.Unavailable;
}

/// <summary>
/// Adapter for one host kind (v1: GitHub). Only the worker uses it; lookups never contact the host.
/// Methods throw <see cref="SourceHostException"/> for expected failures.
/// </summary>
public interface ISourceHostClient
{
    string Kind { get; }

    Task<HostRepository> GetRepositoryAsync(string owner, string name, CancellationToken cancellationToken);

    /// <summary>Resolves refs/heads/{branch} to a commit SHA, or throws RefNotFound.</summary>
    Task<string> ResolveBranchAsync(string owner, string name, string branch, CancellationToken cancellationToken);

    /// <summary>Resolves refs/tags/{tag}, peeling annotated tags, or throws RefNotFound.</summary>
    Task<string> ResolveTagAsync(string owner, string name, string tag, CancellationToken cancellationToken);

    /// <summary>Verifies that the host serves the commit for this repository; throws RefNotFound otherwise.</summary>
    Task<HostCommit> GetCommitAsync(string owner, string name, string sha, CancellationToken cancellationToken);

    /// <summary>Streams the gzip tarball of exactly this commit into <paramref name="destination"/>; throws TooLarge beyond <paramref name="maxBytes"/>.</summary>
    Task DownloadSnapshotAsync(string owner, string name, string sha, Stream destination, long maxBytes, CancellationToken cancellationToken);
}

/// <summary>Browser links into a repository, built from the host kind (SM 5.1).</summary>
public static class HostLinks
{
    /// <summary>File and line range at a commit, or null when the host kind has no such URL.</summary>
    public static string? FileUrl(string kind, string host, string owner, string name, string commitSha, string path, int? startLine, int? endLine)
    {
        if (kind != "github") return null;
        var encoded = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
        var url = $"https://{host}/{owner}/{name}/blob/{commitSha}/{encoded}";
        return startLine is { } s ? $"{url}#L{s}-L{endLine ?? s}" : url;
    }
}
