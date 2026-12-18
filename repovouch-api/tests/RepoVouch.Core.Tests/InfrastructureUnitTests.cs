using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Configuration;
using RepoVouch.Core.Contracts;
using RepoVouch.Core.Domain;
using RepoVouch.Infrastructure.Configuration;
using RepoVouch.Infrastructure.Hosts;
using RepoVouch.Infrastructure.Services;

namespace RepoVouch.Core.Tests;

public class SafeTarExtractorTests
{
    internal static byte[] BuildTarGz(Action<TarWriter> write)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
            write(tar);
        return ms.ToArray();
    }

    internal static void AddFile(TarWriter tar, string name, string content)
    {
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) };
        tar.WriteEntry(entry);
    }

    [Fact]
    public void Extracts_regular_files_strips_prefix_and_skips_unsafe_entries()
    {
        var data = BuildTarGz(tar =>
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "acme-repo-abc/"));
            AddFile(tar, "acme-repo-abc/README.md", "hello");
            AddFile(tar, "acme-repo-abc/src/index.js", "console.log(1)");
            AddFile(tar, "acme-repo-abc/../../escape.txt", "evil");
            AddFile(tar, "acme-repo-abc/a/../../escape2.txt", "evil");
            AddFile(tar, "/etc/passwd-abs", "evil");
            AddFile(tar, "acme-repo-abc/c:evil.txt", "evil");
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "acme-repo-abc/link") { LinkName = "/etc/passwd" });
            tar.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, "acme-repo-abc/hard") { LinkName = "acme-repo-abc/README.md" });
        });

        var dest = Path.Combine(Path.GetTempPath(), "repovouch-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var result = SafeTarExtractor.Extract(new MemoryStream(data), Path.Combine(dest, "src"), 1024 * 1024, 1000);
            Assert.Equal(["README.md", "src/index.js"], result.Files.Select(f => f.Path).ToArray());
            Assert.Equal(6, result.SkippedEntries);
            Assert.False(File.Exists(Path.Combine(dest, "escape.txt")));
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(dest)!, "escape.txt")));
            Assert.False(File.Exists(Path.Combine(dest, "src", "link")));
            Assert.All(result.Files, f => Assert.StartsWith(Path.GetFullPath(Path.Combine(dest, "src")), f.FullPath));
        }
        finally
        {
            if (Directory.Exists(dest)) Directory.Delete(dest, true);
        }
    }

    [Fact]
    public void Enforces_total_size_limit()
    {
        var data = BuildTarGz(tar =>
        {
            AddFile(tar, "r/a.txt", new string('a', 600));
            AddFile(tar, "r/b.txt", new string('b', 600));
        });
        var dest = Path.Combine(Path.GetTempPath(), "repovouch-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Throws<SnapshotTooLargeException>(() => SafeTarExtractor.Extract(new MemoryStream(data), dest, 1000, 1000));
        }
        finally
        {
            if (Directory.Exists(dest)) Directory.Delete(dest, true);
        }
    }

    [Theory]
    [InlineData("root/ok/file.txt", "ok/file.txt")]
    [InlineData("root/../x", null)]
    [InlineData("root/./x", null)]
    [InlineData("root\\..\\x", null)]
    [InlineData("root", null)]
    public void Relative_path_rules(string name, string? expected) => Assert.Equal(expected, SafeTarExtractor.SafeRelativePath(name, true));
}

public class ChallengeTests
{
    private static ChallengeService Create(int difficulty, FakeClock clock) =>
        new(RepoVouchSettings.Load(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["REPOVOUCH_POW_DIFFICULTY"] = difficulty.ToString(),
        }).Build()), clock);

    [Fact]
    public void Leading_zero_bits() =>
        Assert.Equal(12, ChallengeService.LeadingZeroBits([0x00, 0x0F, 0xFF]));

    [Fact]
    public void Issue_solve_verify_and_single_use()
    {
        var clock = new FakeClock();
        var svc = Create(8, clock);
        var c = svc.Issue();
        Assert.Matches("^[A-Za-z0-9._-]+$", c.Challenge);
        Assert.Equal(ChallengeService.Algorithm, c.Algorithm);
        var nonce = ChallengeService.Solve(c.Challenge, c.Difficulty);
        svc.Verify(new ProofOfWorkInput { Challenge = c.Challenge, Nonce = nonce });
        var reuse = Assert.Throws<ProblemException>(() => svc.Verify(new ProofOfWorkInput { Challenge = c.Challenge, Nonce = nonce }));
        Assert.Equal(ProblemCodes.ChallengeInvalid, reuse.Code);
    }

    [Fact]
    public void Rejects_missing_tampered_and_expired()
    {
        var clock = new FakeClock();
        var svc = Create(4, clock);
        Assert.Equal(ProblemCodes.ChallengeRequired, Assert.Throws<ProblemException>(() => svc.Verify(null)).Code);

        var c = svc.Issue();
        var tampered = c.Challenge.Replace("v1.", "v1.9");
        Assert.Equal(ProblemCodes.ChallengeInvalid,
            Assert.Throws<ProblemException>(() => svc.Verify(new ProofOfWorkInput { Challenge = tampered, Nonce = "0" })).Code);

        var c2 = svc.Issue();
        clock.Advance(TimeSpan.FromMinutes(6));
        var ex = Assert.Throws<ProblemException>(() => svc.Verify(new ProofOfWorkInput { Challenge = c2.Challenge, Nonce = ChallengeService.Solve(c2.Challenge, 4) }));
        Assert.Contains("expired", ex.Detail);
    }
}

