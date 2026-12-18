using System.Net;
using Microsoft.Extensions.DependencyInjection;
using RepoVouch.Core.Domain;
using static RepoVouch.Api.Tests.Http;

namespace RepoVouch.Api.Tests;

public class LookupTests
{
    [Fact]
    public async Task Unknown_repository_is_repository_unchecked()
    {
        using var app = new ApiFactory();
        var r = await app.Client().GetAsync("/api/v1/lookup?repository=" + Uri.EscapeDataString("https://github.com/someone/brand-new-tool"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("no-store", r.Header("Cache-Control"));
        var j = await r.JsonAsync();
        Assert.Equal("repository_unchecked", (string?)j["match"]);
        Assert.Equal("repository_not_checked", (string?)j["reason"]);
        Assert.False(j.AsObject().ContainsKey("verdict"));
        Assert.Null(j["repository"]!["id"]);
        Assert.Equal("github.com/someone/brand-new-tool", (string?)j["repository"]!["slug"]);
        Assert.Equal("https://github.com/someone/brand-new-tool", (string?)j["repository"]!["url"]);
        Assert.Null(j["repository"]!["defaultBranch"]);
        Assert.Equal("default_branch", (string?)j["ref"]!["type"]);
        Assert.Null(j["ref"]!["name"]);
        Assert.Null(j["resolvedCommitSha"]);
        Assert.Null(j["report"]);
        Assert.Null(j["related"]);
        Assert.Null(j["pendingRequest"]);
        Assert.True((bool)j["canRequestCheck"]!);
        Assert.Equal("2026-12-13T10:00:00Z", (string?)j["evaluatedAt"]);
    }

    [Fact]
    public async Task Exact_commit_with_report_is_confirmed()
    {
        using var app = new ApiFactory();
        await app.SeedReportAsync("acme-labs", "fast-json", Sha1, branch: "main", observedAt: app.Clock.UtcNow.AddHours(-1));
        var r = await app.Client().GetAsync($"/api/v1/lookup?repository=github.com%2Facme-labs%2Ffast-json&ref={Sha1.ToUpperInvariant()}&refType=commit");
        var j = await r.JsonAsync();
        Assert.Equal("confirmed", (string?)j["match"]);
        Assert.Null(j["reason"]);
        Assert.Equal("scary", (string?)j["report"]!["verdict"]);
        Assert.Equal(Sha1, (string?)j["resolvedCommitSha"]);
        Assert.Null(j["refObservedAt"]);
        Assert.Equal("commit", (string?)j["ref"]!["type"]);
        Assert.Equal(Sha1, (string?)j["report"]!["commitSha"]);
        Assert.True((bool)j["report"]!["isLatest"]!);
        Assert.Equal("main", (string?)j["report"]!["refs"]![0]!["name"]);
        // The full report, with its reasons.
        Assert.Equal("remote_code_execution", (string?)j["report"]!["reasons"]![0]!["category"]);
        Assert.Equal("docs/logo.png", (string?)j["report"]!["skipped"]![0]!["path"]);
        Assert.NotNull(j["report"]!["startedAt"]);
        Assert.Null(j["related"]);
        Assert.False((bool)j["canRequestCheck"]!);
        Assert.Matches("^repo_[0-9A-HJKMNP-TV-Z]{26}$", (string)j["repository"]!["id"]!);
    }

    [Fact]
    public async Task Default_branch_with_fresh_pointer_is_confirmed_case_insensitively()
    {
        using var app = new ApiFactory();
        await app.SeedReportAsync("acme-labs", "fast-json", Sha1, branch: "main", observedAt: app.Clock.UtcNow.AddHours(-6));
        var j = await (await app.Client().GetAsync("/api/v1/lookup?repository=ACME-LABS%2FFast-Json")).JsonAsync();
        Assert.Equal("confirmed", (string?)j["match"]);
        Assert.Equal("default_branch", (string?)j["ref"]!["type"]);
        Assert.Equal("main", (string?)j["ref"]!["name"]);
        Assert.Equal("2026-12-13T04:00:00Z", (string?)j["refObservedAt"]);
        Assert.Equal("acme-labs", (string?)j["repository"]!["owner"]); // stored casing
    }

    [Fact]
    public async Task Stale_branch_is_ref_unconfirmed_with_related()
    {
        using var app = new ApiFactory();
        await app.SeedReportAsync("acme-labs", "fast-json", Sha1, branch: "main", observedAt: app.Clock.UtcNow.AddHours(-25),
            completedAt: app.Clock.UtcNow.AddHours(-25));
        var j = await (await app.Client().GetAsync("/api/v1/lookup?repository=github.com%2Facme-labs%2Ffast-json&ref=main&refType=branch")).JsonAsync();
        Assert.Equal("ref_unconfirmed", (string?)j["match"]);
        Assert.Equal("ref_stale", (string?)j["reason"]);
        Assert.False(j.AsObject().ContainsKey("verdict"));
        Assert.Equal(Sha1, (string?)j["resolvedCommitSha"]);
        Assert.Equal("2026-12-12T09:00:00Z", (string?)j["refObservedAt"]);
        Assert.Null(j["report"]);
        Assert.Equal(Sha1, (string?)j["related"]!["refLastReport"]!["commitSha"]);
        Assert.Equal(Sha1, (string?)j["related"]!["defaultBranchReport"]!["commitSha"]);
        Assert.Equal(Sha1, (string?)j["related"]!["latestReport"]!["commitSha"]);
        Assert.Equal(1, (int?)j["related"]!["reportedCommitCount"]);
        Assert.True((bool)j["canRequestCheck"]!);
    }

    [Fact]
    public async Task Other_unconfirmed_variants()
    {
        using var app = new ApiFactory();
        await app.SeedReportAsync("acme-labs", "fast-json", Sha1, branch: "main");

        var commit = await (await app.Client().GetAsync($"/api/v1/lookup?repository=acme-labs/fast-json&ref={Sha2}")).JsonAsync();
        Assert.Equal("commit_not_checked", (string?)commit["reason"]);
        Assert.Equal(Sha2, (string?)commit["resolvedCommitSha"]);
        Assert.Null(commit["related"]!["refLastReport"]);
        Assert.Equal(Sha1, (string?)commit["related"]!["defaultBranchReport"]!["commitSha"]);

        var unseen = await (await app.Client().GetAsync("/api/v1/lookup?repository=acme-labs/fast-json&ref=feature-x")).JsonAsync();
        Assert.Equal("ref_unconfirmed", (string?)unseen["match"]);
        Assert.Equal("ref_not_seen", (string?)unseen["reason"]);
        Assert.Equal("branch", (string?)unseen["ref"]!["type"]);
        Assert.Null(unseen["resolvedCommitSha"]);

        // Fresh pointer to a commit without a report.
        await app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<RepoVouch.Infrastructure.Data.RepoVouchDbContext>();
            var repo = db.Repositories.Single();
            db.RefPointers.Add(new() { RepositoryId = repo.Id, Type = RefType.Tag, Name = "v2", CommitSha = Sha2, ObservedAt = app.Clock.UtcNow });
            return await db.SaveChangesAsync();
        });
        var tag = await (await app.Client().GetAsync("/api/v1/lookup?repository=acme-labs/fast-json&ref=v2")).JsonAsync();
        Assert.Equal("tag", (string?)tag["ref"]!["type"]); // auto-detected from the known tag pointer
        Assert.Equal("commit_not_checked", (string?)tag["reason"]);
        Assert.Equal(Sha2, (string?)tag["resolvedCommitSha"]);
        Assert.NotNull(tag["refObservedAt"]);
    }

