using System.Net;
using static RepoVouch.Api.Tests.Http;

namespace RepoVouch.Api.Tests;

public class AuthTests
{
    [Theory]
    [InlineData("Bearer rvk_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("Bearer not-a-token")]
    [InlineData("Basic dXNlcjpwYXNz")]
    public async Task Bad_authorization_is_never_downgraded_to_anonymous(string header)
    {
        using var app = new ApiFactory();
        var client = app.Client();
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", header);
        var r = await client.GetAsync("/api/v1/lookup?repository=a/b");
        await AssertProblemAsync(r, 401, "unauthorized");
        Assert.Equal("Bearer", r.Headers.WwwAuthenticate.ToString());

        // /info ignores the Authorization header.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/info")).StatusCode);
    }

    [Fact]
    public async Task Revoked_and_expired_tokens_are_rejected()
    {
        using var app = new ApiFactory();
        var admin = await app.CreateTokenAsync(["admin"]);
        var created = await (await app.Client(admin).PostAsync("/api/v1/admin/tokens",
            Body(new { name = "short", expiresAt = "2026-12-13T10:30:00Z" }))).JsonAsync();
        var secret = (string)created["secret"]!;
        Assert.Equal(HttpStatusCode.OK, (await app.Client(secret).GetAsync("/api/v1/token")).StatusCode);

        app.Clock.Advance(TimeSpan.FromHours(1));
        await AssertProblemAsync(await app.Client(secret).GetAsync("/api/v1/token"), 401, "unauthorized");

        var other = await app.CreateTokenAsync();
        var otherId = (string)(await (await app.Client(other).GetAsync("/api/v1/token")).JsonAsync())["token"]!["id"]!;
        Assert.Equal(HttpStatusCode.NoContent, (await app.Client(admin).DeleteAsync($"/api/v1/admin/tokens/{otherId}")).StatusCode);
        await AssertProblemAsync(await app.Client(other).GetAsync("/api/v1/lookup?repository=a/b"), 401, "unauthorized");
    }

    [Fact]
    public async Task Scopes_are_enforced()
    {
        using var app = new ApiFactory();
        var requestOnly = await app.CreateTokenAsync(["request"]);
        var readOnly = await app.CreateTokenAsync(["read"]);
        var admin = await app.CreateTokenAsync(["admin"]);

        await AssertProblemAsync(await app.Client(requestOnly).GetAsync("/api/v1/lookup?repository=a/b"), 403, "forbidden");
        await AssertProblemAsync(await app.Client(readOnly).PostAsync("/api/v1/check-requests", Body(new { repository = "a/b" })), 403, "forbidden");
        await AssertProblemAsync(await app.Client(readOnly).GetAsync("/api/v1/admin/tokens"), 403, "forbidden");
        await AssertProblemAsync(await app.Client().GetAsync("/api/v1/admin/tokens"), 401, "unauthorized");
        await AssertProblemAsync(await app.Client().GetAsync("/api/v1/token"), 401, "unauthorized");

        // admin implies read and request.
        Assert.Equal(HttpStatusCode.OK, (await app.Client(admin).GetAsync("/api/v1/lookup?repository=a/b")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await app.Client(admin).PostAsync("/api/v1/check-requests", Body(new { repository = "a/b" }))).StatusCode);
        // any scope can introspect itself
        Assert.Equal(HttpStatusCode.OK, (await app.Client(requestOnly).GetAsync("/api/v1/token")).StatusCode);
    }

    [Fact]
    public async Task Anonymous_read_disabled_requires_tokens_except_info()
    {
        using var app = new ApiFactory(new() { ["REPOVOUCH_ANONYMOUS_READ"] = "false" });
        await AssertProblemAsync(await app.Client().GetAsync("/api/v1/lookup?repository=a/b"), 401, "unauthorized");
        await AssertProblemAsync(await app.Client().GetAsync("/api/v1/reports"), 401, "unauthorized");
        await AssertProblemAsync(await app.Client().PostAsync("/api/v1/check-requests", Body(new { repository = "a/b" })), 401, "unauthorized");
        var info = await (await app.Client().GetAsync("/api/v1/info")).JsonAsync();
        Assert.False((bool)info["access"]!["anonymousRead"]!);
        Assert.Equal(HttpStatusCode.OK, (await app.Client(await app.CreateTokenAsync()).GetAsync("/api/v1/lookup?repository=a/b")).StatusCode);
    }

    [Fact]
    public async Task Token_introspection_reports_usage()
    {
        using var app = new ApiFactory();
        var token = await app.CreateTokenAsync(readsPerMinute: 10, checksPerDay: 3, name: "laptop-claude");
        await app.Client(token).PostAsync("/api/v1/check-requests", Body(new { repository = "a/b" }));
        var r = await app.Client(token).GetAsync("/api/v1/token");
        var j = await r.JsonAsync();
        Assert.Equal("laptop-claude", (string?)j["token"]!["name"]);
        Assert.StartsWith("rvk_", (string)j["token"]!["prefix"]!);
        Assert.Equal(12, ((string)j["token"]!["prefix"]!).Length);
        Assert.Null(j["token"]!["secret"]);
        Assert.Equal(10, (int?)j["usage"]!["read"]!["limit"]);
        Assert.Equal(8, (int?)j["usage"]!["read"]!["remaining"]); // POST + this GET
        Assert.Equal("2026-12-13T10:01:00Z", (string?)j["usage"]!["read"]!["resetAt"]);
        Assert.Equal(2, (int?)j["usage"]!["checks"]!["remaining"]);
        Assert.Equal("2026-12-14T00:00:00Z", (string?)j["usage"]!["checks"]!["resetAt"]);
        Assert.NotNull(j["token"]!["lastUsedAt"]);
    }
}

public class RateLimitTests
{
    [Fact]
    public async Task Anonymous_read_bucket_headers_and_429()
    {
        using var app = new ApiFactory(new() { ["REPOVOUCH_ANONYMOUS_READS_PER_MINUTE"] = "3" });
        app.Clock.Advance(TimeSpan.FromSeconds(18));
        var client = app.Client(ip: "203.0.113.50");
        for (var i = 2; i >= 0; i--)
        {
            var ok = await client.GetAsync("/api/v1/reports");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal("3", ok.Header("RateLimit-Limit"));
            Assert.Equal(i.ToString(), ok.Header("RateLimit-Remaining"));
            Assert.Equal("42", ok.Header("RateLimit-Reset"));
        }

        var limited = await client.GetAsync("/api/v1/lookup?repository=a/b");
        await AssertProblemAsync(limited, 429, "rate_limited");
        Assert.Equal("42", limited.Header("Retry-After"));
        Assert.Equal("0", limited.Header("RateLimit-Remaining"));
        var j = await limited.JsonAsync();
        Assert.Equal("read", (string?)j["bucket"]);
        Assert.Equal(3, (int?)j["limit"]);
        Assert.Equal(42, (int?)j["retryAfterSeconds"]);
        Assert.Equal("2026-12-13T10:01:00Z", (string?)j["resetAt"]);

        // Exempt: /info and preflight. Another IP has its own bucket.
        var info = await client.GetAsync("/api/v1/info");
        Assert.Equal(HttpStatusCode.OK, info.StatusCode);
        Assert.Equal("", info.Header("RateLimit-Limit"));
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(new HttpRequestMessage(HttpMethod.Options, "/api/v1/lookup"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Client(ip: "203.0.113.51").GetAsync("/api/v1/reports")).StatusCode);

        // New window.
        app.Clock.Advance(TimeSpan.FromSeconds(42));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/reports")).StatusCode);
    }

    [Fact]
    public async Task Ipv6_clients_share_a_64_prefix_bucket()
    {
        using var app = new ApiFactory(new() { ["REPOVOUCH_ANONYMOUS_READS_PER_MINUTE"] = "1" });
        Assert.Equal(HttpStatusCode.OK, (await app.Client(ip: "2001:db8:1:2::10").GetAsync("/api/v1/reports")).StatusCode);
        await AssertProblemAsync(await app.Client(ip: "2001:db8:1:2::99").GetAsync("/api/v1/reports"), 429, "rate_limited");
        Assert.Equal(HttpStatusCode.OK, (await app.Client(ip: "2001:db8:1:3::10").GetAsync("/api/v1/reports")).StatusCode);
    }

    [Fact]
    public async Task Token_checks_quota()
    {
        using var app = new ApiFactory();
        var token = await app.CreateTokenAsync(checksPerDay: 1);
        Assert.Equal(HttpStatusCode.Accepted, (await app.Client(token).PostAsync("/api/v1/check-requests", Body(new { repository = "a/one" }))).StatusCode);
        // joined costs nothing even when the quota is used up
        Assert.Equal(HttpStatusCode.OK, (await app.Client(token).PostAsync("/api/v1/check-requests", Body(new { repository = "a/one" }))).StatusCode);

        var limited = await app.Client(token).PostAsync("/api/v1/check-requests", Body(new { repository = "a/two" }));
        await AssertProblemAsync(limited, 429, "rate_limited");
        var j = await limited.JsonAsync();
        Assert.Equal("checks", (string?)j["bucket"]);
        Assert.Equal(1, (int?)j["limit"]);
        Assert.Equal(50400, (int?)j["retryAfterSeconds"]);
        Assert.Equal("2026-12-14T00:00:00Z", (string?)j["resetAt"]);
        Assert.Equal("Check quota of 1 per day is exhausted. It resets at 2026-12-14T00:00:00Z.", (string?)j["detail"]);
        Assert.Equal("1", limited.Header("RateLimit-Limit"));
        Assert.Equal("0", limited.Header("RateLimit-Remaining"));
        Assert.Equal("50400", limited.Header("Retry-After"));
    }

    [Fact]
    public async Task Anonymous_per_ip_and_global_check_caps()
    {
        using var app = new ApiFactory(new()
        {
            ["REPOVOUCH_ANONYMOUS_CHECKS_PER_DAY"] = "1",
            ["REPOVOUCH_ANONYMOUS_CHECKS_PER_DAY_GLOBAL"] = "2",
        });
        Assert.Equal(HttpStatusCode.Accepted, (await app.Client(ip: "198.51.100.1").PostAsync("/api/v1/check-requests", Body(new { repository = "a/1" }))).StatusCode);
        var perIp = await app.Client(ip: "198.51.100.1").PostAsync("/api/v1/check-requests", Body(new { repository = "a/2" }));
        await AssertProblemAsync(perIp, 429, "rate_limited");
        Assert.Equal("checks", (string?)(await perIp.JsonAsync())["bucket"]);

        Assert.Equal(HttpStatusCode.Accepted, (await app.Client(ip: "198.51.100.2").PostAsync("/api/v1/check-requests", Body(new { repository = "a/3" }))).StatusCode);
        var global = await app.Client(ip: "198.51.100.3").PostAsync("/api/v1/check-requests", Body(new { repository = "a/4" }));
        await AssertProblemAsync(global, 429, "rate_limited");
        var j = await global.JsonAsync();
        Assert.Equal(2, (int?)j["limit"]);
        Assert.Contains("anonymous", (string?)j["detail"]);
    }

    [Fact]
    public async Task Rejected_requests_do_not_consume_read_units()
    {
        using var app = new ApiFactory();
        var token = await app.CreateTokenAsync(readsPerMinute: 2);
        Assert.Equal(HttpStatusCode.OK, (await app.Client(token).GetAsync("/api/v1/reports")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Client(token).GetAsync("/api/v1/reports")).StatusCode);
        for (var i = 0; i < 3; i++)
            await AssertProblemAsync(await app.Client(token).GetAsync("/api/v1/reports"), 429, "rate_limited");
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        var r = await app.Client(token).GetAsync("/api/v1/reports");
        Assert.Equal("1", r.Header("RateLimit-Remaining"));
    }
}
