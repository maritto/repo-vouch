using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta;
using Anthropic.Models.Beta.Messages;
using Microsoft.Extensions.Logging;
using RepoVouch.Core.Domain;
using RepoVouch.Core.Review;
using RepoVouch.Infrastructure.Configuration;

namespace RepoVouch.Infrastructure.Review;

/// <summary>
/// Reference <see cref="IRepositoryReviewer"/>: one streamed Anthropic Messages API request per review (admin.md 5.3), with no tools,
/// structured output (SM 6.5) and server-side fallbacks for policy refusals.
/// </summary>
public sealed class ClaudeRepositoryReviewer : IRepositoryReviewer
{
    public const int MaxTokens = 64_000;
    public const int RetryMaxTokens = 128_000;

    private static readonly IReadOnlyDictionary<string, JsonElement> Schema =
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(ReviewOutput.JsonSchema)!;

    private readonly LlmModelConfig _model;
    private readonly ILogger<ClaudeRepositoryReviewer> _log;
    private readonly IAnthropicClient? _client;

    public ClaudeRepositoryReviewer(LlmModelConfig model, int timeoutSeconds, ILogger<ClaudeRepositoryReviewer> log)
        : this(model, timeoutSeconds, log, http: null, baseUrl: null, maxRetries: null)
    {
    }

    /// <summary>Test seam: a custom HTTP client and base URL, and the SDK's retry count.</summary>
    internal ClaudeRepositoryReviewer(LlmModelConfig model, int timeoutSeconds, ILogger<ClaudeRepositoryReviewer> log, HttpClient? http,
        string? baseUrl, int? maxRetries)
    {
        _model = model;
        _log = log;
        if (string.IsNullOrEmpty(model.ApiKey)) return;
        var client = new AnthropicClient { ApiKey = model.ApiKey, Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
        _client = http is null ? client : client.WithOptions(o => o with { HttpClient = http, BaseUrl = baseUrl ?? o.BaseUrl, MaxRetries = maxRetries ?? o.MaxRetries });
    }

    public bool IsConfigured => _client is not null;

    /// <summary>The request of one review: everything except the messages' text is fixed by configuration.</summary>
    public MessageCreateParams BuildParams(ReviewRequest request)
    {
        var token = ReviewPrompt.TokenFor(request);
        return new MessageCreateParams
        {
            Model = _model.Model,
            MaxTokens = request.IsRetry ? RetryMaxTokens : MaxTokens,
            // A policy refusal (for example the cyber classifier) is retried server-side on Anthropic's recommended model.
            Betas = [AnthropicBeta.ServerSideFallback2026_07_01],
            Fallbacks = new BetaFallbacksParam(new Default()),
            System = ReviewPrompt.SystemPrompt,
            Messages = [new BetaUserMessageParam { Content = ReviewPrompt.UserMessage(request, token) }],
            OutputConfig = new BetaOutputConfig
            {
                Effort = ParseEffort(_model.Effort ?? "high"),
                Format = new BetaJsonOutputFormat { Schema = Schema },
            },
        };
    }

    public async Task<ReviewerAnswer> ReviewAsync(ReviewRequest request, CancellationToken ct)
    {
        if (_client is null)
            throw new ReviewFailedException(FailureCodes.InternalError, "No LLM API key is configured on this server.");

        BetaMessage message;
        try
        {
            message = await _client.Beta.Messages.CreateStreaming(BuildParams(request), ct).Aggregate();
        }
        catch (Exception ex) when (Classify(ex) is { } failure)
        {
            _log.LogWarning("LLM review request to {ModelId} failed ({Code}, retry in worker: {Retry}): {Detail}", _model.Id, failure.FailureCode,
                failure.RetryInWorker, Scrub(ex.Message));
            throw failure;
        }

        var answer = Interpret(message);
        _log.LogInformation("LLM review for {ModelId} answered by {Model}: stop reason {StopReason}, {InputTokens} input and {OutputTokens} output tokens",
            _model.Id, message.Model.Raw(), message.StopReason?.Raw(), message.Usage.InputTokens, message.Usage.OutputTokens);
        return answer;
    }

    /// <summary>Maps the final message to an answer. Checks <c>stop_reason</c> before reading any content.</summary>
    public static ReviewerAnswer Interpret(BetaMessage message)
    {
        var model = message.Model.Raw();
        var stop = message.StopReason?.Raw();
        if (stop == "refusal") return new ReviewerAnswer(ReviewerAnswerKind.Declined, model);
        if (stop == "max_tokens") return new ReviewerAnswer(ReviewerAnswerKind.CutOff, model);

        // After a mid-stream fallback the declined attempt's partial text stays before the last fallback block: use only what follows it.
        var text = new StringBuilder();
        foreach (var block in message.Content)
        {
            if (block.TryPickFallback(out _)) text.Clear();
            else if (block.TryPickText(out var t)) text.Append(t.Text);
        }
        return new ReviewerAnswer(ReviewerAnswerKind.Answered, model, text.ToString());
    }

    /// <summary>
    /// Provider errors: rate limits, overload, server and network errors are transient (<c>upstream_unavailable</c>, retried by the worker);
    /// any other rejection (bad key, bad model, invalid request) is a configuration problem that retrying will not fix.
    /// </summary>
    public static ReviewFailedException? Classify(Exception ex) => ex switch
    {
        AnthropicRateLimitException or Anthropic5xxException or AnthropicIOException or AnthropicSseException =>
            new ReviewFailedException(FailureCodes.UpstreamUnavailable, "The LLM provider was unreachable, overloaded or rate-limited the server.",
                retryInWorker: true, ex),
        AnthropicApiException api =>
            new ReviewFailedException(FailureCodes.InternalError,
                $"The LLM provider rejected the review request ({Describe(api)}). The operator needs to check the server's LLM configuration.",
                retryInWorker: false, ex),
        _ => null,
    };

    private static string Describe(AnthropicApiException ex) => ex switch
    {
        AnthropicUnauthorizedException => "HTTP 401, authentication failed",
        AnthropicForbiddenException => "HTTP 403, permission denied",
        AnthropicNotFoundException => "HTTP 404, unknown model or endpoint",
        AnthropicBadRequestException => "HTTP 400, invalid request",
        _ => "HTTP error",
    };

    private string Scrub(string s) =>
        string.IsNullOrEmpty(_model.ApiKey) ? s : s.Replace(_model.ApiKey, "[redacted]", StringComparison.Ordinal);

    private static Effort ParseEffort(string effort) => effort switch
    {
        "low" => Effort.Low,
        "medium" => Effort.Medium,
        "xhigh" => Effort.Xhigh,
        "max" => Effort.Max,
        _ => Effort.High,
    };
}
