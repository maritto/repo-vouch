using System.Net;
using System.Text.Json.Nodes;
using RepoVouch.Infrastructure.Services;
using static RepoVouch.Api.Tests.Http;

namespace RepoVouch.Api.Tests;

public class SubmissionTests
{
    [Fact]
    public async Task Created_then_joined_without_consuming_quota()
    {
        using var app = new ApiFactory();
        var token = await app.CreateTokenAsync(checksPerDay: 50);
        var client = app.Client(token);

        var r1 = await client.PostAsync("/api/v1/check-requests", Body(new { repository = "github.com/acme-labs/fast-json", @ref = Sha2, refType = "commit" }));
        Assert.Equal(HttpStatusCode.Accepted, r1.StatusCode);
        var j1 = await r1.JsonAsync();
        var id = (string)j1["request"]!["id"]!;
        Assert.Equal("created", (string?)j1["disposition"]);
        Assert.Equal($"/api/v1/check-requests/{id}", r1.Headers.Location?.OriginalString);
        Assert.Equal("queued", (string?)j1["request"]!["status"]);
        Assert.Equal(Sha2, (string?)j1["request"]!["resolvedCommitSha"]);
        Assert.Equal(1, (int?)j1["request"]!["queuePosition"]);
        Assert.Equal(5, (int?)j1["request"]!["pollAfterSeconds"]);
        Assert.Null(j1["request"]!["report"]);
        Assert.Null(j1["request"]!["failure"]);
        Assert.Equal("50", r1.Header("RateLimit-Limit"));
        Assert.Equal("49", r1.Header("RateLimit-Remaining"));
        Assert.Equal("50400", r1.Header("RateLimit-Reset")); // seconds to 00:00:00Z

        var r2 = await app.Client(token).PostAsync("/api/v1/check-requests", Body(new { repository = "https://github.com/ACME-labs/fast-json.git", @ref = Sha2 }));
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        var j2 = await r2.JsonAsync();
        Assert.Equal("joined", (string?)j2["disposition"]);
        Assert.Equal(id, (string?)j2["request"]!["id"]);
        Assert.Equal("49", r2.Header("RateLimit-Remaining"));

        // An anonymous caller joins too.
        var r3 = await app.Client().PostAsync("/api/v1/check-requests", Body(new { repository = "acme-labs/fast-json", @ref = Sha2 }));
        Assert.Equal("joined", (string?)(await r3.JsonAsync())["disposition"]);

        // Lookup shows the pending request.
        var lookup = await (await app.Client().GetAsync($"/api/v1/lookup?repository=acme-labs/fast-json&ref={Sha2}")).JsonAsync();
        Assert.Equal("repository_unchecked", (string?)lookup["match"]);
        Assert.NotNull((string?)lookup["repository"]!["id"]);
        Assert.Equal(id, (string?)lookup["pendingRequest"]!["id"]);
        Assert.False((bool)lookup["canRequestCheck"]!);

        // Status endpoint while queued.
        var status = await app.Client().GetAsync($"/api/v1/check-requests/{id}");
        Assert.Equal("5", status.Header("Retry-After"));
        Assert.Equal("queued", (string?)(await status.JsonAsync())["status"]);
    }

    [Fact]
    public async Task Default_branch_and_branch_main_are_different_ref_keys()
    {
        using var app = new ApiFactory();
        var c = app.Client();
        var a = await (await c.PostAsync("/api/v1/check-requests", Body(new { repository = "acme/x" }))).JsonAsync();
        var b = await (await c.PostAsync("/api/v1/check-requests", Body(new { repository = "acme/x", @ref = "main", refType = "branch" }))).JsonAsync();
        Assert.Equal("created", (string?)a["disposition"]);
        Assert.Equal("created", (string?)b["disposition"]);
        Assert.Equal("default_branch", (string?)a["request"]!["ref"]!["type"]);
        Assert.Equal(2, (int?)b["request"]!["queuePosition"]);
    }

