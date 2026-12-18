using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RepoVouch.Core.Domain;
using RepoVouch.Core.Review;
using RepoVouch.Infrastructure.Configuration;

namespace RepoVouch.Infrastructure.Review;

/// <summary>
/// <see cref="IRepositoryReviewer"/> for any OpenAI-compatible chat-completions API (admin.md 5.4): one non-streamed request per review,
/// no tools, structured output with the schema of SM 6.5. Malformed responses are invalid answers (retried once by the runner, then
/// <c>review_invalid</c>), never exceptions. The key, the base URL and response bodies are never logged.
/// </summary>
public sealed class OpenAiCompatibleReviewer(LlmModelConfig model, HttpClient http, ILogger<OpenAiCompatibleReviewer> log) : IRepositoryReviewer
{
    public const string SchemaName = "repovouch_review";

    /// <summary>Longest model name taken from a response; it is provider output and is stored and shown.</summary>
    public const int MaxModelName = 200;

    private static readonly JsonNode Schema = JsonNode.Parse(ReviewOutput.JsonSchema)!;

    /// <summary>Keys are validated at startup; a model without <c>api_key_env</c> is called without a key.</summary>
    public bool IsConfigured => true;

    public Uri Endpoint => new(model.BaseUrl + "/chat/completions");

    /// <summary>The request body of one review: everything except the messages' text is fixed by configuration.</summary>
    public JsonObject BuildBody(ReviewRequest request)
    {
        var token = ReviewPrompt.TokenFor(request);
        var body = new JsonObject
        {
            ["model"] = model.Model,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = ReviewPrompt.SystemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = ReviewPrompt.UserMessage(request, token) },
            },
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = SchemaName, ["strict"] = true, ["schema"] = Schema.DeepClone() },
            },
        };
        if (model.Effort is { } effort) body["reasoning_effort"] = effort;
        return body;
    }

    public async Task<ReviewerAnswer> ReviewAsync(ReviewRequest request, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(BuildBody(request).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrEmpty(model.ApiKey)) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", model.ApiKey);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, HttpCompletionOption.ResponseContentRead, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            // HttpRequestException messages can name the host; the exception type is enough for the log.
            log.LogWarning("LLM review request to {ModelId} failed: {Error} (network error or timeout)", model.Id, ex.GetType().Name);
            throw Unavailable();
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (status is < 200 or > 299)
            {
                var transient = status is 408 or 429 or >= 500;
                log.LogWarning("LLM review request to {ModelId} was rejected with HTTP {Status} (retry in worker: {Retry})", model.Id, status, transient);
                if (transient) throw Unavailable();
                throw new ReviewFailedException(FailureCodes.InternalError,
                    $"The LLM provider of model '{model.Id}' rejected the review request (HTTP {status}). The operator needs to check the server's LLM configuration.");
            }

            string body;
            try
            {
                body = await response.Content.ReadAsStringAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                log.LogWarning("LLM review response from {ModelId} could not be read: {Error}", model.Id, ex.GetType().Name);
                throw Unavailable();
            }

            var answer = Interpret(body, model.Model);
            log.LogInformation("LLM review for {ModelId} answered by {Model}: {Kind}", model.Id, answer.Model, answer.Kind);
            return answer;
        }
    }

    private static ReviewFailedException Unavailable() =>
        new(FailureCodes.UpstreamUnavailable, "The LLM provider was unreachable, overloaded or rate-limited the server.", retryInWorker: true);

    /// <summary>
    /// Maps a chat-completions response body to an answer. Checks <c>finish_reason</c> and <c>refusal</c> before the content. Anything that
    /// is not a well-formed response becomes an answer without JSON, which fails validation like any other invalid answer.
    /// </summary>
    public static ReviewerAnswer Interpret(string? body, string configuredModel)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body ?? "");
        }
        catch (JsonException)
        {
            return new ReviewerAnswer(ReviewerAnswerKind.Answered, configuredModel);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new ReviewerAnswer(ReviewerAnswerKind.Answered, configuredModel);

            var answeredBy = configuredModel;
            if (root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String)
            {
                var name = ReviewOutput.Clean(m.GetString()!.Trim(), MaxModelName);
                if (name.Length > 0) answeredBy = name;
            }

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0 ||
                choices[0].ValueKind != JsonValueKind.Object)
                return new ReviewerAnswer(ReviewerAnswerKind.Answered, answeredBy);

            var choice = choices[0];
            var finish = choice.TryGetProperty("finish_reason", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
            if (finish == "length") return new ReviewerAnswer(ReviewerAnswerKind.CutOff, answeredBy);
            if (finish == "content_filter") return new ReviewerAnswer(ReviewerAnswerKind.Declined, answeredBy);

            if (!choice.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
                return new ReviewerAnswer(ReviewerAnswerKind.Answered, answeredBy);
            if (msg.TryGetProperty("refusal", out var refusal) && refusal.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(refusal.GetString()))
                return new ReviewerAnswer(ReviewerAnswerKind.Declined, answeredBy);

            var content = msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            return new ReviewerAnswer(ReviewerAnswerKind.Answered, answeredBy, content is null ? null : StripFence(content));
        }
    }

    /// <summary>Tolerates one Markdown code fence around the JSON (```json ... ```), which some models add despite the schema.</summary>
    public static string StripFence(string content)
    {
        var t = content.Trim();
        if (!t.StartsWith("```", StringComparison.Ordinal) || !t.EndsWith("```", StringComparison.Ordinal) || t.Length < 6) return content;
        var firstNewline = t.IndexOf('\n');
        if (firstNewline < 0) return content;
        var info = t[3..firstNewline].Trim();
        if (info.Length > 0 && !info.Equals("json", StringComparison.OrdinalIgnoreCase)) return content;
        return t[(firstNewline + 1)..^3].Trim();
    }
}
