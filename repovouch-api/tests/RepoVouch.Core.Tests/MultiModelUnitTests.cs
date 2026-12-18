using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RepoVouch.Core.Domain;
using RepoVouch.Core.Review;
using RepoVouch.Infrastructure.Configuration;
using RepoVouch.Infrastructure.Review;

namespace RepoVouch.Core.Tests;

/// <summary>The majority vote of SM 6.8.</summary>
public class VoteTests
{
    [Theory]
    [InlineData("safe", "safe")]
    [InlineData("unsafe", "unsafe")]
    [InlineData("safe,scary,scary", "scary")]
    [InlineData("safe,safe,unsafe", "safe")]
    [InlineData("safe,unsafe", "unsafe")] // tie: the more severe verdict
    [InlineData("safe,scary", "scary")]
    [InlineData("scary,unsafe", "unsafe")]
    [InlineData("safe,scary,unsafe", "unsafe")]
    [InlineData("safe,safe,scary,scary,unsafe", "scary")]
    public void Majority_with_ties_to_the_more_severe_verdict(string votes, string expected)
    {
        var verdicts = votes.Split(',').Select(v => Enum.Parse<Verdict>(v, ignoreCase: true));
        Assert.Equal(Enum.Parse<Verdict>(expected, ignoreCase: true), Vote.Majority(verdicts));
    }

    [Fact]
    public void No_votes_is_an_error() => Assert.Throws<ArgumentException>(() => Vote.Majority([]));
}

