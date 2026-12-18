using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using RepoVouch.Core.Contracts;
using RepoVouch.Core.Domain;
using RepoVouch.Infrastructure.Configuration;

namespace RepoVouch.Infrastructure.Services;

/// <summary>
/// Stateless proof-of-work challenges (api-web.md 3.3): <c>v1.{expiresUnix}.{difficulty}.{salt}.{hmac}</c>, signed with a
/// per-process random key. Only the set of already-used challenges is kept (in memory, until they expire).
/// </summary>
public sealed partial class ChallengeService(RepoVouchSettings settings, TimeProvider time)
{
    public const string Algorithm = "sha256-leading-zero-bits";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly ConcurrentDictionary<string, DateTime> _used = new(StringComparer.Ordinal);

    [GeneratedRegex(@"^(0|[1-9][0-9]{0,18})$")]
    private static partial Regex NonceFormat();

    public ChallengeDto Issue()
    {
        var now = time.GetUtcNow();
        var expires = now.Add(Lifetime);
        var unix = expires.ToUnixTimeSeconds();
        var salt = Base64Url(RandomNumberGenerator.GetBytes(12));
        var payload = $"v1.{unix.ToString(CultureInfo.InvariantCulture)}.{settings.PowDifficulty.ToString(CultureInfo.InvariantCulture)}.{salt}";
        return new ChallengeDto
        {
            Challenge = payload + "." + Sign(payload),
            Algorithm = Algorithm,
            Difficulty = settings.PowDifficulty,
            ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime,
        };
    }

    /// <summary>Verifies in the documented order; throws challenge_required / challenge_invalid.</summary>
    public void Verify(ProofOfWorkInput? proof)
    {
        if (proof is null || string.IsNullOrEmpty(proof.Challenge))
            throw new ProblemException(ProblemCodes.ChallengeRequired,
                "This server requires a proof of work for anonymous check requests. Obtain a challenge from POST /api/v1/challenges.");

        var challenge = proof.Challenge;
        var parts = challenge.Split('.');
        if (challenge.Length > 512 || parts.Length != 5 || parts[0] != "v1" ||
            !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var unix) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var difficulty) ||
            difficulty is < 1 or > 32)
            throw Invalid("The challenge was not issued by this server.");

        var payload = string.Join('.', parts.Take(4));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Sign(payload)), Encoding.ASCII.GetBytes(parts[4])))
            throw Invalid("The challenge was not issued by this server or was modified.");

        var now = time.GetUtcNow();
        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(unix);
        if (now >= expiresAt) throw Invalid("The challenge has expired. Obtain a new one.");

        if (proof.Nonce is null || !NonceFormat().IsMatch(proof.Nonce)) throw Invalid("The nonce is not a non-negative decimal integer.");

        Cleanup(now.UtcDateTime);
        if (!_used.TryAdd(challenge, expiresAt.UtcDateTime)) throw Invalid("The challenge has already been used. Obtain a new one.");

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(challenge + ":" + proof.Nonce));
        if (LeadingZeroBits(hash) < difficulty) throw Invalid("The proof of work does not satisfy the required difficulty.");
    }

    public static int LeadingZeroBits(ReadOnlySpan<byte> hash)
    {
        var bits = 0;
        foreach (var b in hash)
        {
            if (b == 0)
            {
                bits += 8;
                continue;
            }
            bits += System.Numerics.BitOperations.LeadingZeroCount((uint)b) - 24;
            break;
        }
        return bits;
    }

    /// <summary>Brute-force solver (tests and tooling only).</summary>
    public static string Solve(string challenge, int difficulty)
    {
        for (long nonce = 0; ; nonce++)
        {
            var n = nonce.ToString(CultureInfo.InvariantCulture);
            if (LeadingZeroBits(SHA256.HashData(Encoding.UTF8.GetBytes(challenge + ":" + n))) >= difficulty) return n;
        }
    }

    private string Sign(string payload) => Base64Url(HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes(payload)).AsSpan(0, 16).ToArray());

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static ProblemException Invalid(string detail) => new(ProblemCodes.ChallengeInvalid, detail);

    private void Cleanup(DateTime now)
    {
        if (_used.Count < 1000) return;
        foreach (var kv in _used.Where(kv => kv.Value <= now).ToList()) _used.TryRemove(kv.Key, out _);
    }
}
