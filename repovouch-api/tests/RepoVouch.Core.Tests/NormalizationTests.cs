using RepoVouch.Core.Domain;

namespace RepoVouch.Core.Tests;

public class RepositoryNormalizationTests
{
    private static readonly IReadOnlyList<SupportedHost> Hosts = [SupportedHost.GitHub];

    private static RepositoryIdentity N(string input) => RepositoryNormalizer.Normalize(input, Hosts, "github.com");

    [Theory]
    [InlineData("github.com/acme-labs/fast-json")]
    [InlineData("https://github.com/acme-labs/fast-json")]
    [InlineData("https://github.com/acme-labs/fast-json.git")]
    [InlineData("http://www.github.com/acme-labs/fast-json/")]
    [InlineData("git@github.com:acme-labs/fast-json.git")]
    [InlineData("ssh://git@github.com/acme-labs/fast-json.git")]
    [InlineData("acme-labs/fast-json")]
    [InlineData("  https://github.com/acme-labs/fast-json?tab=readme#top  ")]
    [InlineData("git://github.com/acme-labs/fast-json")]
    public void Accepts_all_documented_forms(string input)
    {
        var id = N(input);
        Assert.Equal("github.com", id.Host);
        Assert.Equal("acme-labs", id.Owner);
        Assert.Equal("fast-json", id.Name);
        Assert.Equal("github.com/acme-labs/fast-json", id.Slug);
        Assert.Equal("https://github.com/acme-labs/fast-json", id.Url);
    }

    [Fact]
    public void Lowercases_host_and_keeps_owner_casing()
    {
        var id = N("GitHub.com/Acme-Labs/Fast-JSON");
        Assert.Equal("github.com", id.Host);
        Assert.Equal("Acme-Labs", id.Owner);
        Assert.Equal("Fast-JSON", id.Name);
        Assert.Equal("acme-labs", id.OwnerKey);
        Assert.Equal("fast-json", id.NameKey);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("fast-json")]
    [InlineData("github.com/acme-labs")]
    [InlineData("acme-labs//fast-json")]
    [InlineData("-bad-/repo")]
    [InlineData("acme/..")]
    [InlineData("acme/name with space")]
    public void Rejects_invalid_input(string input)
    {
        var ex = Assert.Throws<ProblemException>(() => N(input));
        Assert.Equal(ProblemCodes.InvalidRepository, ex.Code);
        Assert.Equal(400, ex.Status);
    }

    [Theory]
    [InlineData("https://github.com/acme-labs/fast-json/tree/main")]
    [InlineData("github.com/acme-labs/fast-json/commit/3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b")]
    public void Rejects_refs_embedded_in_urls_with_guidance(string input)
    {
        var ex = Assert.Throws<ProblemException>(() => N(input));
        Assert.Equal(ProblemCodes.InvalidRepository, ex.Code);
        Assert.Contains("Pass the branch, tag or commit in 'ref'", ex.Detail);
    }

    [Theory]
    [InlineData("gitlab.com/group/project")]
    [InlineData("https://codeberg.org/someone/thing")]
    public void Unsupported_host_is_422(string input)
    {
        var ex = Assert.Throws<ProblemException>(() => N(input));
        Assert.Equal(ProblemCodes.UnsupportedHost, ex.Code);
        Assert.Equal(422, ex.Status);
    }

    [Fact]
    public void Rejects_overlong_input() =>
        Assert.Equal(ProblemCodes.InvalidRepository, Assert.Throws<ProblemException>(() => N("a/" + new string('b', 600))).Code);
}

public class RefNormalizationTests
{
    private const string Sha = "3F2A9C1D8E7B6A5F4C3D2E1F0A9B8C7D6E5F4A3B";

    [Fact]
    public void Empty_ref_is_default_branch()
    {
        Assert.Equal(RefType.DefaultBranch, RefNormalizer.Normalize(null, null).Type);
        Assert.Equal(RefType.DefaultBranch, RefNormalizer.Normalize("", null).Type);
        Assert.Equal(string.Empty, RefNormalizer.Normalize(null, null).KeyName);
    }