/// <summary>The models file and the implicit model of admin.md 5.3/5.4.</summary>
public class LlmModelsConfigTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "repovouch-tests", "models-" + Guid.NewGuid().ToString("N"));

    public LlmModelsConfigTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private const string Valid = """
        {
          // comments and trailing commas are allowed
          "models": [
            { "id": "claude-opus-5-5", "provider": "anthropic", "model": "claude-opus-5-5", "api_key_env": "TEST_ANTHROPIC_KEY", "effort": "xhigh", "default": true },
            { "id": "gpt-5", "provider": "openai_compatible", "model": "gpt-5", "base_url": "https://api.openai.test/v1/", "api_key_env": "TEST_OPENAI_KEY", "input_budget_tokens": 300000 },
            { "id": "local", "provider": "openai_compatible", "model": "llama-4", "base_url": "http://llm.internal:8000/v1", "effort": "low", },
          ],
        }
        """;

    private RepoVouchSettings Load(string json, Dictionary<string, string?>? extra = null)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        var values = new Dictionary<string, string?>
        {
            ["REPOVOUCH_LLM_MODELS_FILE"] = path,
            ["TEST_ANTHROPIC_KEY"] = "sk-ant-secret",
            ["TEST_OPENAI_KEY"] = "sk-openai-secret",
        };
        foreach (var (k, v) in extra ?? []) values[k] = v;
        return RepoVouchSettings.Load(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    [Fact]
    public void Valid_file_defines_the_models()
    {
        var s = Load(Valid, new() { ["REPOVOUCH_LLM_INPUT_BUDGET_TOKENS"] = "500000" });
        Assert.Equal(["claude-opus-5-5", "gpt-5", "local"], s.LlmModels.Select(m => m.Id));
        Assert.Equal("claude-opus-5-5", s.DefaultModel.Id);
        var claude = s.LlmModels[0];
        Assert.Equal(("anthropic", "sk-ant-secret", "xhigh", 500_000L), (claude.Provider, claude.ApiKey, claude.Effort, claude.InputBudgetTokens));
        var gpt = s.LlmModels[1];
        Assert.Equal(("https://api.openai.test/v1", "sk-openai-secret", null, 300_000L), (gpt.BaseUrl, gpt.ApiKey, gpt.Effort, gpt.InputBudgetTokens));
        var local = s.LlmModels[2];
        Assert.Null(local.ApiKey);
        Assert.Equal("low", local.Effort);
        Assert.False(local.IsDefault);
        Assert.DoesNotContain("secret", claude.ToString());
    }

    [Theory]
    [InlineData("not json", "not valid JSON")]
    [InlineData("""{ "models": [] }""", "defines no models")]
    [InlineData("""{ "models": [ { "id": "a", "provider": "anthropic", "model": "m", "api_key_env": "TEST_ANTHROPIC_KEY", "default": true }, { "id": "a", "provider": "anthropic", "model": "m", "api_key_env": "TEST_ANTHROPIC_KEY" } ] }""", "more than once")]
    [InlineData("""{ "models": [ { "id": "a", "provider": "anthropic", "model": "m", "api_key_env": "TEST_ANTHROPIC_KEY" } ] }""", "no default model")]
    [InlineData("""{ "models": [ { "id": "a", "provider": "anthropic", "model": "m", "api_key_env": "TEST_ANTHROPIC_KEY", "default": true }, { "id": "b", "provider": "anthropic", "model": "m", "api_key_env": "TEST_ANTHROPIC_KEY", "default": true } ] }""", "more than one default")]
    [InlineData("""{ "models": [ { "id": "a", "provider": "anthropic", "model": "m", "api_key_env": "MISSING_KEY_VAR", "default": true } ] }""", "MISSING_KEY_VAR")]
    [InlineData("""{ "models": [ { "id": "a", "provider": "anthropic", "model": "m", "default": true } ] }""", "api_key_env is required")]
    [InlineData("""{ "models": [ { "id": "a", "provider": "anthropic", "model": "m", "api_key_env": "sk-ant-literal-key!", "default": true } ] }""", "name of an environment variable")]
    [InlineData("""{ "models": [ { "id": "a", "provider": "anthropic", "model": "m", "api_key_env": "TEST_ANTHROPIC_KEY", "base_url": "https://x.test", "default": true } ] }""", "only allowed for provider openai_compatible")]
    [InlineData("""{ "models": [ { "id": "a", "provider": "openai_compatible", "model": "m", "default": true } ] }""", "base_url is required")]
    [InlineData("""{ "models": [ { "id": "a", "provider": "openai_compatible", "model": "m", "base_url": "https://user:pw@x.test/v1", "default": true } ] }""", "user name or password")]
    [InlineData("""{ "models": [ { "id": "a", "provider": "openai_compatible", "model": "m", "base_url": "ftp://x.test/v1", "default": true } ] }""", "https:// or http://")]
    [InlineData("""{ "models": [ { "id": "a", "provider": "openai_compatible", "model": "m", "base_url": "https://x.test/v1?key=1", "default": true } ] }""", "query or fragment")]
    [InlineData("""{ "models": [ { "id": "a", "provider": "openai_compatible", "model": "m", "base_url": "not a url", "default": true } ] }""", "absolute")]
    [InlineData("""{ "models": [ { "id": "Bad ID", "provider": "anthropic", "model": "m", "api_key_env": "TEST_ANTHROPIC_KEY", "default": true } ] }""", "id must match")]
    [InlineData("""{ "models": [ { "id": "a", "provider": "gemini", "model": "m", "default": true } ] }""", "provider must be")]
    [InlineData("""{ "models": [ { "id": "a", "provider": "anthropic", "model": "m", "api_key_env": "TEST_ANTHROPIC_KEY", "default": true, "api_key": "x" } ] }""", "unknown property")]
    [InlineData("""{ "models": [ { "id": "a", "provider": "openai_compatible", "model": "m", "base_url": "https://x.test", "effort": "max", "default": true } ] }""", "effort must be")]
    [InlineData("""{ "models": [ { "id": "a", "provider": "anthropic", "model": "m", "api_key_env": "TEST_ANTHROPIC_KEY", "input_budget_tokens": 10, "default": true } ] }""", "input_budget_tokens")]
    public void Invalid_files_prevent_startup_with_a_clear_error(string json, string expected)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Load(json));
        Assert.Contains("REPOVOUCH_LLM_MODELS_FILE", ex.Message);
        Assert.Contains(expected, ex.Message);
        Assert.DoesNotContain("secret", ex.Message);
    }

    [Fact]
    public void Missing_file_prevents_startup() =>
        Assert.Throws<InvalidOperationException>(() => RepoVouchSettings.Load(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["REPOVOUCH_LLM_MODELS_FILE"] = Path.Combine(_dir, "missing.json") }).Build()));

    [Fact]
    public void Without_a_file_the_legacy_variables_define_one_default_model()
    {
        var s = RepoVouchSettings.Load(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ANTHROPIC_API_KEY"] = "sk-ant-x", ["REPOVOUCH_LLM_MODEL"] = "Claude/Sonnet 5", ["REPOVOUCH_LLM_EFFORT"] = "max",
            ["REPOVOUCH_LLM_INPUT_BUDGET_TOKENS"] = "200000",
        }).Build());
        var m = Assert.Single(s.LlmModels);
        Assert.Equal(("claude-sonnet-5", "anthropic", "Claude/Sonnet 5", "sk-ant-x", "max", 200_000L, true),
            (m.Id, m.Provider, m.Model, m.ApiKey, m.Effort, m.InputBudgetTokens, m.IsDefault));

        var plain = Assert.Single(RepoVouchSettings.Load(new ConfigurationBuilder().Build()).LlmModels);
        Assert.Equal("claude-opus-5-5", plain.Id);
        Assert.Null(plain.ApiKey);
    }

    [Theory]
    [InlineData("claude-opus-5-5", "claude-opus-5-5")]
    [InlineData("GPT-4.1", "gpt-4.1")]
    [InlineData("meta-llama/Llama 3", "meta-llama-llama-3")]
    [InlineData("--x", "x")]
    [InlineData("", "default")]
    public void Implicit_model_ids_are_derived_from_the_model_name(string model, string id)
    {
        Assert.Equal(id, LlmModelsFile.DeriveId(model));
        Assert.True(LlmModelsFile.IsValidModelId(LlmModelsFile.DeriveId(model)));
    }
}

