using System.Globalization;
using RepoVouch.Core.Contracts;
using RepoVouch.Core.Domain;
using RepoVouch.Infrastructure.Configuration;
using RepoVouch.Infrastructure.Services;

namespace RepoVouch.Api.Http;

/// <summary>Maps callers to the <c>read</c> and <c>checks</c> buckets of SM 10.4.</summary>
public sealed class ApiRateLimits(RateLimiter limiter, RepoVouchSettings settings)
{
    private const string AnonymousGlobalChecksKey = "anon-global:checks";

    private (string Key, Bucket Bucket, int Limit, RateWindow Window) ReadBucket(Caller c) => c.Token is { } t
        ? ($"tok:{t.Id}:read", Bucket.Read, t.ReadsPerMinute, RateWindow.Minute)
        : ($"{c.ClientKey}:read", Bucket.Read, settings.AnonymousReadsPerMinute, RateWindow.Minute);

    private (string Key, Bucket Bucket, int Limit, RateWindow Window) ChecksBucket(Caller c) => c.Token is { } t
        ? ($"tok:{t.Id}:checks", Bucket.Checks, t.ChecksPerDay, RateWindow.Day)
        : ($"{c.ClientKey}:checks", Bucket.Checks, settings.AnonymousChecksPerDay, RateWindow.Day);

    public (bool Allowed, BucketSnapshot Snapshot) ConsumeRead(Caller c) => limiter.TryConsume(ReadBucket(c));

    public BucketSnapshot PeekRead(Caller c)
    {
        var b = ReadBucket(c);
        return limiter.Peek(b.Key, b.Bucket, b.Limit, b.Window);
    }

    /// <summary>Anonymous callers consume their per-IP bucket and the global anonymous cap together.</summary>
    /// <summary>One unit per model review of the submission (SM 10.4); all or nothing.</summary>
    public (bool Allowed, BucketSnapshot Snapshot) ConsumeChecks(Caller c, int units = 1)
    {
        var own = ChecksBucket(c);
        return c.Token is null
            ? limiter.TryConsume(units, own, (AnonymousGlobalChecksKey, Bucket.Checks, settings.AnonymousChecksPerDayGlobal, RateWindow.Day))
            : limiter.TryConsume(units, own);
    }

    public BucketSnapshot PeekChecks(Caller c)
    {
        var b = ChecksBucket(c);
        return limiter.Peek(b.Key, b.Bucket, b.Limit, b.Window);
    }

    public void RefundChecks(Caller c, int units = 1)
    {
        limiter.Refund(ChecksBucket(c).Key, RateWindow.Day, units);
        if (c.Token is null) limiter.Refund(AnonymousGlobalChecksKey, RateWindow.Day, units);
    }

    /// <summary>429 rate_limited problem with the members of SM 10.4.</summary>
    public static ProblemException RateLimited(BucketSnapshot s, bool anonymousGlobal = false, int units = 1)
    {
        var resetAt = RepoVouchJson.FormatTimestamp(s.ResetAt);
        var detail = s.Bucket == Bucket.Read
            ? $"Rate limit of {s.Limit} requests per minute is exhausted. It resets at {resetAt}."
            : units > 1 && s.Remaining > 0
                ? $"This request needs {units} checks (one per model), but only {s.Remaining} of the daily quota of {s.Limit} remain. It resets at {resetAt}."
            : anonymousGlobal
                ? $"The daily limit of {s.Limit} anonymous check requests for this server is exhausted. It resets at {resetAt}."
                : $"Check quota of {s.Limit} per day is exhausted. It resets at {resetAt}.";
        return new ProblemException(ProblemCodes.RateLimited, detail,
            extensions: new Dictionary<string, object?>
            {
                ["bucket"] = s.Bucket == Bucket.Read ? "read" : "checks",
                ["limit"] = s.Limit,
                ["retryAfterSeconds"] = s.ResetSeconds,
                ["resetAt"] = resetAt,
            },
            headers: new Dictionary<string, string> { ["Retry-After"] = s.ResetSeconds.ToString(CultureInfo.InvariantCulture) });
    }
}
