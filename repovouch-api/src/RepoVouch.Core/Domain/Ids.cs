using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace RepoVouch.Core.Domain;

/// <summary>Server-generated identifiers: a type prefix, an underscore and a ULID (SM 1.4).</summary>
public static partial class Ids
{
    public const string RepositoryPrefix = "repo";
    public const string RequestPrefix = "req";
    public const string ReportPrefix = "rpt";
    public const string ReviewPrefix = "rev";
    public const string TokenPrefix = "tok";

    private const string Crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string NewRepositoryId(DateTimeOffset? at = null) => New(RepositoryPrefix, at);
    public static string NewRequestId(DateTimeOffset? at = null) => New(RequestPrefix, at);
    public static string NewReportId(DateTimeOffset? at = null) => New(ReportPrefix, at);
    public static string NewReviewId(DateTimeOffset? at = null) => New(ReviewPrefix, at);
    public static string NewTokenId(DateTimeOffset? at = null) => New(TokenPrefix, at);

    public static string New(string prefix, DateTimeOffset? at = null) => prefix + "_" + NewUlid(at ?? DateTimeOffset.UtcNow);

    private static readonly Lock MonotonicLock = new();
    private static ulong _lastMs;
    private static UInt128 _lastRandom;
    private static readonly UInt128 RandomMask = (UInt128.One << 80) - 1;

    /// <summary>
    /// ULID in monotonic mode: IDs generated within the same millisecond (or with a clock that does not advance)
    /// increment the random part, so they still sort in creation order.
    /// </summary>
    public static string NewUlid(DateTimeOffset at)
    {
        var ms = (ulong)Math.Max(0, at.ToUnixTimeMilliseconds());
        UInt128 random;
        lock (MonotonicLock)
        {
            if (ms <= _lastMs && _lastRandom < RandomMask)
            {
                ms = _lastMs;
                random = _lastRandom + 1;
            }
            else
            {
                Span<byte> rnd = stackalloc byte[10];
                RandomNumberGenerator.Fill(rnd);
                random = 0;
                foreach (var b in rnd) random = (random << 8) | b;
                // Keep headroom so that increments within one millisecond do not overflow.
                random &= RandomMask >> 1;
            }
            _lastMs = ms;
            _lastRandom = random;
        }

        UInt128 value = ((UInt128)ms << 80) | random;

        Span<char> chars = stackalloc char[26];
        for (var i = 25; i >= 0; i--)
        {
            chars[i] = Crockford[(int)(value & 31)];
            value >>= 5;
        }
        return new string(chars);
    }

    [GeneratedRegex("^(repo|req|rpt|rev|tok)_[0-9A-HJKMNP-TV-Z]{26}$")]
    private static partial Regex IdRegex();

    public static bool IsValid(string? id, string prefix) =>
        id is not null && id.StartsWith(prefix + "_", StringComparison.Ordinal) && IdRegex().IsMatch(id);
}
