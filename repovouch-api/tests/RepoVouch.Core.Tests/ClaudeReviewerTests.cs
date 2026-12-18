using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RepoVouch.Core.Domain;
using RepoVouch.Core.Review;
using RepoVouch.Infrastructure.Configuration;
using RepoVouch.Infrastructure.Review;

namespace RepoVouch.Core.Tests;

/// <summary>The Anthropic reviewer against a fake HTTP endpoint: request shape, stop reasons and error mapping. No real API calls.</summary>
public class ClaudeReviewerTests : IDisposable
{
    private const string Key = "sk-ant-test-0123456789";
    private readonly TempSnapshot _snap = new();
    private readonly FakeAnthropic _api = new();
    private readonly ReviewRequest _request;

    public ClaudeReviewerTests()
    {
        _snap.Add("index.js", "console.log('hi');\n");
        _request = new ReviewRequest { RepositorySlug = "github.com/octocat/Hello-World", CommitSha = new string('a', 40), Files = _snap.Select() };
    }

    public void Dispose() => _snap.Dispose();

    private ClaudeRepositoryReviewer Reviewer(string effort = "high", string? key = Key)
    {
        var settings = RepoVouchSettings.Load(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ANTHROPIC_API_KEY"] = key,
            ["REPOVOUCH_LLM_EFFORT"] = effort,
        }).Build());
        return new ClaudeRepositoryReviewer(settings.DefaultModel, settings.CheckTimeoutSeconds, NullLogger<ClaudeRepositoryReviewer>.Instance,
            new HttpClient(_api), "https://anthropic.test",
            maxRetries: 0);
    }

    private const string SafeJson = """{"verdict":"safe","summary":"ok","reasons":[]}""";

    [Fact]
    public async Task Sends_one_streamed_request_with_the_documented_shape()
    {
        _api.Respond(FakeAnthropic.Stream("claude-opus-5-5", "end_turn", ("text", SafeJson)));

        var answer = await Reviewer(effort: "xhigh").ReviewAsync(_request, CancellationToken.None);

        Assert.Equal(new ReviewerAnswer(ReviewerAnswerKind.Answered, "claude-opus-5-5", SafeJson), answer);
        var (headers, body) = Assert.Single(_api.Requests);
        Assert.Equal("/v1/messages", headers.RequestUri!.AbsolutePath);
        Assert.Contains("server-side-fallback-2026-07-01", headers.Headers.GetValues("anthropic-beta").Single());
        Assert.Contains(headers.Headers, h => h.Value.Any(v => v.Contains(Key, StringComparison.Ordinal))); // the SDK sends the key
        Assert.Equal("claude-opus-5-5", (string?)body["model"]);
        Assert.True((bool)body["stream"]!);
        Assert.Equal(ClaudeRepositoryReviewer.MaxTokens, (int)body["max_tokens"]!);
        Assert.Equal("default", (string?)body["fallbacks"]);
        Assert.Equal("xhigh", (string?)body["output_config"]!["effort"]);
        Assert.Equal("json_schema", (string?)body["output_config"]!["format"]!["type"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(ReviewOutput.JsonSchema), body["output_config"]!["format"]!["schema"]));
        Assert.Equal(ReviewPrompt.SystemPrompt, (string?)body["system"]);
        var message = Assert.Single(body["messages"]!.AsArray())!;
        Assert.Equal("user", (string?)message["role"]);
        Assert.Contains("console.log('hi');", (string?)message["content"]);
        foreach (var absent in new[] { "thinking", "temperature", "top_p", "top_k", "tool_choice", "tools" })
            Assert.False(body.AsObject().ContainsKey(absent), absent);
    }

    [Fact]
    public async Task Retry_uses_the_larger_output_cap()
    {
        _api.Respond(FakeAnthropic.Stream("claude-opus-5-5", "end_turn", ("text", SafeJson)));
        await Reviewer().ReviewAsync(_request with { IsRetry = true, RetryNote = "cut off" }, CancellationToken.None);
        Assert.Equal(ClaudeRepositoryReviewer.RetryMaxTokens, (int)_api.Requests[0].Body["max_tokens"]!);
    }

    [Fact]
    public async Task Refusal_is_declined()
    {
        _api.Respond(FakeAnthropic.Stream("claude-opus-4-8", "refusal"));
        var answer = await Reviewer().ReviewAsync(_request, CancellationToken.None);
        Assert.Equal(ReviewerAnswerKind.Declined, answer.Kind);
    }

    [Fact]
    public async Task Max_tokens_is_cut_off()
    {
        _api.Respond(FakeAnthropic.Stream("claude-opus-5-5", "max_tokens", ("text", "{\"verdict\":\"sa")));
        var answer = await Reviewer().ReviewAsync(_request, CancellationToken.None);
        Assert.Equal(ReviewerAnswerKind.CutOff, answer.Kind);
    }

    [Fact]
    public async Task After_a_fallback_only_the_serving_models_text_counts_and_its_model_is_reported()
    {
        _api.Respond(FakeAnthropic.Stream("claude-opus-4-8", "end_turn",
            ("text", "{\"verdict\":\"unsa"), ("fallback", ""), ("text", SafeJson)));
        var answer = await Reviewer().ReviewAsync(_request, CancellationToken.None);
        Assert.Equal(ReviewerAnswerKind.Answered, answer.Kind);
        Assert.Equal("claude-opus-4-8", answer.Model);
        Assert.Equal(SafeJson, answer.Json);
    }

    [Theory]
    [InlineData(429, "rate_limit_error")]
    [InlineData(500, "api_error")]
    [InlineData(529, "overloaded_error")]
    public async Task Rate_limits_and_server_errors_are_upstream_unavailable_and_retried_by_the_worker(int status, string type)
    {
        _api.Respond(FakeAnthropic.Error(status, type));
        var ex = await Assert.ThrowsAsync<ReviewFailedException>(() => Reviewer().ReviewAsync(_request, CancellationToken.None));
        Assert.Equal(FailureCodes.UpstreamUnavailable, ex.FailureCode);
        Assert.True(ex.RetryInWorker);
    }

    [Theory]
    [InlineData(400, "invalid_request_error")]
    [InlineData(401, "authentication_error")]
    [InlineData(404, "not_found_error")]
    public async Task Rejected_requests_fail_without_retry_and_never_echo_the_key(int status, string type)
    {
        _api.Respond(FakeAnthropic.Error(status, type, $"bad key {Key}"));
        var ex = await Assert.ThrowsAsync<ReviewFailedException>(() => Reviewer().ReviewAsync(_request, CancellationToken.None));
        Assert.Equal(FailureCodes.InternalError, ex.FailureCode);
        Assert.False(ex.RetryInWorker);
        Assert.Contains($"HTTP {status}", ex.Message);
        Assert.DoesNotContain(Key, ex.Message);
    }

    [Fact]
    public async Task Network_errors_are_upstream_unavailable()
    {
        _api.Respond(_ => throw new HttpRequestException("connection refused"));
        var ex = await Assert.ThrowsAsync<ReviewFailedException>(() => Reviewer().ReviewAsync(_request, CancellationToken.None));
        Assert.Equal(FailureCodes.UpstreamUnavailable, ex.FailureCode);
        Assert.True(ex.RetryInWorker);
    }

    [Fact]
    public void Without_a_key_the_reviewer_is_not_configured()
    {
        Assert.False(Reviewer(key: null).IsConfigured);
        Assert.True(Reviewer().IsConfigured);
    }
}

