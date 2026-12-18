namespace RepoVouch.Core.Domain;

/// <summary>Stable problem codes (SM 10.3). Open enum.</summary>
public static class ProblemCodes
{
    public const string InvalidRequest = "invalid_request";
    public const string InvalidRepository = "invalid_repository";
    public const string InvalidRef = "invalid_ref";
    public const string UnknownModel = "unknown_model";
    public const string Unauthorized = "unauthorized";
    public const string Forbidden = "forbidden";
    public const string AnonymousSubmissionDisabled = "anonymous_submission_disabled";
    public const string ChallengeRequired = "challenge_required";
    public const string ChallengeInvalid = "challenge_invalid";
    public const string NotFound = "not_found";
    public const string Conflict = "conflict";
    public const string UnsupportedHost = "unsupported_host";
    public const string RateLimited = "rate_limited";
    public const string InternalError = "internal_error";
    public const string QueueFull = "queue_full";
    public const string ChecksUnavailable = "checks_unavailable";
    public const string ServiceUnavailable = "service_unavailable";

    public static int StatusFor(string code) => code switch
    {
        InvalidRequest or InvalidRepository or InvalidRef or UnknownModel => 400,
        Unauthorized => 401,
        Forbidden or AnonymousSubmissionDisabled or ChallengeRequired or ChallengeInvalid => 403,
        NotFound => 404,
        Conflict => 409,
        UnsupportedHost => 422,
        RateLimited => 429,
        QueueFull or ChecksUnavailable or ServiceUnavailable => 503,
        _ => 500,
    };

    public static string TitleFor(string code) => code switch
    {
        InvalidRequest => "Invalid request",
        InvalidRepository => "Invalid repository",
        InvalidRef => "Invalid ref",
        UnknownModel => "Unknown model",
        Unauthorized => "Unauthorized",
        Forbidden => "Forbidden",
        AnonymousSubmissionDisabled => "Anonymous submission disabled",
        ChallengeRequired => "Proof of work required",
        ChallengeInvalid => "Proof of work invalid",
        NotFound => "Not found",
        Conflict => "Conflict",
        UnsupportedHost => "Unsupported host",
        RateLimited => "Rate limit exceeded",
        QueueFull => "Queue full",
        ChecksUnavailable => "Checks unavailable",
        ServiceUnavailable => "Service unavailable",
        _ => "Internal error",
    };
}

/// <summary>
/// Thrown anywhere in request handling to produce an RFC 9457 problem response with a stable code.
/// </summary>
public sealed class ProblemException : Exception
{
    public ProblemException(string code, string detail, IDictionary<string, string[]>? errors = null,
        IDictionary<string, object?>? extensions = null, int? statusOverride = null, IDictionary<string, string>? headers = null)
        : base(detail)
    {
        Code = code;
        Detail = detail;
        Errors = errors;
        Extensions = extensions;
        Status = statusOverride ?? ProblemCodes.StatusFor(code);
        Headers = headers;
    }

    public string Code { get; }
    public string Detail { get; }
    public int Status { get; }
    public IDictionary<string, string[]>? Errors { get; }
    public IDictionary<string, object?>? Extensions { get; }
    public IDictionary<string, string>? Headers { get; }

    public static ProblemException InvalidRequest(string detail, string? field = null, string? message = null) =>
        new(ProblemCodes.InvalidRequest, detail,
            field is null ? new Dictionary<string, string[]>() : new Dictionary<string, string[]> { [field] = [message ?? detail] });

    public static ProblemException NotFound(string detail) => new(ProblemCodes.NotFound, detail);
}
