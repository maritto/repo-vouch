using System.Text.Json.Nodes;
using RepoVouch.Core.Domain;
using RepoVouch.Core.Review;
using static RepoVouch.Api.Tests.Http;

namespace RepoVouch.Api.Tests;

/// <summary>Several review models per check (SM 6.7, 6.8): configuration, submission, orchestration, vote, reuse, quota and listings.</summary>
public class MultiModelTests
{
    private const string Claude = "claude-opus-5-5";
    private const string Gpt = "gpt-5";
    private const string Local = "local";

    private const string ScaryJson = """
        {"verdict":"scary","summary":"Sends telemetry.","reasons":[
          {"level":"scary","category":"data_exfiltration","title":"Telemetry","explanation":"Posts the OS name.","locations":[{"path":"a.js","startLine":1,"endLine":1}]}
        ]}
        """;

    private const string UnsafeJson = """
        {"verdict":"unsafe","summary":"Steals keys.","reasons":[
          {"level":"unsafe","category":"data_exfiltration","title":"Uploads SSH keys","explanation":"Reads ~/.ssh.","locations":[{"path":"a.js","startLine":1,"endLine":1}]}
        ]}
        """;

    private static readonly string ModelsFile = WriteModelsFile();

    private static string WriteModelsFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "repovouch-tests", $"models-{Guid.NewGuid():N}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
            {
              "models": [
                { "id": "claude-opus-5-5", "provider": "anthropic", "model": "claude-opus-5-5", "api_key_env": "TEST_ANTHROPIC_KEY", "default": true },
                { "id": "gpt-5", "provider": "openai_compatible", "model": "gpt-5", "base_url": "https://user-free.llm.test/v1", "api_key_env": "TEST_OPENAI_KEY" },
                { "id": "local", "provider": "openai_compatible", "model": "llama-4-70b", "base_url": "http://llm.internal:8000/v1" }
              ]
            }
            """);
        return path;
    }

    private static ApiFactory App(Dictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["REPOVOUCH_LLM_MODELS_FILE"] = ModelsFile,
            ["TEST_ANTHROPIC_KEY"] = "sk-ant-never-shown",
            ["TEST_OPENAI_KEY"] = "sk-openai-never-shown",
        };
        foreach (var (k, v) in extra ?? []) settings[k] = v;
        return new ApiFactory(settings);
    }

    private static ReviewerAnswer Answer(string json, string model) => new(ReviewerAnswerKind.Answered, model, json);

    private static async Task<string> SeedCommitAsync(ApiFactory app, string name = "lib")
    {
        var repo = app.Host.AddRepository("acme", name);
        return app.Host.AddCommit(repo, new() { ["a.js"] = "console.log(1);\n" }, branch: "main");
    }

    private static Task<HttpResponseMessage> SubmitAsync(ApiFactory app, string name, string sha, object? models, string? token = null) =>
        app.Client(token).PostAsync("/api/v1/check-requests", Body(new { repository = $"acme/{name}", @ref = sha, models }));

    private static async Task<JsonNode> RequestAsync(ApiFactory app, string id) =>
        await (await app.Client().GetAsync($"/api/v1/check-requests/{id}")).JsonAsync();

    [Fact]
    public async Task Models_endpoint_lists_the_configuration_without_secrets()
    {
        using var app = App();
        var r = await app.Client().GetAsync("/api/v1/models");
        var text = await r.Content.ReadAsStringAsync();
        var models = JsonNode.Parse(text)!["models"]!.AsArray();
        Assert.Equal([Claude, Gpt, Local], models.Select(m => (string)m!["id"]!));
        Assert.Equal(["anthropic", "openai_compatible", "openai_compatible"], models.Select(m => (string)m!["provider"]!));
        Assert.Equal("llama-4-70b", (string?)models[2]!["model"]);
        Assert.Equal([true, false, false], models.Select(m => (bool)m!["isDefault"]!));
        Assert.Equal(["id", "provider", "model", "isDefault"], models[0]!.AsObject().Select(p => p.Key));
        foreach (var secret in new[] { "never-shown", "llm.test", "llm.internal", "TEST_OPENAI_KEY", "api_key", "base_url" })
            Assert.DoesNotContain(secret, text);

        var info = await (await app.Client().GetAsync("/api/v1/info")).JsonAsync();
        Assert.Equal(Claude, (string?)info["review"]!["model"]);
    }

    [Fact]
    public async Task Models_endpoint_respects_anonymous_read_and_legacy_config_lists_one_model()
    {
        using var priv = App(new() { ["REPOVOUCH_ANONYMOUS_READ"] = "false" });
        await AssertProblemAsync(await priv.Client().GetAsync("/api/v1/models"), 401, "unauthorized");
        var token = await priv.CreateTokenAsync(["read"]);
        Assert.Equal(3, (await (await priv.Client(token).GetAsync("/api/v1/models")).JsonAsync())["models"]!.AsArray().Count);

        using var legacy = new ApiFactory(new() { ["REPOVOUCH_LLM_MODEL"] = "claude-sonnet-5" });
        var only = Assert.Single((await (await legacy.Client().GetAsync("/api/v1/models")).JsonAsync())["models"]!.AsArray())!;
        Assert.Equal(("claude-sonnet-5", "anthropic", true), ((string)only["id"]!, (string)only["provider"]!, (bool)only["isDefault"]!));
    }

    [Fact]
    public async Task Unknown_or_malformed_models_are_rejected()
    {
        using var app = App();
        var sha = await SeedCommitAsync(app);
        var unknown = await SubmitAsync(app, "lib", sha, new[] { Claude, "gpt-9" });
        await AssertProblemAsync(unknown, 400, "unknown_model");
        Assert.Contains("gpt-9", (string?)(await unknown.JsonAsync())["detail"]);
        await AssertProblemAsync(await SubmitAsync(app, "lib", sha, new object[] { 1, 2 }), 400, "invalid_request");
        await AssertProblemAsync(await SubmitAsync(app, "lib", sha, "gpt-5"), 400, "invalid_request");
        Assert.Equal(0, await app.DrainQueueAsync());
    }

    [Fact]
    public async Task Default_request_runs_only_the_default_model()
    {
        using var app = App();
        var sha = await SeedCommitAsync(app);
        var submit = await (await SubmitAsync(app, "lib", sha, null)).JsonAsync();
        Assert.Equal([Claude], submit["request"]!["models"]!.AsArray().Select(m => (string)m!));
        await app.DrainQueueAsync();
        Assert.Single(app.Reviewer.Requests);
        Assert.Empty(app.ReviewerFor(Gpt).Requests);
        var report = (await RequestAsync(app, (string)submit["request"]!["id"]!))["report"]!;
        var reviewer = Assert.Single(report["reviewers"]!.AsArray())!;
        Assert.Equal((Claude, "completed", "safe"), ((string)reviewer["modelId"]!, (string)reviewer["status"]!, (string)reviewer["verdict"]!));
        Assert.Equal(1, (int)report["votes"]!["safe"]!);
    }

    [Fact]
    public async Task Several_models_vote_and_every_verdict_is_visible()
    {
        using var app = App();
        var sha = await SeedCommitAsync(app);
        app.Reviewer.Answer = _ => Answer(ScaryJson, "claude-opus-5-5");
        app.ReviewerFor(Gpt).Answer = _ => Answer(FakeReviewer.SafeJson, "gpt-5-2026-08-01");
        app.ReviewerFor(Local).Answer = _ => Answer(ScaryJson, "llama-4-70b");

        var submit = await SubmitAsync(app, "lib", sha, new[] { Gpt, Claude, Local, Gpt });
        Assert.Equal(202, (int)submit.StatusCode);
        var id = (string)(await submit.JsonAsync())["request"]!["id"]!;
        Assert.Equal(1, await app.DrainQueueAsync());
        Assert.Equal(1, app.Host.Downloads); // one snapshot for all models
        Assert.All(new[] { app.Reviewer, app.ReviewerFor(Gpt), app.ReviewerFor(Local) }, r => Assert.Single(r.Requests));

        var req = await RequestAsync(app, id);
        Assert.Equal([Gpt, Claude, Local], req["models"]!.AsArray().Select(m => (string)m!)); // duplicates removed, order kept
        var summary = req["report"]!;
        Assert.Equal("scary", (string?)summary["verdict"]);
        Assert.Equal((1, 2, 0), ((int)summary["votes"]!["safe"]!, (int)summary["votes"]!["scary"]!, (int)summary["votes"]!["unsafe"]!));
        Assert.Equal([(Gpt, "safe"), (Claude, "scary"), (Local, "scary")],
            summary["reviewers"]!.AsArray().Select(r => ((string)r!["modelId"]!, (string)r["verdict"]!)));
        Assert.Equal("gpt-5-2026-08-01", (string?)summary["reviewers"]![0]!["model"]);
        Assert.Equal("openai_compatible", (string?)summary["reviewers"]![0]!["provider"]);
        // Representative: the first member with the majority verdict.
        Assert.Equal("claude-opus-5-5", (string?)summary["model"]);
        Assert.Equal("Sends telemetry.", (string?)summary["summary"]);

        var report = await (await app.Client().GetAsync($"/api/v1/reports/{(string)summary["id"]!}")).JsonAsync();
        var reviews = report["reviews"]!.AsArray();
        Assert.Equal(3, reviews.Count);
        Assert.Equal("A small example repository. Nothing concerning was found.", (string?)reviews[0]!["summary"]);
        Assert.Empty(reviews[0]!["reasons"]!.AsArray());
        Assert.Equal("Telemetry", (string?)reviews[1]!["reasons"]![0]!["title"]);
        Assert.Equal(1, (int)reviews[1]!["coverage"]!["filesReviewed"]!);
        Assert.Matches("^rev_", (string?)reviews[2]!["id"]);
        Assert.Single(report["reasons"]!.AsArray());
    }

    [Fact]
    public async Task A_tie_resolves_to_the_more_severe_verdict()
    {
        using var app = App();
        var sha = await SeedCommitAsync(app);
        app.ReviewerFor(Gpt).Answer = _ => Answer(UnsafeJson, "gpt-5");
        var id = (string)(await (await SubmitAsync(app, "lib", sha, new[] { Claude, Gpt })).JsonAsync())["request"]!["id"]!;
        await app.DrainQueueAsync();
        var summary = (await RequestAsync(app, id))["report"]!;
        Assert.Equal("unsafe", (string?)summary["verdict"]);
        Assert.Equal("gpt-5", (string?)summary["model"]);
        Assert.Equal("Steals keys.", (string?)summary["summary"]);
        Assert.Equal((1, 0, 1), ((int)summary["votes"]!["safe"]!, (int)summary["votes"]!["scary"]!, (int)summary["votes"]!["unsafe"]!));
    }

    [Fact]
    public async Task A_failed_model_does_not_vote_but_is_listed()
    {
        using var app = App();
        var sha = await SeedCommitAsync(app);
        app.ReviewerFor(Gpt).Answer = _ => Answer("not json", "gpt-5");                         // invalid twice: review_invalid
        app.ReviewerFor(Local).Answer = _ => new ReviewerAnswer(ReviewerAnswerKind.Declined, "llama-4-70b");
        var id = (string)(await (await SubmitAsync(app, "lib", sha, new[] { Gpt, Local, Claude })).JsonAsync())["request"]!["id"]!;
        await app.DrainQueueAsync();

        var req = await RequestAsync(app, id);
        Assert.Equal("completed", (string?)req["status"]);
        var summary = req["report"]!;
        Assert.Equal("safe", (string?)summary["verdict"]);
        Assert.Equal(1, (int)summary["votes"]!["safe"]! + (int)summary["votes"]!["scary"]! + (int)summary["votes"]!["unsafe"]!);
        Assert.Equal([(Gpt, "failed", "review_invalid"), (Local, "failed", "review_declined"), (Claude, "completed", null)],
            summary["reviewers"]!.AsArray().Select(r => ((string)r!["modelId"]!, (string)r["status"]!, (string?)r["failureCode"])));
        Assert.Null(summary["reviewers"]![0]!["verdict"]);
        Assert.Equal(2, app.ReviewerFor(Gpt).Requests.Count);

        var report = await (await app.Client().GetAsync($"/api/v1/reports/{(string)summary["id"]!}")).JsonAsync();
        var failed = report["reviews"]![1]!;
        Assert.Equal("review_declined", (string?)failed["failure"]!["code"]);
        Assert.Null(failed["summary"]);
        Assert.Null(failed["coverage"]);
        Assert.Equal("llama-4-70b", (string?)failed["model"]);
    }

    [Fact]
    public async Task When_no_requested_model_completes_the_check_fails_and_the_failures_stay_listed()
    {
        using var app = App();
        var sha = await SeedCommitAsync(app);
        app.Reviewer.Answer = _ => new ReviewerAnswer(ReviewerAnswerKind.Declined, "claude-opus-5-5");
        app.ReviewerFor(Gpt).Answer = _ => throw new ReviewFailedException(FailureCodes.InternalError, "The LLM provider rejected the review request (HTTP 401).");
        var id = (string)(await (await SubmitAsync(app, "lib", sha, new[] { Claude, Gpt })).JsonAsync())["request"]!["id"]!;
        await app.DrainQueueAsync();

        var req = await RequestAsync(app, id);
        Assert.Equal("failed", (string?)req["status"]);
        Assert.Equal("review_declined", (string?)req["failure"]!["code"]); // the first requested model's failure
        Assert.Contains("None of the requested models", (string?)req["failure"]!["message"]);
        Assert.Contains("HTTP 401", (string?)req["failure"]!["message"]);
        Assert.Null(req["report"]);

        var page = await (await app.Client().GetAsync($"/api/v1/model-reviews?repository=acme/lib&commit={sha}")).JsonAsync();
        Assert.Equal([Claude, Gpt], page["items"]!.AsArray().Select(r => (string)r!["modelId"]!).OrderBy(x => x));
        Assert.All(page["items"]!.AsArray(), r => Assert.Equal("failed", (string?)r!["status"]));
    }

    [Fact]
    public async Task Existing_model_reviews_are_reused_and_only_missing_models_run()
    {
        using var app = App();
        var sha = await SeedCommitAsync(app);
        var first = (string)(await (await SubmitAsync(app, "lib", sha, null)).JsonAsync())["request"]!["id"]!;
        await app.DrainQueueAsync();
        var firstReport = (string)(await RequestAsync(app, first))["report"]!["id"]!;

        // Default already reviewed: the request for both models is created, costs one unit, and runs only gpt-5.
        var token = await app.CreateTokenAsync(checksPerDay: 5);
        var both = await SubmitAsync(app, "lib", sha, new[] { Claude, Gpt }, token);
        Assert.Equal("created", (string?)(await both.JsonAsync())["disposition"]);
        Assert.Equal("4", both.Header("RateLimit-Remaining"));
        await app.DrainQueueAsync();
        Assert.Single(app.Reviewer.Requests);
        Assert.Single(app.ReviewerFor(Gpt).Requests);

        var lookup = await (await app.Client().GetAsync($"/api/v1/lookup?repository=acme/lib&ref={sha}")).JsonAsync();
        var report = lookup["report"]!;
        Assert.NotEqual(firstReport, (string?)report["id"]);
        Assert.Equal([Claude, Gpt], report["reviewers"]!.AsArray().Select(r => (string)r!["modelId"]!));
        Assert.False((bool)lookup["canRequestCheck"]!);

        // Every requested model is covered now: already current, free.
        var again = await SubmitAsync(app, "lib", sha, new[] { Gpt }, token);
        Assert.Equal("already_current", (string?)(await again.JsonAsync())["disposition"]);
        Assert.Equal("4", again.Header("RateLimit-Remaining"));
        var old = await (await app.Client().GetAsync($"/api/v1/reports/{firstReport}")).JsonAsync();
        Assert.False((bool)old["isLatest"]!);
    }

    [Fact]
    public async Task Another_models_report_leaves_the_default_model_requestable_and_keeps_voting()
    {
        using var app = App();
        var sha = await SeedCommitAsync(app);
        app.ReviewerFor(Gpt).Answer = _ => Answer(ScaryJson, "gpt-5");
        await SubmitAsync(app, "lib", sha, new[] { Gpt });
        await app.DrainQueueAsync();

        var lookup = await (await app.Client().GetAsync($"/api/v1/lookup?repository=acme/lib&ref={sha}")).JsonAsync();
        Assert.Equal("confirmed", (string?)lookup["match"]);
        Assert.True((bool)lookup["canRequestCheck"]!); // the default model has not reviewed it

        var submit = await (await SubmitAsync(app, "lib", sha, null)).JsonAsync();
        Assert.Equal("created", (string?)submit["disposition"]);
        await app.DrainQueueAsync();
        var summary = (await RequestAsync(app, (string)submit["request"]!["id"]!))["report"]!;
        // Requested model first, then the other model's current review; 1-1 tie goes to scary.
        Assert.Equal([Claude, Gpt], summary["reviewers"]!.AsArray().Select(r => (string)r!["modelId"]!));
        Assert.Equal("scary", (string?)summary["verdict"]);
        Assert.Single(app.ReviewerFor(Gpt).Requests);
    }

    [Fact]
    public async Task Each_model_review_counts_against_the_check_quota()
    {
        using var app = App();
        var sha = await SeedCommitAsync(app);
        var token = await app.CreateTokenAsync(checksPerDay: 2);

        var tooMany = await SubmitAsync(app, "lib", sha, new[] { Claude, Gpt, Local }, token);
        await AssertProblemAsync(tooMany, 429, "rate_limited");
        var problem = await tooMany.JsonAsync();
        Assert.Equal("checks", (string?)problem["bucket"]);
        Assert.Contains("needs 3 checks", (string?)problem["detail"]);

        var two = await SubmitAsync(app, "lib", sha, new[] { Claude, Gpt }, token);
        Assert.Equal(202, (int)two.StatusCode);
        Assert.Equal("0", two.Header("RateLimit-Remaining"));

        // The queue counts one entry per request; joining it is free.
        var joined = await SubmitAsync(app, "lib", sha, new[] { Gpt }, token);
        Assert.Equal("joined", (string?)(await joined.JsonAsync())["disposition"]);
    }

    [Fact]
    public async Task Join_only_requests_that_run_every_requested_model()
    {
        using var app = App();
        var sha = await SeedCommitAsync(app);
        var a = (string)(await (await SubmitAsync(app, "lib", sha, null)).JsonAsync())["request"]!["id"]!;
        var b = await (await SubmitAsync(app, "lib", sha, new[] { Claude, Gpt })).JsonAsync();
        Assert.Equal("created", (string?)b["disposition"]);
        var c = await (await SubmitAsync(app, "lib", sha, new[] { Claude })).JsonAsync();
        Assert.Equal(("joined", a), ((string)c["disposition"]!, (string)c["request"]!["id"]!));

        Assert.Equal(2, await app.DrainQueueAsync());
        Assert.Single(app.Reviewer.Requests); // the second request reused the first one's review
        Assert.Single(app.ReviewerFor(Gpt).Requests);
    }

    [Fact]
    public async Task Transient_failure_of_one_model_retries_only_that_model()
    {
        using var app = App();
        var sha = await SeedCommitAsync(app);
        app.ReviewerFor(Gpt).Answer = _ => throw new ReviewFailedException(FailureCodes.UpstreamUnavailable, "overloaded", retryInWorker: true);
        var id = (string)(await (await SubmitAsync(app, "lib", sha, new[] { Claude, Gpt })).JsonAsync())["request"]!["id"]!;
        await app.DrainQueueAsync();
        Assert.Equal("queued", (string?)(await RequestAsync(app, id))["status"]);

        app.ReviewerFor(Gpt).Answer = null;
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        await app.DrainQueueAsync();
        var req = await RequestAsync(app, id);
        Assert.Equal("completed", (string?)req["status"]);
        Assert.Single(app.Reviewer.Requests);
        Assert.Equal(2, app.ReviewerFor(Gpt).Requests.Count);
        Assert.Equal(2, req["report"]!["reviewers"]!.AsArray().Count);
    }

    [Fact]
    public async Task Transient_failures_on_the_last_attempt_become_failed_reviews()
    {
        using var app = App();
        var sha = await SeedCommitAsync(app);
        app.ReviewerFor(Gpt).Answer = _ => throw new ReviewFailedException(FailureCodes.UpstreamUnavailable, "overloaded", retryInWorker: true);
        var id = (string)(await (await SubmitAsync(app, "lib", sha, new[] { Claude, Gpt })).JsonAsync())["request"]!["id"]!;
        for (var i = 0; i < 3; i++)
        {
            await app.DrainQueueAsync();
            app.Clock.Advance(TimeSpan.FromMinutes(5));
        }
        var req = await RequestAsync(app, id);
        Assert.Equal("completed", (string?)req["status"]);
        var failed = req["report"]!["reviewers"]![1]!;
        Assert.Equal((Gpt, "failed", "upstream_unavailable"), ((string)failed["modelId"]!, (string)failed["status"]!, (string)failed["failureCode"]!));
        Assert.Single(app.Reviewer.Requests);
    }

    [Fact]
    public async Task Forced_recheck_asks_the_requested_models_again()
    {
        using var app = App();
        var sha = await SeedCommitAsync(app);
        await SubmitAsync(app, "lib", sha, new[] { Claude, Gpt });
        await app.DrainQueueAsync();
        var admin = await app.CreateTokenAsync(["admin"]);
        var forced = await app.Client(admin).PostAsync("/api/v1/check-requests",
            Body(new { repository = "acme/lib", @ref = sha, models = new[] { Gpt }, force = true }));
        Assert.Equal(202, (int)forced.StatusCode);
        await app.DrainQueueAsync();
        Assert.Equal(2, app.ReviewerFor(Gpt).Requests.Count);
        Assert.Single(app.Reviewer.Requests);
        var lookup = await (await app.Client().GetAsync($"/api/v1/lookup?repository=acme/lib&ref={sha}")).JsonAsync();
        Assert.Equal([Gpt, Claude], lookup["report"]!["reviewers"]!.AsArray().Select(r => (string)r!["modelId"]!));
    }

    [Fact]
    public async Task Model_reviews_endpoint_lists_and_filters()
    {
        using var app = App();
        var sha = await SeedCommitAsync(app);
        await SubmitAsync(app, "lib", sha, new[] { Claude, Gpt, Local });
        await app.DrainQueueAsync();

        var all = await (await app.Client().GetAsync("/api/v1/model-reviews?repository=github.com/acme/lib")).JsonAsync();
        Assert.Equal(3, all["items"]!.AsArray().Count);
        Assert.Null(all["nextCursor"]);
        var byModel = await (await app.Client().GetAsync($"/api/v1/model-reviews?repository=acme/lib&commit={sha.ToUpperInvariant()}&model=local")).JsonAsync();
        var only = Assert.Single(byModel["items"]!.AsArray())!;
        Assert.Equal(("local", "llama-4-70b", sha), ((string)only["modelId"]!, (string)only["model"]!, (string)only["commitSha"]!));

        var paged = await (await app.Client().GetAsync("/api/v1/model-reviews?repository=acme/lib&limit=2")).JsonAsync();
        Assert.Equal(2, paged["items"]!.AsArray().Count);
        var rest = await (await app.Client().GetAsync($"/api/v1/model-reviews?repository=acme/lib&limit=2&cursor={(string)paged["nextCursor"]!}")).JsonAsync();
        Assert.Single(rest["items"]!.AsArray());

        Assert.Empty((await (await app.Client().GetAsync("/api/v1/model-reviews?repository=acme/unknown")).JsonAsync())["items"]!.AsArray());
        Assert.Empty((await (await app.Client().GetAsync("/api/v1/model-reviews?repository=acme/lib&model=gone")).JsonAsync())["items"]!.AsArray());
        await AssertProblemAsync(await app.Client().GetAsync("/api/v1/model-reviews"), 400, "invalid_request");
        await AssertProblemAsync(await app.Client().GetAsync("/api/v1/model-reviews?repository=acme/lib&commit=abc"), 400, "invalid_request");
        await AssertProblemAsync(await app.Client().GetAsync("/api/v1/model-reviews?repository=acme/lib&model=Bad%20Id"), 400, "invalid_request");
    }
}