    [Fact]
    public async Task Already_current_returns_completed_request_and_reuses_it()
    {
        using var app = new ApiFactory();
        var (_, reportId) = await app.SeedReportAsync("acme-labs", "fast-json", Sha1, branch: "main", observedAt: app.Clock.UtcNow.AddHours(-6));
        var token = await app.CreateTokenAsync();

        var r = await app.Client(token).PostAsync("/api/v1/check-requests", Body(new { repository = "acme-labs/fast-json", @ref = "main", refType = "branch" }));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var j = await r.JsonAsync();
        Assert.Equal("already_current", (string?)j["disposition"]);
        Assert.Equal("completed", (string?)j["request"]!["status"]);
        Assert.Equal(reportId, (string?)j["request"]!["report"]!["id"]);
        Assert.Equal(Sha1, (string?)j["request"]!["resolvedCommitSha"]);
        Assert.Null(j["request"]!["pollAfterSeconds"]);
        Assert.Null(j["request"]!["queuePosition"]);
        Assert.Equal("50", r.Header("RateLimit-Remaining"));

        var again = await (await app.Client(token).PostAsync("/api/v1/check-requests", Body(new { repository = "acme-labs/fast-json", @ref = "main" }))).JsonAsync();
        Assert.Equal("already_current", (string?)again["disposition"]);
        Assert.Equal((string?)j["request"]!["id"], (string?)again["request"]!["id"]);

        // Stale pointer: a new request is created.
        app.Clock.Advance(TimeSpan.FromHours(19));
        var stale = await app.Client(token).PostAsync("/api/v1/check-requests", Body(new { repository = "acme-labs/fast-json", @ref = "main" }));
        Assert.Equal(HttpStatusCode.Accepted, stale.StatusCode);
    }

    [Fact]
    public async Task Force_rules()
    {
        using var app = new ApiFactory();
        await app.SeedReportAsync("acme-labs", "fast-json", Sha1);
        var body = new { repository = "acme-labs/fast-json", @ref = Sha1, refType = "commit", force = true };

        await AssertProblemAsync(await app.Client().PostAsync("/api/v1/check-requests", Body(body)), 401, "unauthorized");
        await AssertProblemAsync(await app.Client(await app.CreateTokenAsync()).PostAsync("/api/v1/check-requests", Body(body)), 403, "forbidden");

        var admin = await app.CreateTokenAsync(["admin"]);
        var forced = await app.Client(admin).PostAsync("/api/v1/check-requests", Body(body));
        Assert.Equal(HttpStatusCode.Accepted, forced.StatusCode);
        Assert.Equal("created", (string?)(await forced.JsonAsync())["disposition"]);

        // Forced submissions still join an active request.
        var joined = await app.Client(admin).PostAsync("/api/v1/check-requests", Body(body));
        Assert.Equal("joined", (string?)(await joined.JsonAsync())["disposition"]);

        // Non-forced: the active forced request is joined.
        var plain = await app.Client(admin).PostAsync("/api/v1/check-requests", Body(new { repository = "acme-labs/fast-json", @ref = Sha1 }));
        Assert.Equal("joined", (string?)(await plain.JsonAsync())["disposition"]);
    }

    [Fact]
    public async Task Validation_happens_before_authentication()
    {
        using var app = new ApiFactory();
        var bad = app.Client("rvk_" + new string('x', 43));
        await AssertProblemAsync(await bad.PostAsync("/api/v1/check-requests", Body(new { repository = "nope" })), 400, "invalid_repository");
        await AssertProblemAsync(await bad.PostAsync("/api/v1/check-requests", Body(new { repository = "a/b" })), 401, "unauthorized");
    }

    [Theory]
    [InlineData("{\"repository\": 5}", 400)]
    [InlineData("{not json", 400)]
    [InlineData("{}", 400)]
    [InlineData("{\"repository\":\"a/b\",\"force\":\"yes\"}", 400)]
    public async Task Malformed_bodies_are_invalid_request(string json, int status)
    {
        using var app = new ApiFactory();
        var r = await app.Client().PostAsync("/api/v1/check-requests", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        await AssertProblemAsync(r, status, "invalid_request");
        Assert.NotNull((await r.JsonAsync())["errors"]);
    }

    [Fact]
    public async Task Oversized_body_and_wrong_media_type()
    {
        using var app = new ApiFactory();
        var big = new StringContent("{\"repository\":\"" + new string('a', 20000) + "\"}", System.Text.Encoding.UTF8, "application/json");
        await AssertProblemAsync(await app.Client().PostAsync("/api/v1/check-requests", big), 400, "invalid_request");
        await AssertProblemAsync(await app.Client().PostAsync("/api/v1/check-requests", new StringContent("repository=a/b", System.Text.Encoding.UTF8, "text/plain")),
            415, "invalid_request");
    }

    [Fact]
    public async Task Anonymous_submission_disabled()
    {
        using var app = new ApiFactory(new() { ["REPOVOUCH_ANONYMOUS_SUBMISSION"] = "disabled" });
        var r = await app.Client().PostAsync("/api/v1/check-requests", Body(new { repository = "a/b" }));
        await AssertProblemAsync(r, 403, "anonymous_submission_disabled");
        // Token callers are unaffected.
        var ok = await app.Client(await app.CreateTokenAsync()).PostAsync("/api/v1/check-requests", Body(new { repository = "a/b" }));
        Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);
        // Challenges are not offered.
        await AssertProblemAsync(await app.Client().PostAsync("/api/v1/challenges", null), 404, "not_found");
    }

