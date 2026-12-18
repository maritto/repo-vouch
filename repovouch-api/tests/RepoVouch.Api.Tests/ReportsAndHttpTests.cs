using System.Net;
using RepoVouch.Core.Domain;
using static RepoVouch.Api.Tests.Http;

namespace RepoVouch.Api.Tests;

public class InfoAndHealthTests
{
    [Fact]
    public async Task Info_publishes_configuration()
    {
        using var app = new ApiFactory(new()
        {
            ["REPOVOUCH_OPERATOR_CONTACT"] = "mailto:security@example.org",
            ["REPOVOUCH_LLM_MODEL"] = "claude-test-model",
            ["REPOVOUCH_ANONYMOUS_SUBMISSION"] = "proof_of_work",
        });
        var r = await app.Client().GetAsync("/api/v1/info");
        Assert.Equal("public, max-age=300", r.Header("Cache-Control"));
        Assert.NotEqual("", r.Header("X-Request-Id"));
        var j = await r.JsonAsync();
        Assert.Equal("RepoVouch test", (string?)j["name"]);
        Assert.Null(j["description"]);
        Assert.Equal("v1", (string?)j["apiVersion"]);
        Assert.Equal("1.0.0", (string?)j["engineVersion"]);
        Assert.Equal("1.0.0", (string?)j["serverVersion"]);
        Assert.Equal("https://repovouch.example.org", (string?)j["webBaseUrl"]);
        Assert.Equal("mailto:security@example.org", (string?)j["operatorContact"]);
        Assert.Equal("github.com", (string?)j["defaultHost"]);
        Assert.Equal("github", (string?)j["supportedHosts"]![0]!["kind"]);
        Assert.Equal("GitHub", (string?)j["supportedHosts"]![0]!["displayName"]);
        Assert.True((bool)j["review"]!["available"]!);
        Assert.Equal("claude-test-model", (string?)j["review"]!["model"]);
        Assert.Equal("proof_of_work", (string?)j["access"]!["anonymousSubmission"]);
        Assert.True((bool)j["access"]!["anonymousRead"]!);
        Assert.Equal(1000, (int?)j["limits"]!["anonymousReadsPerMinute"]);
        Assert.Equal(86400, (int?)j["limits"]!["refFreshnessSeconds"]);
        Assert.Equal(500, (int?)j["limits"]!["maxRepositorySizeMb"]);
        Assert.False(j["limits"]!.AsObject().ContainsKey("maxFindingsPerReport"));
        Assert.Equal(100, (int?)j["limits"]!["maxPageSize"]);
    }

    [Fact]
    public async Task Health_endpoints()
    {
        using var app = new ApiFactory();
        var h = await app.Client().GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, h.StatusCode);
        Assert.Equal("ok", (string?)(await h.JsonAsync())["status"]);
        var r = await app.Client().GetAsync("/readyz");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var ready = await r.JsonAsync();
        Assert.Equal("ok", (string?)ready["status"]);
        Assert.Equal("available", (string?)ready["checks"]);
    }

    [Fact]
    public async Task Without_an_llm_key_checks_are_unavailable_but_the_api_is_ready()
    {
        using var app = new ApiFactory();
        app.Reviewer.Configured = false;
        var info = await (await app.Client().GetAsync("/api/v1/info")).JsonAsync();
        Assert.False((bool)info["review"]!["available"]!);
        var r = await app.Client().GetAsync("/readyz");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var ready = await r.JsonAsync();
        Assert.Equal("ok", (string?)ready["status"]);
        Assert.Equal("unavailable", (string?)ready["checks"]);
    }

    [Fact]
    public async Task Disabled_worker_makes_checks_unavailable()
    {
        using var app = new ApiFactory(new() { ["REPOVOUCH_WORKER_CONCURRENCY"] = "0" });
        var info = await (await app.Client().GetAsync("/api/v1/info")).JsonAsync();
        Assert.False((bool)info["review"]!["available"]!);
        Assert.Equal("unavailable", (string?)(await (await app.Client().GetAsync("/readyz")).JsonAsync())["checks"]);
    }

    [Fact]
    public async Task Unknown_routes_and_methods_are_problems()
    {
        using var app = new ApiFactory();
        await AssertProblemAsync(await app.Client().GetAsync("/api/v1/nope"), 404, "not_found");
        await AssertProblemAsync(await app.Client().DeleteAsync("/api/v1/lookup?repository=a/b"), 405, "invalid_request");
    }
}

public class ReportTests
{
    [Fact]
    public async Task Get_report_returns_full_report()
    {
        using var app = new ApiFactory();
        var (_, reportId) = await app.SeedReportAsync("acme-labs", "fast-json", Sha1, branch: "main");
        var r = await app.Client().GetAsync($"/api/v1/reports/{reportId}");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("public, max-age=60", r.Header("Cache-Control"));
        var j = await r.JsonAsync();
        Assert.Equal(reportId, (string?)j["id"]);
        Assert.Equal("scary", (string?)j["verdict"]);
        Assert.Equal("A JSON parsing library.", (string?)j["summary"]);
        Assert.Equal("claude-opus-5-5", (string?)j["model"]);
        Assert.Equal("full", (string?)j["coverage"]!["status"]);
        Assert.Equal(10, (int?)j["coverage"]!["filesReviewed"]);
        Assert.Equal(1, (int?)j["coverage"]!["filesSkipped"]);
        var reason = j["reasons"]![0]!;
        Assert.Equal("scary", (string?)reason["level"]);
        Assert.Equal(12, (int?)reason["locations"]![0]!["startLine"]);
        Assert.StartsWith("https://github.com/acme-labs/fast-json/blob/", (string?)reason["locations"]![0]!["url"]);
        Assert.Equal(1, (int?)j["skipped"]![0]!["files"]);
        Assert.NotNull(j["startedAt"]);
        Assert.False(j.AsObject().ContainsKey("findings"));
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$", (string)j["completedAt"]!);

        var missing = await app.Client().GetAsync("/api/v1/reports/rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD");
        await AssertProblemAsync(missing, 404, "not_found");
        Assert.Equal("no-store", missing.Header("Cache-Control"));
    }

