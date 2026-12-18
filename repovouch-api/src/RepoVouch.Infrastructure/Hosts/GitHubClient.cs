using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using RepoVouch.Core.Hosts;
using RepoVouch.Infrastructure.Configuration;

namespace RepoVouch.Infrastructure.Hosts;

/// <summary>
/// GitHub REST adapter used by the worker only. Repositories that are not public are reported as not found (SM 2.2).
/// </summary>
public sealed class GitHubClient(HttpClient http) : ISourceHostClient
{
    public const string HttpClientName = "github";

    public string Kind => "github";

    public static void Configure(HttpClient http, RepoVouchSettings settings)
    {
        http.BaseAddress = new Uri(settings.GitHubApiBaseUrl.TrimEnd('/') + "/");
        http.Timeout = TimeSpan.FromSeconds(60);
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"repovouch-api/{ServerVersion.Value}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        if (!string.IsNullOrEmpty(settings.GitHubToken))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.GitHubToken);
    }

    public async Task<HostRepository> GetRepositoryAsync(string owner, string name, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"repos/{Seg(owner)}/{Seg(name)}", ct, notFound: SourceHostErrorKind.RepositoryNotFound,
            notFoundMessage: $"The repository {owner}/{name} does not exist on GitHub or is not publicly readable.");
        var root = doc.RootElement;
        var isPrivate = root.TryGetProperty("private", out var p) && p.ValueKind == JsonValueKind.True;
        var visibility = root.TryGetProperty("visibility", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "public";
        if (isPrivate || visibility != "public")
            throw new SourceHostException(SourceHostErrorKind.RepositoryNotFound,
                $"The repository {owner}/{name} does not exist on GitHub or is not publicly readable.");

        var fullName = root.GetProperty("full_name").GetString() ?? $"{owner}/{name}";
        var slash = fullName.IndexOf('/');
        return new HostRepository
        {
            Owner = slash > 0 ? fullName[..slash] : owner,
            Name = slash > 0 ? fullName[(slash + 1)..] : name,
            DefaultBranch = root.TryGetProperty("default_branch", out var db) && db.ValueKind == JsonValueKind.String ? db.GetString() : null,
        };
    }

    public Task<string> ResolveBranchAsync(string owner, string name, string branch, CancellationToken ct) =>
        ResolveRefAsync(owner, name, "heads/" + branch, $"No branch named '{branch}' exists in {owner}/{name}.", ct);

    public Task<string> ResolveTagAsync(string owner, string name, string tag, CancellationToken ct) =>
        ResolveRefAsync(owner, name, "tags/" + tag, $"No tag named '{tag}' exists in {owner}/{name}.", ct);

    private async Task<string> ResolveRefAsync(string owner, string name, string refPath, string notFoundMessage, CancellationToken ct)
    {
        // git/ref/{ref} is an exact match (git/refs/ would prefix-match).
        var path = $"repos/{Seg(owner)}/{Seg(name)}/git/ref/{string.Join('/', refPath.Split('/').Select(Seg))}";
        using var doc = await GetJsonAsync(path, ct, SourceHostErrorKind.RefNotFound, notFoundMessage);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new SourceHostException(SourceHostErrorKind.RefNotFound, notFoundMessage);
        var obj = doc.RootElement.GetProperty("object");
        var type = obj.GetProperty("type").GetString();
        var sha = obj.GetProperty("sha").GetString()!;

        // Peel annotated tags (bounded).
        for (var i = 0; type == "tag" && i < 10; i++)
        {
            using var tagDoc = await GetJsonAsync($"repos/{Seg(owner)}/{Seg(name)}/git/tags/{sha}", ct, SourceHostErrorKind.RefNotFound, notFoundMessage);
            var target = tagDoc.RootElement.GetProperty("object");
            type = target.GetProperty("type").GetString();
            sha = target.GetProperty("sha").GetString()!;
        }
        if (type != "commit") throw new SourceHostException(SourceHostErrorKind.RefNotFound, notFoundMessage);
        return sha.ToLowerInvariant();
    }

    public async Task<HostCommit> GetCommitAsync(string owner, string name, string sha, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"repos/{Seg(owner)}/{Seg(name)}/git/commits/{Seg(sha)}", ct, SourceHostErrorKind.RefNotFound,
            $"The commit {sha} does not exist in {owner}/{name}.");
        var root = doc.RootElement;
        DateTime? date = null;
        if (root.TryGetProperty("committer", out var committer) && committer.TryGetProperty("date", out var d) && d.TryGetDateTime(out var dt))
            date = dt.ToUniversalTime();
        return new HostCommit(root.GetProperty("sha").GetString()!.ToLowerInvariant(), date);
    }

    public async Task DownloadSnapshotAsync(string owner, string name, string sha, Stream destination, long maxBytes, CancellationToken ct)
    {
        // The API redirects to codeload.github.com; HttpClient drops the Authorization header on redirect.
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, $"repos/{Seg(owner)}/{Seg(name)}/tarball/{Seg(sha)}"), ct,
            HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new SourceHostException(SourceHostErrorKind.RefNotFound, $"The commit {sha} could not be downloaded from {owner}/{name}.");
        EnsureSuccess(response);
        if (response.Content.Headers.ContentLength is { } len && len > maxBytes) throw TooLarge(maxBytes);

        await using var source = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > maxBytes) throw TooLarge(maxBytes);
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }

    private static SourceHostException TooLarge(long maxBytes) =>
        new(SourceHostErrorKind.TooLarge, $"The repository snapshot exceeds the limit of {maxBytes / (1024 * 1024)} MB.");

    private async Task<JsonDocument> GetJsonAsync(string path, CancellationToken ct, SourceHostErrorKind notFound, string notFoundMessage)
    {
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, path), ct, HttpCompletionOption.ResponseContentRead);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity or HttpStatusCode.Gone or HttpStatusCode.UnavailableForLegalReasons)
            throw new SourceHostException(notFound, notFoundMessage);
        if (response.StatusCode == HttpStatusCode.Conflict)
            throw new SourceHostException(SourceHostErrorKind.RepositoryEmpty, "The repository has no commits.");
        EnsureSuccess(response);
        var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct, HttpCompletionOption option)
    {
        try
        {
            return await http.SendAsync(request, option, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new SourceHostException(SourceHostErrorKind.Unavailable, "GitHub could not be reached.", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new SourceHostException(SourceHostErrorKind.Unavailable, "The request to GitHub timed out.", ex);
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var code = (int)response.StatusCode;
        var rateLimited = code == 429 || (code == 403 && response.Headers.TryGetValues("x-ratelimit-remaining", out var rem) && rem.FirstOrDefault() == "0");
        if (rateLimited || code >= 500 || code == 403 || code == 401)
            throw new SourceHostException(SourceHostErrorKind.Unavailable,
                rateLimited ? "GitHub rate-limited the server." : $"GitHub answered with HTTP {code}.");
        throw new SourceHostException(SourceHostErrorKind.Unavailable, $"Unexpected HTTP {code} from GitHub.");
    }

    private static string Seg(string s) => Uri.EscapeDataString(s);
}

public static class ServerVersion
{
    public static readonly string Value =
        typeof(ServerVersion).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "1.0.0";
}