/// <summary>The OpenAI-compatible reviewer against a fake HTTP endpoint. No real API calls.</summary>
public class OpenAiCompatibleReviewerTests : IDisposable
{
    private const string Key = "sk-openai-test-0123456789";
    private const string SafeJson = """{"verdict":"safe","summary":"ok","reasons":[]}""";
    private readonly TempSnapshot _snap = new();
    private readonly FakeChat _api = new();
    private readonly ReviewRequest _request;

    public OpenAiCompatibleReviewerTests()
    {
        _snap.Add("index.js", "console.log('hi');\n");
        _request = new ReviewRequest { RepositorySlug = "github.com/octocat/Hello-World", CommitSha = new string('a', 40), Files = _snap.Select() };
    }

    public void Dispose() => _snap.Dispose();

    private OpenAiCompatibleReviewer Reviewer(string? key = Key, string? effort = null) =>
        new(new LlmModelConfig
        {
            Id = "gpt-5", Provider = ModelProviders.OpenAiCompatible, Model = "gpt-5", BaseUrl = "https://llm.test/v1", ApiKey = key,
            ApiKeyEnv = key is null ? null : "OPENAI_API_KEY", Effort = effort, InputBudgetTokens = 750_000, IsDefault = false,
        }, new HttpClient(_api), NullLogger<OpenAiCompatibleReviewer>.Instance);