    [Fact]
    public async Task Only_an_older_engine_version_allows_a_recheck_while_confirmed()
    {
        using var app = new ApiFactory();
        await app.SeedReportAsync("acme", "old", Sha1, engineVersion: "0.9.0");
        await app.SeedReportAsync("acme", "aged", Sha1, completedAt: app.Clock.UtcNow.AddDays(-400));
        await app.SeedReportAsync("acme", "fallback", Sha1, model: "claude-opus-4-8"); // another model answered: still current
        var a = await (await app.Client().GetAsync($"/api/v1/lookup?repository=acme/old&ref={Sha1}")).JsonAsync();
        var b = await (await app.Client().GetAsync($"/api/v1/lookup?repository=acme/aged&ref={Sha1}")).JsonAsync();
        var c = await (await app.Client().GetAsync($"/api/v1/lookup?repository=acme/fallback&ref={Sha1}")).JsonAsync();
        Assert.Equal("confirmed", (string?)a["match"]);
        Assert.True((bool)a["canRequestCheck"]!);
        Assert.Equal("confirmed", (string?)b["match"]);
        Assert.False((bool)b["canRequestCheck"]!);
        Assert.Equal("claude-opus-4-8", (string?)c["report"]!["model"]);
        Assert.False((bool)c["canRequestCheck"]!);
    }

    [Theory]
    [InlineData("/api/v1/lookup", 400, "invalid_request")]
    [InlineData("/api/v1/lookup?repository=github.com%2Facme-labs%2Ffast-json%2Ftree%2Fmain", 400, "invalid_repository")]
    [InlineData("/api/v1/lookup?repository=gitlab.com%2Fa%2Fb", 422, "unsupported_host")]
    [InlineData("/api/v1/lookup?repository=a%2Fb&ref=bad..name", 400, "invalid_ref")]
    [InlineData("/api/v1/lookup?repository=a%2Fb&ref=abc&refType=commit", 400, "invalid_ref")]
    [InlineData("/api/v1/lookup?repository=a%2Fb&refType=branch", 400, "invalid_ref")]
    [InlineData("/api/v1/lookup?repository=a%2Fb&ref=x&refType=sha", 400, "invalid_request")]
    public async Task Input_errors_are_problems(string url, int status, string code)
    {
        using var app = new ApiFactory();
        await AssertProblemAsync(await app.Client().GetAsync(url), status, code);
    }

    [Fact]
    public async Task Problem_detail_for_path_suffix_matches_contract()
    {
        using var app = new ApiFactory();
        var r = await app.Client().GetAsync("/api/v1/lookup?repository=github.com%2Facme-labs%2Ffast-json%2Ftree%2Fmain");
        var j = await r.JsonAsync();
        Assert.Equal("'github.com/acme-labs/fast-json/tree/main' contains extra path segments. Pass the branch, tag or commit in 'ref'.", (string?)j["detail"]);
        Assert.Equal("/api/v1/lookup", (string?)j["instance"]);
        Assert.Null(j["errors"]);
    }
}
