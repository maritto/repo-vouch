using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RepoVouch.Core.Domain;

namespace RepoVouch.Infrastructure.Configuration;

/// <summary>
/// One configured review model (admin.md 5.4). <see cref="ApiKey"/> is resolved from the environment variable named by
/// <see cref="ApiKeyEnv"/>; it is never logged, published or stored. A class rather than a record, so that the default
/// <c>ToString</c> cannot print the key.
/// </summary>
public sealed class LlmModelConfig
{
    public required string Id { get; init; }
    /// <summary><see cref="ModelProviders"/> value.</summary>
    public required string Provider { get; init; }
    public required string Model { get; init; }
    /// <summary>OpenAI-compatible only: base URL of the API, without trailing slash.</summary>
    public string? BaseUrl { get; init; }
    public string? ApiKeyEnv { get; init; }
    public string? ApiKey { get; init; }
    /// <summary>Anthropic: low..max (always set). OpenAI-compatible: low, medium, high or null (not sent).</summary>
    public string? Effort { get; init; }
    public required long InputBudgetTokens { get; init; }
    public required bool IsDefault { get; init; }
}

/// <summary>Reads and validates the models file named by <c>REPOVOUCH_LLM_MODELS_FILE</c> (admin.md 5.4).</summary>
public static partial class LlmModelsFile
{
    public const int MaxModels = 20;
    public const int MaxModelNameLength = 200;
    public const long MinInputBudget = 1_000;

    private static readonly string[] AnthropicEfforts = ["low", "medium", "high", "xhigh", "max"];
    private static readonly string[] OpenAiEfforts = ["low", "medium", "high"];
    private static readonly string[] Properties = ["id", "provider", "model", "base_url", "api_key_env", "effort", "input_budget_tokens", "default"];

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$")]
    public static partial Regex ModelIdFormat();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex EnvNameFormat();

    public static bool IsValidModelId(string? id) => id is not null && ModelIdFormat().IsMatch(id);

