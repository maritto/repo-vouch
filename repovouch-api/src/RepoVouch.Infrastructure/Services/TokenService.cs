using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using RepoVouch.Core.Contracts;
using RepoVouch.Core.Domain;
using RepoVouch.Infrastructure.Configuration;
using RepoVouch.Infrastructure.Data;

namespace RepoVouch.Infrastructure.Services;

/// <summary>API token management (admin.md section 2). Only SHA-256 hashes of secrets are stored.</summary>
public sealed class TokenService(RepoVouchDbContext db, RepoVouchSettings settings, TimeProvider time)
{
    public const int MaxNameLength = 100;
    public const int MaxNoteLength = 500;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public static string GenerateSecret()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return "rvk_" + Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static string HashSecret(string secret) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();

    public static TokenDto ToDto(ApiTokenRecord t) => new()
    {
        Id = t.Id,
        Name = t.Name,
        Prefix = t.Prefix,
        Scopes = TokenScopes.All.Where(s => t.ScopeList.Contains(s)).Concat(t.ScopeList.Except(TokenScopes.All)).ToList(),
        Limits = new TokenLimitsDto { ReadsPerMinute = t.ReadsPerMinute, ChecksPerDay = t.ChecksPerDay },
        Note = t.Note,
        CreatedAt = t.CreatedAt,
        ExpiresAt = t.ExpiresAt,
        RevokedAt = t.RevokedAt,
        LastUsedAt = t.LastUsedAt,
    };

    /// <summary>Validates and creates a token (admin.md 3.1). Throws invalid_request with per-field errors.</summary>
    public async Task<CreatedTokenDto> CreateAsync(CreateTokenInput input, CancellationToken ct, string? secret = null)
    {
        var errors = new Dictionary<string, string[]>();
        var name = input.Name?.Trim();
        if (string.IsNullOrEmpty(name)) errors["name"] = ["The name field is required."];
        else if (name.Length > MaxNameLength) errors["name"] = [$"The name must be at most {MaxNameLength} characters."];

        var scopes = input.Scopes ?? [TokenScopes.Read, TokenScopes.Request];
        var unknown = scopes.Where(s => !TokenScopes.All.Contains(s)).ToList();
        if (unknown.Count > 0) errors["scopes"] = unknown.Select(s => $"Unknown scope '{s}'.").ToArray();
        else if (scopes.Count == 0) errors["scopes"] = ["At least one scope is required."];

        var reads = input.Limits?.ReadsPerMinute ?? settings.TokenDefaultReadsPerMinute;
        var checks = input.Limits?.ChecksPerDay ?? settings.TokenDefaultChecksPerDay;
        if (reads is < 1 or > 100000) errors["limits.readsPerMinute"] = ["Must be between 1 and 100000."];
        if (checks is < 0 or > 100000) errors["limits.checksPerDay"] = ["Must be between 0 and 100000."];

        var now = Now;
        if (input.ExpiresAt is { } exp && exp <= now) errors["expiresAt"] = ["Must be in the future."];
        if (input.Note is { Length: > MaxNoteLength }) errors["note"] = [$"The note must be at most {MaxNoteLength} characters."];

        if (errors.Count > 0) throw new ProblemException(ProblemCodes.InvalidRequest, "The request body is invalid.", errors);

        secret ??= GenerateSecret();
        var record = new ApiTokenRecord
        {
            Id = Ids.NewTokenId(new DateTimeOffset(now)),
            Name = name!,
            Prefix = secret[..12],
            SecretHash = HashSecret(secret),
            Scopes = string.Join(',', TokenScopes.All.Where(scopes.Contains)),
            ReadsPerMinute = reads,
            ChecksPerDay = checks,
            Note = input.Note,
            CreatedAt = now,
            ExpiresAt = input.ExpiresAt,
        };
        db.ApiTokens.Add(record);
        await db.SaveChangesAsync(ct);
        return new CreatedTokenDto { Token = ToDto(record), Secret = secret };
    }

    public async Task<(List<ApiTokenRecord> Items, ApiTokenRecord? Last, bool More)> ListAsync(bool includeRevoked, int limit,
        (DateTime CreatedAt, string Id)? after, CancellationToken ct)
    {
        var q = db.ApiTokens.AsNoTracking().AsQueryable();
        if (!includeRevoked) q = q.Where(t => t.RevokedAt == null);
        if (after is { } c)
            q = q.Where(t => t.CreatedAt < c.CreatedAt || (t.CreatedAt == c.CreatedAt && string.Compare(t.Id, c.Id) < 0));
        var items = await q.OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id).Take(limit + 1).ToListAsync(ct);
        var more = items.Count > limit;
        if (more) items.RemoveAt(items.Count - 1);
        return (items, items.LastOrDefault(), more);
    }

    public async Task<ApiTokenRecord?> GetAsync(string id, CancellationToken ct) =>
        Ids.IsValid(id, Ids.TokenPrefix) ? await db.ApiTokens.SingleOrDefaultAsync(t => t.Id == id, ct) : null;

    /// <summary>Revokes; idempotent (revokedAt keeps its first value).</summary>
    public async Task<ApiTokenRecord?> RevokeAsync(string id, CancellationToken ct)
    {
        var token = await GetAsync(id, ct);
        if (token is null) return null;
        if (token.RevokedAt is null)
        {
            token.RevokedAt = Now;
            await db.SaveChangesAsync(ct);
        }
        return token;
    }

    /// <summary>Returns the valid token for a secret, or null. Hash comparison is constant-time.</summary>
    public async Task<ApiTokenRecord?> AuthenticateAsync(string secret, CancellationToken ct)
    {
        if (!RepoVouchSettings.IsValidTokenSecret(secret)) return null;
        var hash = HashSecret(secret);
        var token = await db.ApiTokens.SingleOrDefaultAsync(t => t.SecretHash == hash, ct);
        if (token is null) return null;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(token.SecretHash), Encoding.ASCII.GetBytes(hash))) return null;
        var now = Now;
        if (!token.IsValidAt(now)) return null;
        if (token.LastUsedAt is null || now - token.LastUsedAt.Value >= TimeSpan.FromMinutes(1))
        {
            token.LastUsedAt = now;
            await db.SaveChangesAsync(ct);
        }
        return token;
    }

    /// <summary>admin.md 5.1: register REPOVOUCH_BOOTSTRAP_ADMIN_TOKEN if no non-revoked admin token exists.</summary>
    public async Task<bool> EnsureBootstrapTokenAsync(string secret, CancellationToken ct)
    {
        var tokens = await db.ApiTokens.AsNoTracking().Where(t => t.RevokedAt == null).ToListAsync(ct);
        if (tokens.Any(t => t.ScopeList.Contains(TokenScopes.Admin))) return false;
        var hash = HashSecret(secret);
        if (await db.ApiTokens.AnyAsync(t => t.SecretHash == hash, ct)) return false; // same secret already registered (e.g. revoked)
        await CreateAsync(new CreateTokenInput
        {
            Name = "bootstrap",
            Scopes = [TokenScopes.Admin],
            Note = "Created from REPOVOUCH_BOOTSTRAP_ADMIN_TOKEN",
        }, ct, secret);
        return true;
    }
}
