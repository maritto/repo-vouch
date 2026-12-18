using System.Text;
using System.Text.Json;
using RepoVouch.Core.Contracts;
using RepoVouch.Core.Domain;

namespace RepoVouch.Core.Review;

/// <summary>A validated and tidied review, ready to be stored as a report.</summary>
public sealed record ReviewResult(Verdict Verdict, string Summary, List<ReasonDto> Reasons);

/// <summary>Builds the browser URL of a file and line range at the reviewed commit (SM 5.1).</summary>
public delegate string? LocationUrlBuilder(string path, int? startLine, int? endLine);

/// <summary>The reviewer's output schema and its validation (SM 6.5).</summary>
public static class ReviewOutput
{
    public const int MaxSummary = 600;
    public const int MaxTitle = 120;
    public const int MaxExplanation = 1000;
    public const int MaxReasons = 20;
    public const int MaxLocations = 10;

    public static readonly string[] Categories =
    [
        "data_exfiltration", "remote_access", "remote_code_execution", "obfuscation", "destructive", "cryptomining", "prompt_injection", "other",
    ];

    /// <summary>The JSON schema of SM 6.5, given to the provider's structured-output feature.</summary>
    public const string JsonSchema = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["verdict", "summary", "reasons"],
          "properties": {
            "verdict": { "type": "string", "enum": ["safe", "scary", "unsafe"] },
            "summary": { "type": "string" },
            "reasons": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["level", "category", "title", "explanation", "locations"],
                "properties": {
                  "level": { "type": "string", "enum": ["scary", "unsafe"] },
                  "category": { "type": "string", "enum": ["data_exfiltration", "remote_access", "remote_code_execution", "obfuscation", "destructive", "cryptomining", "prompt_injection", "other"] },
                  "title": { "type": "string" },
                  "explanation": { "type": "string" },
                  "locations": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "additionalProperties": false,
                      "required": ["path", "startLine", "endLine"],
                      "properties": {
                        "path": { "type": "string" },
                        "startLine": { "anyOf": [{ "type": "integer" }, { "type": "null" }] },
                        "endLine": { "anyOf": [{ "type": "integer" }, { "type": "null" }] }
                      }
                    }
                  }
                }
              }
            }
          }
        }
        """;

    /// <summary>Outcome of <see cref="Validate"/>: either a result or a problem to tell the reviewer on the retry.</summary>
    public sealed record Validation(ReviewResult? Result, string? Problem)
    {
        public bool IsValid => Result is not null;
    }

    private sealed class InvalidOutput(string problem) : Exception(problem);

    private sealed record RawLocation(string Path, int? StartLine, int? EndLine);

    private sealed record RawReason(ReasonLevel Level, string Category, string Title, string Explanation, List<RawLocation> Locations);

    /// <summary>
    /// Checks the output (schema, verdict consistency, locations naming files of the snapshot) and tidies it. Problems never quote
    /// text from the output, because it is derived from untrusted repository content.
    /// </summary>
    public static Validation Validate(string? json, FileSelection snapshot, LocationUrlBuilder urlFor)
    {
        try
        {
            return new Validation(Parse(json, snapshot, urlFor), null);
        }
        catch (InvalidOutput ex)
        {
            return new Validation(null, ex.Message);
        }
    }

    private static ReviewResult Parse(string? json, FileSelection snapshot, LocationUrlBuilder urlFor)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidOutput("The answer was empty.");
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new InvalidOutput("The answer was not valid JSON.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            Object(root, "the answer", "verdict", "summary", "reasons");
            var verdict = Enum<Verdict>(root.GetProperty("verdict"), "verdict", "safe", "scary", "unsafe");
            var summary = Str(root.GetProperty("summary"), "summary");
            var reasonsEl = root.GetProperty("reasons");
            if (reasonsEl.ValueKind != JsonValueKind.Array) throw new InvalidOutput("\"reasons\" must be an array.");

            var reasons = new List<RawReason>();
            var n = 0;
            foreach (var r in reasonsEl.EnumerateArray())
            {
                n++;
                var where = $"reason {n}";
                Object(r, where, "level", "category", "title", "explanation", "locations");
                var level = Enum<ReasonLevel>(r.GetProperty("level"), where + " level", "scary", "unsafe");
                var category = Str(r.GetProperty("category"), where + " category");
                if (!Categories.Contains(category)) throw new InvalidOutput($"{where} has an unknown category.");
                var locationsEl = r.GetProperty("locations");
                if (locationsEl.ValueKind != JsonValueKind.Array) throw new InvalidOutput($"{where} locations must be an array.");
                var locations = new List<RawLocation>();
                foreach (var l in locationsEl.EnumerateArray())
                {
                    Object(l, where + " location", "path", "startLine", "endLine");
                    var path = Str(l.GetProperty("path"), where + " location path");
                    var start = Line(l.GetProperty("startLine"), where);
                    var end = Line(l.GetProperty("endLine"), where);
                    // Locations that name no file of the snapshot are dropped (SM 6.5 rule 3).
                    if (snapshot.Find(path) is not null) locations.Add(new RawLocation(path, start, end));
                }
                if (locations.Count == 0)
                    throw new InvalidOutput($"{where} has no location that names a file of the commit (exact path from the file list).");
                reasons.Add(new RawReason(level, category, Str(r.GetProperty("title"), where + " title"),
                    Str(r.GetProperty("explanation"), where + " explanation"), locations));
            }

            var expected = reasons.Count == 0 ? Verdict.Safe
                : reasons.Any(r => r.Level == ReasonLevel.Unsafe) ? Verdict.Unsafe : Verdict.Scary;
            if (verdict != expected)
                throw new InvalidOutput(
                    "The verdict must equal the highest level among the reasons (unsafe above scary), and be safe exactly when there are no reasons.");

            return new ReviewResult(verdict, Clean(summary, MaxSummary), Tidy(reasons, snapshot, urlFor));
        }
    }

    private static List<ReasonDto> Tidy(List<RawReason> reasons, FileSelection snapshot, LocationUrlBuilder urlFor) =>
        reasons
            .OrderBy(r => r.Level == ReasonLevel.Unsafe ? 0 : 1) // stable: keeps the reviewer's order within a level (SM 5.3)
            .Take(MaxReasons)
            .Select(r => new ReasonDto
            {
                Level = r.Level,
                Category = r.Category,
                Title = Clean(r.Title, MaxTitle),
                Explanation = Clean(r.Explanation, MaxExplanation),
                Locations = r.Locations.Take(MaxLocations).Select(l => TidyLocation(l, snapshot.Find(l.Path)!, urlFor)).ToList(),
            })
            .ToList();

    private static LocationDto TidyLocation(RawLocation l, SnapshotEntry file, LocationUrlBuilder urlFor)
    {
        int? start = l.StartLine, end = l.EndLine;
        if (start is null || file.Lines is not { } lines || start < 1 || start > lines)
        {
            start = null;
            end = null;
        }
        else
        {
            end = end is null || end < start ? start : Math.Min(end.Value, lines);
        }
        return new LocationDto { Path = l.Path, StartLine = start, EndLine = end, Url = urlFor(l.Path, start, end) };
    }

    /// <summary>Removes control characters other than \n and cuts to <paramref name="max"/> characters.</summary>
    public static string Clean(string s, int max)
    {
        var sb = new StringBuilder(Math.Min(s.Length, max));
        foreach (var c in s)
        {
            if (sb.Length >= max) break;
            if (c == '\n' || !char.IsControl(c)) sb.Append(c);
        }
        if (sb.Length > 0 && char.IsHighSurrogate(sb[^1])) sb.Length--;
        return sb.ToString();
    }

    private static void Object(JsonElement e, string what, params string[] required)
    {
        if (e.ValueKind != JsonValueKind.Object) throw new InvalidOutput($"{what} must be a JSON object.");
        foreach (var p in e.EnumerateObject())
            if (!required.Contains(p.Name)) throw new InvalidOutput($"{what} has a property that the schema does not allow.");
        foreach (var name in required)
            if (!e.TryGetProperty(name, out _)) throw new InvalidOutput($"{what} is missing \"{name}\".");
    }

    private static string Str(JsonElement e, string what) =>
        e.ValueKind == JsonValueKind.String ? e.GetString()! : throw new InvalidOutput($"{what} must be a string.");

    private static T Enum<T>(JsonElement e, string what, params string[] allowed) where T : struct, System.Enum
    {
        var s = e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        var index = s is null ? -1 : Array.IndexOf(allowed, s);
        if (index < 0) throw new InvalidOutput($"{what} has an unknown value.");
        return (T)(object)index;
    }

    private static int? Line(JsonElement e, string where) => e.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.Number when e.TryGetInt32(out var n) => n,
        _ => throw new InvalidOutput($"{where} has a line number that is neither an integer nor null."),
    };
}