public class RateLimiterTests
{
    [Fact]
    public void Fixed_minute_window_and_refund()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 13, 10, 0, 30, TimeSpan.Zero));
        var limiter = new RateLimiter(clock);
        var b = ("k:read", Bucket.Read, 2, RateWindow.Minute);
        Assert.Equal(1, limiter.TryConsume(b).Snapshot.Remaining);
        var second = limiter.TryConsume(b);
        Assert.True(second.Allowed);
        Assert.Equal(0, second.Snapshot.Remaining);
        Assert.Equal(30, second.Snapshot.ResetSeconds);
        Assert.False(limiter.TryConsume(b).Allowed);
        limiter.Refund("k:read", RateWindow.Minute);
        Assert.True(limiter.TryConsume(b).Allowed);
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(2, limiter.Peek("k:read", Bucket.Read, 2, RateWindow.Minute).Remaining);
    }

    [Fact]
    public void Day_window_resets_at_midnight_utc()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 13, 10, 0, 12, TimeSpan.Zero));
        var limiter = new RateLimiter(clock);
        var snap = limiter.TryConsume(("k:checks", Bucket.Checks, 50, RateWindow.Day)).Snapshot;
        Assert.Equal(new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc), snap.ResetAt);
        Assert.Equal(50388, snap.ResetSeconds);
    }

    [Fact]
    public void Multi_bucket_consumption_is_all_or_nothing()
    {
        var limiter = new RateLimiter(new FakeClock());
        Assert.True(limiter.TryConsume(("ip:checks", Bucket.Checks, 5, RateWindow.Day), ("global", Bucket.Checks, 1, RateWindow.Day)).Allowed);
        var second = limiter.TryConsume(("ip:checks", Bucket.Checks, 5, RateWindow.Day), ("global", Bucket.Checks, 1, RateWindow.Day));
        Assert.False(second.Allowed);
        Assert.Equal(1, second.Snapshot.Limit);
        Assert.Equal(4, limiter.Peek("ip:checks", Bucket.Checks, 5, RateWindow.Day).Remaining);
    }
}

public class SettingsTests
{
    [Fact]
    public void Defaults_match_admin_md()
    {
        var s = RepoVouchSettings.Load(new ConfigurationBuilder().Build());
        Assert.Equal("RepoVouch", s.InstanceName);
        Assert.True(s.AnonymousRead);
        Assert.Equal(AnonymousSubmissionMode.ProofOfWork, s.AnonymousSubmission);
        Assert.Equal(18, s.PowDifficulty);
        Assert.Equal(60, s.AnonymousReadsPerMinute);
        Assert.Equal(3, s.AnonymousChecksPerDay);
        Assert.Equal(50, s.AnonymousChecksPerDayGlobal);
        Assert.Equal(120, s.TokenDefaultReadsPerMinute);
        Assert.Equal(50, s.TokenDefaultChecksPerDay);
        Assert.Equal(500, s.MaxQueueLength);
        Assert.Equal(100, s.MaxPageSize);
        Assert.Equal(2, s.WorkerConcurrency);
        Assert.Equal(900, s.CheckTimeoutSeconds);
        Assert.Equal(500, s.MaxRepositorySizeMb);
        Assert.Equal(86400, s.RefFreshnessSeconds);
        Assert.Null(s.AnthropicApiKey);
        Assert.Equal("claude-opus-5-5", s.LlmModel);
        Assert.Equal("high", s.LlmEffort);
        Assert.Equal(750_000, s.LlmInputBudgetTokens);
    }

    [Theory]
    [InlineData("REPOVOUCH_BOOTSTRAP_ADMIN_TOKEN", "rvk_short")]
    [InlineData("REPOVOUCH_ANONYMOUS_SUBMISSION", "sometimes")]
    [InlineData("REPOVOUCH_POW_DIFFICULTY", "40")]
    [InlineData("REPOVOUCH_LLM_EFFORT", "extreme")]
    [InlineData("REPOVOUCH_LLM_INPUT_BUDGET_TOKENS", "ten")]
    public void Invalid_values_prevent_startup(string key, string value) =>
        Assert.Throws<InvalidOperationException>(() => RepoVouchSettings.Load(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build()));

    [Fact]
    public void Timestamps_are_utc_second_precision()
    {
        Assert.Equal("2026-12-12T09:14:41Z", RepoVouchJson.FormatTimestamp(new DateTime(2026, 12, 12, 9, 14, 41, 987, DateTimeKind.Utc)));
        Assert.True(RepoVouchJson.TryParseTimestamp("2026-12-12T09:14:41.123Z", out var t));
        Assert.Equal(DateTimeKind.Utc, t.Kind);
    }
}

public sealed class FakeClock(DateTimeOffset? start = null) : TimeProvider
{
    private DateTimeOffset _now = start ?? new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now = _now.Add(by);
}