    [Fact]
    public async Task List_reports_with_filters_and_cursor()
    {
        using var app = new ApiFactory();
        await app.SeedReportAsync("acme", "one", Sha1, Verdict.Safe, completedAt: app.Clock.UtcNow.AddMinutes(-30));
        await app.SeedReportAsync("acme", "one", Sha1, Verdict.Scary, completedAt: app.Clock.UtcNow.AddMinutes(-20)); // re-check
        await app.SeedReportAsync("acme", "two", Sha2, Verdict.Unsafe, completedAt: app.Clock.UtcNow.AddMinutes(-10));

        var feed = await (await app.Client().GetAsync("/api/v1/reports?limit=1")).JsonAsync();
        Assert.Equal("github.com/acme/two", (string?)feed["items"]![0]!["repository"]!["slug"]);
        var cursor = (string)feed["nextCursor"]!;
        var page2 = await (await app.Client().GetAsync($"/api/v1/reports?limit=1&cursor={cursor}")).JsonAsync();
        Assert.Equal("scary", (string?)page2["items"]![0]!["verdict"]);
        Assert.Null(page2["nextCursor"]); // the superseded report is hidden

        var history = await (await app.Client().GetAsync("/api/v1/reports?repository=acme/one&includeSuperseded=true")).JsonAsync();
        var items = history["items"]!.AsArray();
        Assert.Equal(2, items.Count);
        Assert.True((bool)items[0]!["isLatest"]!);
        Assert.False((bool)items[1]!["isLatest"]!);

        var unsafeOnly = await (await app.Client().GetAsync("/api/v1/reports?verdict=unsafe")).JsonAsync();
        Assert.Single(unsafeOnly["items"]!.AsArray());

        var unknownRepo = await (await app.Client().GetAsync("/api/v1/reports?repository=nobody/nothing")).JsonAsync();
        Assert.Empty(unknownRepo["items"]!.AsArray());
        Assert.Null(unknownRepo["nextCursor"]);

        await AssertProblemAsync(await app.Client().GetAsync("/api/v1/reports?verdict=bad"), 400, "invalid_request");
        await AssertProblemAsync(await app.Client().GetAsync("/api/v1/reports?limit=0"), 400, "invalid_request");
        await AssertProblemAsync(await app.Client().GetAsync("/api/v1/reports?limit=101"), 400, "invalid_request");
        await AssertProblemAsync(await app.Client().GetAsync("/api/v1/reports?cursor=%%%"), 400, "invalid_request");
        await AssertProblemAsync(await app.Client().GetAsync("/api/v1/reports?includeSuperseded=maybe"), 400, "invalid_request");
        await AssertProblemAsync(await app.Client().GetAsync("/api/v1/reports?repository=gitlab.com/a/b"), 422, "unsupported_host");
    }
}

public class CorsTests
{
    [Fact]
    public async Task Allow_list_origins()
    {
        using var app = new ApiFactory(new() { ["REPOVOUCH_CORS_ALLOWED_ORIGINS"] = "https://web.example.org, https://other.example" });

        var pre = new HttpRequestMessage(HttpMethod.Options, "/api/v1/check-requests");
        pre.Headers.Add("Origin", "https://web.example.org");
        pre.Headers.Add("Access-Control-Request-Method", "POST");
        var r = await app.Client().SendAsync(pre);
        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
        Assert.Equal("https://web.example.org", r.Header("Access-Control-Allow-Origin"));
        Assert.Equal("GET, POST, OPTIONS", r.Header("Access-Control-Allow-Methods"));
        Assert.Equal("Accept, Content-Type, Authorization", r.Header("Access-Control-Allow-Headers"));
        Assert.Equal("600", r.Header("Access-Control-Max-Age"));
        Assert.Equal("", r.Header("Access-Control-Allow-Credentials"));
        Assert.Contains("Origin", r.Header("Vary"));

        var client = app.Client();
        client.DefaultRequestHeaders.Add("Origin", "https://web.example.org");
        var get = await client.GetAsync("/api/v1/lookup?repository=a/b");
        Assert.Equal("https://web.example.org", get.Header("Access-Control-Allow-Origin"));
        Assert.Contains("RateLimit-Remaining", get.Header("Access-Control-Expose-Headers"));
        // Also on errors.
        var err = await client.GetAsync("/api/v1/lookup");
        Assert.Equal("https://web.example.org", err.Header("Access-Control-Allow-Origin"));

        var other = app.Client();
        other.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        Assert.Equal("", (await other.GetAsync("/api/v1/info")).Header("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Wildcard_and_disabled()
    {
        using var star = new ApiFactory(new() { ["REPOVOUCH_CORS_ALLOWED_ORIGINS"] = "*" });
        var c = star.Client();
        c.DefaultRequestHeaders.Add("Origin", "https://anything.example");
        Assert.Equal("*", (await c.GetAsync("/api/v1/info")).Header("Access-Control-Allow-Origin"));

        using var none = new ApiFactory();
        var n = none.Client();
        n.DefaultRequestHeaders.Add("Origin", "https://anything.example");
        Assert.Equal("", (await n.GetAsync("/api/v1/info")).Header("Access-Control-Allow-Origin"));
    }
}
