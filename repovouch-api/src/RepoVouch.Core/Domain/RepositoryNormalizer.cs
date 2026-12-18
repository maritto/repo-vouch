using System.Text.RegularExpressions;

namespace RepoVouch.Core.Domain;

/// <summary>A host supported by this server (SM 2.2).</summary>
public sealed record SupportedHost(string Host, string Kind, string DisplayName)
{
    public static readonly SupportedHost GitHub = new("github.com", "github", "GitHub");
}

/// <summary>Normalized repository identity (SM 2.1). Casing is as supplied; keys are lowercase.</summary>
public sealed record RepositoryIdentity(string Host, string Owner, string Name)
{
    public string HostKey => Host.ToLowerInvariant();
    public string OwnerKey => Owner.ToLowerInvariant();
    public string NameKey => Name.ToLowerInvariant();
    public string Slug => $"{Host}/{Owner}/{Name}";
    public string Url => $"https://{Host}/{Owner}/{Name}";
}

/// <summary>Implements the repository normalization algorithm of SM 2.3. The API is the only component that normalizes.</summary>
public static partial class RepositoryNormalizer
{
    public const int MaxInputLength = 512;

    [GeneratedRegex(@"^git@([^:/\s]+):(.+)$")]
    private static partial Regex ScpLike();

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?$")]
    private static partial Regex GitHubOwner();

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex GitHubName();

    private static readonly string[] Schemes = ["https://", "http://", "git://", "ssh://"];

    public static RepositoryIdentity Normalize(string? input, IReadOnlyList<SupportedHost> supportedHosts, string defaultHost)
    {
        // 1. Trim, reject empty or too long.
        var s = input?.Trim() ?? string.Empty;
        if (s.Length == 0)
            throw Invalid("The repository is empty. Use host/owner/name, a repository URL or owner/name.");
        if (s.Length > MaxInputLength)
            throw Invalid($"The repository string is longer than {MaxInputLength} characters.");
        var original = s;

        // 2. scp-like git@host:path
        var scp = ScpLike().Match(s);
        if (scp.Success) s = scp.Groups[1].Value + "/" + scp.Groups[2].Value;

        // 3. Remove scheme, user part and www.
        foreach (var scheme in Schemes)
        {
            if (s.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                s = s[scheme.Length..];
                break;
            }
        }
        if (s.StartsWith("git@", StringComparison.OrdinalIgnoreCase)) s = s[4..];
        if (s.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) s = s[4..];

        // 4. Query/fragment, trailing slashes, one trailing .git
        var cut = s.IndexOfAny(['?', '#']);
        if (cut >= 0) s = s[..cut];
        s = s.TrimEnd('/');
        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) s = s[..^4];

        // 5. Segments
        var segments = s.Split('/');
        if (segments.Any(seg => seg.Length == 0))
            throw Invalid($"'{original}' is not a valid repository. Use host/owner/name, a repository URL or owner/name.");

        // 6. Host
        string host;
        string[] path;
        if (segments.Length == 1)
        {
            throw Invalid($"'{original}' is not a valid repository. Use host/owner/name, a repository URL or owner/name.");
        }
        else if (segments.Length == 2)
        {
            if (supportedHosts.Any(h => string.Equals(h.Host, segments[0], StringComparison.OrdinalIgnoreCase)))
                throw Invalid($"'{original}' names a host and an owner but no repository. Use host/owner/name.");
            host = defaultHost;
            path = segments;
        }
        else
        {
            host = segments[0].ToLowerInvariant();
            path = segments[1..];
        }

        // 7. Supported host
        var supported = supportedHosts.FirstOrDefault(h => h.Host == host);
        if (supported is null)
        {
            var list = string.Join(", ", supportedHosts.Select(h => h.Host));
            throw new ProblemException(ProblemCodes.UnsupportedHost,
                $"The host '{host}' is not supported by this server. Supported hosts: {list}.");
        }

        // 8. Host kind rules
        switch (supported.Kind)
        {
            case "github":
                if (path.Length != 2)
                    throw Invalid($"'{original}' contains extra path segments. Pass the branch, tag or commit in 'ref'.");
                var owner = path[0];
                var name = path[1];
                if (!GitHubOwner().IsMatch(owner))
                    throw Invalid($"'{owner}' is not a valid GitHub owner name.");
                if (!GitHubName().IsMatch(name) || name is "." or "..")
                    throw Invalid($"'{name}' is not a valid GitHub repository name.");
                return new RepositoryIdentity(host, owner, name);
            default:
                throw new ProblemException(ProblemCodes.UnsupportedHost, $"The host '{host}' is not supported by this server.");
        }
    }

    private static ProblemException Invalid(string detail) => new(ProblemCodes.InvalidRepository, detail);
}