    [Fact]
    public async Task Proof_of_work_flow()
    {
        using var app = new ApiFactory(new() { ["REPOVOUCH_ANONYMOUS_SUBMISSION"] = "proof_of_work", ["REPOVOUCH_POW_DIFFICULTY"] = "6" });
        var client = app.Client();

        await AssertProblemAsync(await client.PostAsync("/api/v1/check-requests", Body(new { repository = "a/b" })), 403, "challenge_required");

        var cr = await client.PostAsync("/api/v1/challenges", null);
        Assert.Equal(HttpStatusCode.Created, cr.StatusCode);
        var challenge = await cr.JsonAsync();
        Assert.Equal("sha256-leading-zero-bits", (string?)challenge["algorithm"]);
        Assert.Equal(6, (int?)challenge["difficulty"]);
        Assert.Equal("2026-12-13T10:05:00Z", (string?)challenge["expiresAt"]);
        var c = (string)challenge["challenge"]!;
        var nonce = ChallengeService.Solve(c, 6);

        var ok = await client.PostAsync("/api/v1/check-requests", Body(new { repository = "a/b", proof = new { challenge = c, nonce } }));
        Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);

        // Joined: no proof needed.
        var joined = await client.PostAsync("/api/v1/check-requests", Body(new { repository = "a/b" }));
        Assert.Equal(HttpStatusCode.OK, joined.StatusCode);

        // Reused challenge for a new request.
        await AssertProblemAsync(await client.PostAsync("/api/v1/check-requests", Body(new { repository = "a/c", proof = new { challenge = c, nonce } })),
            403, "challenge_invalid");
        await AssertProblemAsync(await client.PostAsync("/api/v1/check-requests", Body(new { repository = "a/c", proof = new { challenge = c + "x", nonce } })),
            403, "challenge_invalid");

        // Token callers never need a proof.
        var tokenOk = await app.Client(await app.CreateTokenAsync()).PostAsync("/api/v1/check-requests", Body(new { repository = "a/d" }));
        Assert.Equal(HttpStatusCode.Accepted, tokenOk.StatusCode);
    }

    [Fact]
    public async Task Queue_full_is_503_and_refunds_quota()
    {
        using var app = new ApiFactory(new() { ["REPOVOUCH_MAX_QUEUE_LENGTH"] = "1" });
        var token = await app.CreateTokenAsync(checksPerDay: 10);
        Assert.Equal(HttpStatusCode.Accepted, (await app.Client(token).PostAsync("/api/v1/check-requests", Body(new { repository = "a/one" }))).StatusCode);
        var full = await app.Client(token).PostAsync("/api/v1/check-requests", Body(new { repository = "a/two" }));
        await AssertProblemAsync(full, 503, "queue_full");
        Assert.Equal("60", full.Header("Retry-After"));
        Assert.Equal(60, (int?)(await full.JsonAsync())["retryAfterSeconds"]);
        Assert.Equal("9", full.Header("RateLimit-Remaining"));
    }

    [Fact]
    public async Task New_checks_are_503_checks_unavailable_without_an_llm_key_but_dedup_still_answers()
    {
        using var app = new ApiFactory();
        await app.SeedReportAsync("acme", "known", Sha1, branch: "main");
        app.Reviewer.Configured = false;

        var r = await app.Client().PostAsync("/api/v1/check-requests", Body(new { repository = "acme/new-one" }));
        await AssertProblemAsync(r, 503, "checks_unavailable");
        Assert.Equal("1000", r.Header("RateLimit-Remaining")); // no check quota consumed

        // Submissions that need no new check still work.
        var current = await app.Client().PostAsync("/api/v1/check-requests", Body(new { repository = "acme/known", @ref = Sha1 }));
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        Assert.Equal("already_current", (string?)(await current.JsonAsync())["disposition"]);

        // Lookups are unaffected.
        Assert.Equal(HttpStatusCode.OK, (await app.Client().GetAsync("/api/v1/lookup?repository=acme/new-one")).StatusCode);
    }

    [Fact]
    public async Task Check_request_not_found()
    {
        using var app = new ApiFactory();
        await AssertProblemAsync(await app.Client().GetAsync("/api/v1/check-requests/req_01JF2Z8K4QW3N7T5XH9RBCDVEM"), 404, "not_found");
        await AssertProblemAsync(await app.Client().GetAsync("/api/v1/check-requests/garbage"), 404, "not_found");
    }
}