/// <summary>Minimal stand-in for the Messages API: records requests and answers with scripted responses.</summary>
public sealed class FakeAnthropic : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();
    public List<(HttpRequestMessage Request, JsonNode Body)> Requests { get; } = [];

    public void Respond(Func<HttpRequestMessage, HttpResponseMessage> response) => _responses.Enqueue(response);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
        Requests.Add((request, body));
        return _responses.Dequeue()(request);
    }

    public static Func<HttpRequestMessage, HttpResponseMessage> Error(int status, string type, string message = "error") => _ =>
        new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { type = "error", error = new { type, message } }), Encoding.UTF8, "application/json"),
        };

    /// <summary>A server-sent event stream with the given content blocks ("text" or "fallback").</summary>
    public static Func<HttpRequestMessage, HttpResponseMessage> Stream(string model, string stopReason, params (string Type, string Text)[] blocks) => _ =>
    {
        var sb = new StringBuilder();
        void Event(string name, object data) =>
            sb.Append("event: ").Append(name).Append("\ndata: ").Append(JsonSerializer.Serialize(data)).Append("\n\n");

        Event("message_start", new
        {
            type = "message_start",
            message = new
            {
                id = "msg_test", type = "message", role = "assistant", model, content = Array.Empty<object>(), stop_reason = (string?)null,
                stop_sequence = (string?)null, usage = new { input_tokens = 100, output_tokens = 1 },
            },
        });
        for (var i = 0; i < blocks.Length; i++)
        {
            var (type, text) = blocks[i];
            object block = type == "fallback"
                ? new { type = "fallback", from = new { model = "claude-opus-5-5" }, to = new { model } }
                : new { type = "text", text = "" };
            Event("content_block_start", new { type = "content_block_start", index = i, content_block = block });
            if (type == "text") Event("content_block_delta", new { type = "content_block_delta", index = i, delta = new { type = "text_delta", text } });
            Event("content_block_stop", new { type = "content_block_stop", index = i });
        }
        Event("message_delta", new
        {
            type = "message_delta", delta = new { stop_reason = stopReason, stop_sequence = (string?)null }, usage = new { output_tokens = 10 },
        });
        Event("message_stop", new { type = "message_stop" });
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sb.ToString(), Encoding.UTF8, "text/event-stream") };
    };
}