    /// <summary>Model ID of the implicit model defined by REPOVOUCH_LLM_MODEL (admin.md 5.3).</summary>
    public static string DeriveId(string model)
    {
        var sb = new StringBuilder();
        foreach (var c in model.Trim().ToLowerInvariant())
            sb.Append(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-' ? c : '-');
        var id = sb.ToString().TrimStart('.', '_', '-');
        if (id.Length > 64) id = id[..64];
        return id.Length == 0 ? "default" : id;
    }

    public static List<LlmModelConfig> Load(string path, Func<string, string?> env, long defaultInputBudget)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw Error(path, $"cannot be read ({ex.GetType().Name}).");
        }
        return Parse(text, path, env, defaultInputBudget);
    }

    public static List<LlmModelConfig> Parse(string json, string path, Func<string, string?> env, long defaultInputBudget)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            throw Error(path, $"is not valid JSON (line {ex.LineNumber + 1}).");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("models", out var list) || list.ValueKind != JsonValueKind.Array)
                throw Error(path, "must be a JSON object with a \"models\" array.");
            foreach (var p in root.EnumerateObject())
                if (p.Name != "models") throw Error(path, $"has an unknown top-level property \"{Short(p.Name)}\".");
            var count = list.GetArrayLength();
            if (count == 0) throw Error(path, "defines no models.");
            if (count > MaxModels) throw Error(path, $"defines more than {MaxModels} models.");

            var models = new List<LlmModelConfig>();
            var n = 0;
            foreach (var m in list.EnumerateArray())
            {
                n++;
                models.Add(ParseModel(m, n, path, env, defaultInputBudget));
            }

            var duplicate = models.GroupBy(m => m.Id).FirstOrDefault(g => g.Count() > 1);
            if (duplicate is not null) throw Error(path, $"defines the model id '{duplicate.Key}' more than once.");
            var defaults = models.Count(m => m.IsDefault);
            if (defaults != 1)
                throw Error(path, defaults == 0
                    ? "has no default model: set \"default\": true on exactly one model."
                    : "has more than one default model: set \"default\": true on exactly one model.");
            return models;
        }
    }

    private static LlmModelConfig ParseModel(JsonElement m, int n, string path, Func<string, string?> env, long defaultInputBudget)
    {
        var where = $"model {n}";
        if (m.ValueKind != JsonValueKind.Object) throw Error(path, $"{where} must be a JSON object.");
        foreach (var p in m.EnumerateObject())
            if (!Properties.Contains(p.Name)) throw Error(path, $"{where} has an unknown property \"{Short(p.Name)}\".");

        var id = RequiredString(m, "id", where, path);
        if (!IsValidModelId(id)) throw Error(path, $"{where}: id must match ^[a-z0-9][a-z0-9._-]{{0,63}}$.");
        where = $"model '{id}'";

        var provider = RequiredString(m, "provider", where, path);
        if (provider is not (ModelProviders.Anthropic or ModelProviders.OpenAiCompatible))
            throw Error(path, $"{where}: provider must be \"anthropic\" or \"openai_compatible\".");
        var openAi = provider == ModelProviders.OpenAiCompatible;

        var model = RequiredString(m, "model", where, path);
        if (model.Length > MaxModelNameLength || model.Any(char.IsControl))
            throw Error(path, $"{where}: model must be at most {MaxModelNameLength} characters without control characters.");

        var baseUrl = OptionalString(m, "base_url", where, path);
        if (openAi)
        {
            if (baseUrl is null) throw Error(path, $"{where}: base_url is required for provider openai_compatible.");
            baseUrl = ValidateBaseUrl(baseUrl, where, path);
        }
        else if (baseUrl is not null)
        {
            throw Error(path, $"{where}: base_url is only allowed for provider openai_compatible.");
        }

        var keyEnv = OptionalString(m, "api_key_env", where, path);
        string? key = null;
        if (keyEnv is null)
        {
            if (!openAi) throw Error(path, $"{where}: api_key_env is required for provider anthropic.");
        }
        else
        {
            if (!EnvNameFormat().IsMatch(keyEnv))
                throw Error(path, $"{where}: api_key_env must be the name of an environment variable, not a key.");
            key = env(keyEnv);
            if (string.IsNullOrWhiteSpace(key)) throw Error(path, $"{where}: the environment variable {keyEnv} (api_key_env) is not set.");
            key = key.Trim();
        }

        var effort = OptionalString(m, "effort", where, path)?.ToLowerInvariant();
        var allowed = openAi ? OpenAiEfforts : AnthropicEfforts;
        if (effort is not null && !allowed.Contains(effort))
            throw Error(path, $"{where}: effort must be one of {string.Join(", ", allowed)} for provider {provider}.");
        if (!openAi) effort ??= "high";

        var budget = defaultInputBudget;
        if (m.TryGetProperty("input_budget_tokens", out var b) && b.ValueKind != JsonValueKind.Null)
        {
            if (b.ValueKind != JsonValueKind.Number || !b.TryGetInt64(out budget) || budget < MinInputBudget)
                throw Error(path, $"{where}: input_budget_tokens must be an integer of at least {MinInputBudget}.");
        }

        var isDefault = false;
        if (m.TryGetProperty("default", out var d) && d.ValueKind != JsonValueKind.Null)
        {
            if (d.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Error(path, $"{where}: default must be true or false.");
            isDefault = d.GetBoolean();
        }

        return new LlmModelConfig
        {
            Id = id, Provider = provider, Model = model, BaseUrl = baseUrl, ApiKeyEnv = keyEnv, ApiKey = key, Effort = effort,
            InputBudgetTokens = budget, IsDefault = isDefault,
        };
    }

    /// <summary>Absolute http(s) URL without credentials, query or fragment (admin.md 5.4). Returned without trailing slash.</summary>
    private static string ValidateBaseUrl(string value, string where, string path)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw Error(path, $"{where}: base_url must be an absolute https:// or http:// URL.");
        if (!string.IsNullOrEmpty(uri.UserInfo)) throw Error(path, $"{where}: base_url must not contain a user name or password.");
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || value.Contains('?') || value.Contains('#'))
            throw Error(path, $"{where}: base_url must not contain a query or fragment.");
        return value.TrimEnd('/');
    }

    private static string RequiredString(JsonElement m, string name, string where, string path) =>
        OptionalString(m, name, where, path) ?? throw Error(path, $"{where}: {name} is required.");

    private static string? OptionalString(JsonElement m, string name, string where, string path)
    {
        if (!m.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.String) throw Error(path, $"{where}: {name} must be a string.");
        var s = v.GetString()!.Trim();
        return s.Length == 0 ? null : s;
    }

    private static string Short(string s) => s.Length <= 40 ? s : s[..40] + "...";

    private static InvalidOperationException Error(string path, string message) =>
        new($"REPOVOUCH_LLM_MODELS_FILE ({path}) {message}");
}