    [Fact]
    public void RefType_without_ref_is_invalid() =>
        Assert.Equal(ProblemCodes.InvalidRef, Assert.Throws<ProblemException>(() => RefNormalizer.Normalize(null, RefType.Branch)).Code);

    [Fact]
    public void Commit_is_lowercased()
    {
        var r = RefNormalizer.Normalize(Sha, null);
        Assert.Equal(RefType.Commit, r.Type);
        Assert.Equal(Sha.ToLowerInvariant(), r.Name);
        Assert.Equal(RefType.Commit, RefNormalizer.Normalize(Sha, RefType.Commit).Type);
    }

    [Fact]
    public void Abbreviated_sha_with_commit_type_is_invalid() =>
        Assert.Equal(ProblemCodes.InvalidRef, Assert.Throws<ProblemException>(() => RefNormalizer.Normalize("3f2a9c1", RefType.Commit)).Code);

    [Fact]
    public void Short_hex_is_a_tentative_branch_name()
    {
        var r = RefNormalizer.Normalize("3f2a9c1", null);
        Assert.Equal(RefType.Branch, r.Type);
        Assert.True(r.Tentative);
    }

    [Fact]
    public void Prefixes_are_stripped()
    {
        Assert.Equal(new NormalizedRef(RefType.Branch, "main"), RefNormalizer.Normalize("refs/heads/main", null));
        Assert.Equal(new NormalizedRef(RefType.Tag, "v1.0"), RefNormalizer.Normalize("refs/tags/v1.0", null));
        Assert.Equal(new NormalizedRef(RefType.Branch, "main"), RefNormalizer.Normalize("refs/heads/main", RefType.Branch));
        Assert.Equal(new NormalizedRef(RefType.Tag, "v1.0"), RefNormalizer.Normalize("refs/tags/v1.0", RefType.Tag));
    }

    [Fact]
    public void Untyped_name_uses_known_pointers()
    {
        Assert.Equal(new NormalizedRef(RefType.Branch, "dev"), RefNormalizer.Normalize("dev", null, _ => (true, true)));
        Assert.Equal(new NormalizedRef(RefType.Tag, "v2"), RefNormalizer.Normalize("v2", null, _ => (false, true)));
        Assert.Equal(new NormalizedRef(RefType.Branch, "x", true), RefNormalizer.Normalize("x", null, _ => (false, false)));
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("a..b")]
    [InlineData("a@{b")]
    [InlineData("/lead")]
    [InlineData("trail/")]
    [InlineData("dot.")]
    [InlineData("x.lock")]
    [InlineData("a~b")]
    [InlineData("a:b")]
    public void Invalid_names_are_rejected(string name) =>
        Assert.Equal(ProblemCodes.InvalidRef, Assert.Throws<ProblemException>(() => RefNormalizer.Normalize(name, null)).Code);

    [Fact]
    public void Unknown_ref_type_is_invalid_request() =>
        Assert.Equal(ProblemCodes.InvalidRequest, Assert.Throws<ProblemException>(() => RefNormalizer.ParseRefType("sha")).Code);
}

public class IdTests
{
    [Fact]
    public void Ids_match_the_documented_format()
    {
        var id = Ids.NewReportId();
        Assert.Matches("^(repo|req|rpt|fnd|tok)_[0-9A-HJKMNP-TV-Z]{26}$", id);
        Assert.True(Ids.IsValid(id, Ids.ReportPrefix));
        Assert.False(Ids.IsValid(id, Ids.RequestPrefix));
        Assert.False(Ids.IsValid("rpt_lowercase", Ids.ReportPrefix));
    }

    [Fact]
    public void Ids_sort_by_time()
    {
        var a = Ids.NewUlid(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000));
        var b = Ids.NewUlid(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_001));
        Assert.True(string.CompareOrdinal(a, b) < 0);
    }
}