    private static string Completion(string? content, string finish = "stop", string model = "gpt-5-2026-08-01", string? refusal = null) =>
        new JsonObject
        {
            ["id"] = "chatcmpl-1",
            ["model"] = model,
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["index"] = 0, ["finish_reason"] = finish,
                    ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = content, ["refusal"] = refusal },
                },
            },
        }.ToJsonString();

    [Fact]
    public async Task Sends_one_chat_completion_with_the_documented_shape()
    {
        _api.Respond(HttpStatusCode.OK, Completion(SafeJson));
        var answer = await Reviewer(effort: "high").ReviewAsync(_request, CancellationToken.None);

        Assert.Equal(new ReviewerAnswer(ReviewerAnswerKind.Answered, "gpt-5-2026-08-01", SafeJson), answer);
        var (req, body) = Assert.Single(_api.Requests);
        Assert.Equal("https://llm.test/v1/chat/completions", req.RequestUri!.ToString());
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal($"Bearer {Key}", req.Headers.Authorization!.ToString());
        Assert.Equal("gpt-5", (string?)body["model"]);
        Assert.Equal("high", (string?)body["reasoning_effort"]);
        var messages = body["messages"]!.AsArray();
        Assert.Equal(["system", "user"], messages.Select(m => (string)m!["role"]!));
        Assert.Equal(ReviewPrompt.SystemPrompt, (string?)messages[0]!["content"]);
        Assert.Contains("console.log('hi');", (string?)messages[1]!["content"]);
        Assert.Equal("json_schema", (string?)body["response_format"]!["type"]);
        Assert.True((bool)body["response_format"]!["json_schema"]!["strict"]!);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(ReviewOutput.JsonSchema), body["response_format"]!["json_schema"]!["schema"]));
        foreach (var absent in new[] { "tools", "temperature", "top_p", "stream", "max_tokens" })
            Assert.False(body.AsObject().ContainsKey(absent), absent);
    }

    [Fact]
    public async Task Without_a_key_no_authorization_header_and_no_effort_is_sent()
    {
        _api.Respond(HttpStatusCode.OK, Completion(SafeJson));
        await Reviewer(key: null).ReviewAsync(_request, CancellationToken.None);
        var (req, body) = Assert.Single(_api.Requests);
        Assert.Null(req.Headers.Authorization);
        Assert.False(body.AsObject().ContainsKey("reasoning_effort"));
    }

    [Fact]
    public void Interprets_stop_reasons_refusals_and_fences()
    {
        Assert.Equal(ReviewerAnswerKind.CutOff, OpenAiCompatibleReviewer.Interpret(Completion("{\"verd", "length"), "m").Kind);
        Assert.Equal(ReviewerAnswerKind.Declined, OpenAiCompatibleReviewer.Interpret(Completion(null, "content_filter"), "m").Kind);
        Assert.Equal(ReviewerAnswerKind.Declined, OpenAiCompatibleReviewer.Interpret(Completion(null, refusal: "I can't help with that."), "m").Kind);
        Assert.Equal(SafeJson, OpenAiCompatibleReviewer.Interpret(Completion("```json\n" + SafeJson + "\n```"), "m").Json);
        Assert.Equal("m", OpenAiCompatibleReviewer.Interpret("""{"choices":[{"finish_reason":"stop","message":{"content":"x"}}]}""", "m").Model);
    }

    [Theory]
    [InlineData("<html>bad gateway</html>")]
    [InlineData("{}")]
    [InlineData("""{"choices":[]}""")]
    [InlineData("""{"choices":[{"message":{"content":42}}]}""")]
    [InlineData("[1,2]")]
    [InlineData("")]
    public void Malformed_responses_are_answers_without_json(string body)
    {
        var answer = OpenAiCompatibleReviewer.Interpret(body, "gpt-5");
        Assert.Equal(ReviewerAnswerKind.Answered, answer.Kind);
        Assert.Null(answer.Json);
    }

    [Fact]
    public async Task Malformed_output_twice_fails_that_review_with_review_invalid()
    {
        _api.Respond(HttpStatusCode.OK, "not json at all");
        _api.Respond(HttpStatusCode.OK, Completion("I think it is safe."));
        var ex = await Assert.ThrowsAsync<ReviewFailedException>(() =>
            new ReviewRunner(Reviewer()).RunAsync(_request, (_, _, _) => null, CancellationToken.None));
        Assert.Equal(FailureCodes.ReviewInvalid, ex.FailureCode);
        Assert.Equal("gpt-5-2026-08-01", ex.Model);
        Assert.Equal(2, _api.Requests.Count);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(408)]
    public async Task Rate_limits_and_server_errors_are_upstream_unavailable(int status)
    {
        _api.Respond((HttpStatusCode)status, "{}");
        var ex = await Assert.ThrowsAsync<ReviewFailedException>(() => Reviewer().ReviewAsync(_request, CancellationToken.None));
        Assert.Equal(FailureCodes.UpstreamUnavailable, ex.FailureCode);
        Assert.True(ex.RetryInWorker);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(404)]
    public async Task Rejections_fail_without_retry_and_never_echo_the_key_or_body(int status)
    {
        _api.Respond((HttpStatusCode)status, "{\"error\":{\"message\":\"bad key " + Key + "\"}}");
        var ex = await Assert.ThrowsAsync<ReviewFailedException>(() => Reviewer().ReviewAsync(_request, CancellationToken.None));
        Assert.Equal(FailureCodes.InternalError, ex.FailureCode);
        Assert.False(ex.RetryInWorker);
        Assert.Contains($"HTTP {status}", ex.Message);
        Assert.DoesNotContain(Key, ex.Message);
        Assert.DoesNotContain("llm.test", ex.Message);
    }

    [Fact]
    public async Task Network_errors_are_upstream_unavailable()
    {
        _api.Throw(new HttpRequestException("connection refused to llm.test"));
        var ex = await Assert.ThrowsAsync<ReviewFailedException>(() => Reviewer().ReviewAsync(_request, CancellationToken.None));
        Assert.Equal(FailureCodes.UpstreamUnavailable, ex.FailureCode);
        Assert.DoesNotContain("llm.test", ex.Message);
    }

    private sealed class FakeChat : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();
        public List<(HttpRequestMessage Request, JsonNode Body)> Requests { get; } = [];

        public void Respond(HttpStatusCode status, string body) =>
            _responses.Enqueue(() => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

        public void Throw(Exception ex) => _responses.Enqueue(() => throw ex);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request, JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!));
            return _responses.Dequeue()();
        }
    }
}
