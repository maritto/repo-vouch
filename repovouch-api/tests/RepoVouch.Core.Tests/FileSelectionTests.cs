using RepoVouch.Core.Domain;
using RepoVouch.Core.Review;

namespace RepoVouch.Core.Tests;

public class FileSelectionTests
{
    private static string? ReasonOf(FileSelection s, string path) => s.Find(path)!.SkipReason;

    [Fact]
    public void Skip_reasons_follow_the_documented_order()
    {
        using var snap = new TempSnapshot()
            .Add("src/index.js", "console.log(1);\n")
            .AddBytes("logo.png", [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01])
            .AddBytes("latin1.txt", [0x63, 0x61, 0x66, 0xE9]) // invalid UTF-8
            .AddBytes("node_modules/x/bin.node", [0x00]) // binary wins over vendored
            .Add("node_modules/left-pad/index.js", "module.exports = 1;")
            .Add("vendor/lib.go", "package lib")
            .Add("Pods/A/a.m", "x")
            .Add("pkg/dist/bundle.js", "x")
            .Add("app.min.js", "x")
            .Add("app.js.map", "{}")
            .Add("package-lock.json", "{}")
            .Add("sub/go.sum", "x")
            .AddSized("big.js", (int)FileSelector.MaxFileBytes + 1)
            .AddSized("exactly.js", (int)FileSelector.MaxFileBytes)
            .Add("vendors/ok.js", "x") // not a vendored directory name
            .Add("venv-notes.md", "x");

        var s = snap.Select();

        Assert.Null(ReasonOf(s, "src/index.js"));
        Assert.Equal("binary", ReasonOf(s, "logo.png"));
        Assert.Equal("binary", ReasonOf(s, "latin1.txt"));
        Assert.Equal("binary", ReasonOf(s, "node_modules/x/bin.node"));
        Assert.Equal("vendored", ReasonOf(s, "node_modules/left-pad/index.js"));
        Assert.Equal("vendored", ReasonOf(s, "vendor/lib.go"));
        Assert.Equal("vendored", ReasonOf(s, "Pods/A/a.m"));
        Assert.Equal("generated", ReasonOf(s, "pkg/dist/bundle.js"));
        Assert.Equal("generated", ReasonOf(s, "app.min.js"));
        Assert.Equal("generated", ReasonOf(s, "app.js.map"));
        Assert.Equal("generated", ReasonOf(s, "package-lock.json"));
        Assert.Equal("generated", ReasonOf(s, "sub/go.sum"));
        Assert.Equal("too_large", ReasonOf(s, "big.js"));
        Assert.Null(ReasonOf(s, "exactly.js"));
        Assert.Null(ReasonOf(s, "vendors/ok.js"));
        Assert.Null(ReasonOf(s, "venv-notes.md"));
        Assert.Equal(Coverage.Partial, s.CoverageStatus); // too_large makes it partial
        Assert.Equal(s.Entries.Count - s.Reviewed.Count, s.Coverage.FilesSkipped);
        Assert.Equal(s.Reviewed.Count, s.Coverage.FilesReviewed);
    }

    [Fact]
    public void Binary_vendored_and_generated_files_keep_coverage_full()
    {
        using var snap = new TempSnapshot().Add("a.py", "print(1)").AddBytes("b.bin", [0]).Add("node_modules/m/i.js", "x");
        var s = snap.Select();
        Assert.Equal(Coverage.Full, s.CoverageStatus);
        Assert.Equal(1, s.Coverage.FilesReviewed);
        Assert.Equal(2, s.Coverage.FilesSkipped);
    }

    [Fact]
    public void Text_inspection_counts_lines_and_accepts_bom_and_multibyte_text()
    {
        using var snap = new TempSnapshot()
            .Add("three.txt", "a\nb\nc")
            .Add("three-nl.txt", "a\nb\nc\n")
            .Add("empty.txt", "")
            .AddBytes("bom.txt", [0xEF, 0xBB, 0xBF, (byte)'h', (byte)'i'])
            .Add("utf8.txt", new string('é', 70_000)); // multibyte characters across read chunks
        var s = snap.Select();
        Assert.Equal(3, s.Find("three.txt")!.Lines);
        Assert.Equal(3, s.Find("three-nl.txt")!.Lines);
        Assert.Equal(0, s.Find("empty.txt")!.Lines);
        Assert.Null(s.Find("utf8.txt")!.SkipReason);
        Assert.Equal("hi", s.Reviewed.Single(f => f.Path == "bom.txt").Content);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(3, 1)]
    [InlineData(4, 2)]
    [InlineData(300, 100)]
    public void Tokens_are_bytes_divided_by_three_rounded_up(long bytes, long tokens) => Assert.Equal(tokens, FileSelector.EstimateTokens(bytes));

    [Theory]
    [InlineData("package.json", 0)]
    [InlineData("tools/setup.py", 0)]
    [InlineData("crate/build.rs", 0)]
    [InlineData("src/App/App.csproj", 0)]
    [InlineData("Makefile", 0)]
    [InlineData("Dockerfile", 0)]
    [InlineData("install.sh", 0)]
    [InlineData("scripts/postinstall.ps1", 0)]
    [InlineData("src/helper.sh", 2)]
    [InlineData(".github/workflows/ci.yml", 1)]
    [InlineData(".gitlab-ci.yml", 1)]
    [InlineData(".vscode/tasks.json", 1)]
    [InlineData(".claude/settings.json", 1)]
    [InlineData(".mcp.json", 1)]
    [InlineData("AGENTS.md", 1)]
    [InlineData("docs/README.md", 1)]
    [InlineData("src/index.ts", 2)]
    public void Priorities(string path, int priority) => Assert.Equal(priority, FileSelector.Priority(path));

    [Fact]
    public void Budget_takes_manifests_then_automation_then_shallow_small_files_and_skips_what_does_not_fit()
    {
        using var snap = new TempSnapshot()
            .AddSized("deep/a/b/tiny.js", 30)     // 10 tokens, priority 2, depth 3
            .AddSized("top.js", 60)               // 20 tokens, priority 2, depth 0
            .AddSized("small.js", 30)             // 10 tokens, priority 2, depth 0
            .AddSized("README.md", 90)            // 30 tokens, priority 1
            .AddSized("package.json", 150);       // 50 tokens, priority 0

        // 100 tokens: package.json (50), README (30), small.js (10) fit; top.js (20) does not; deep tiny.js (10) still fits.
        var s = snap.Select(budgetTokens: 100);

        Assert.Equal(["package.json", "README.md", "small.js", "deep/a/b/tiny.js"], s.Reviewed.Select(f => f.Path));
        Assert.Equal("budget", ReasonOf(s, "top.js"));
        Assert.Equal(Coverage.Partial, s.CoverageStatus);
    }

    [Fact]
    public void Everything_fits_by_default()
    {
        using var snap = new TempSnapshot().AddSized("a.js", 3000).AddSized("b/c.js", 3000);
        var s = snap.Select();
        Assert.Equal(2, s.Reviewed.Count);
        Assert.Equal(Coverage.Full, s.CoverageStatus);
        Assert.Empty(s.SkippedPaths);
    }

    [Fact]
    public void Skipped_paths_collapse_to_the_highest_uniform_directory_and_list_budget_and_too_large_first()
    {
        using var snap = new TempSnapshot()
            .Add("src/main.js", "x")
            .Add("node_modules/a/index.js", "x")
            .Add("node_modules/a/lib/x.js", "x")
            .Add("node_modules/b/index.js", "x")
            .AddBytes("assets/img/a.png", [0])
            .AddBytes("assets/img/b.png", [0])
            .Add("assets/style.css", "body{}")
            .AddSized("data/huge.json", (int)FileSelector.MaxFileBytes + 10)
            .Add("yarn.lock", "x");

        var s = snap.Select();

        Assert.Collection(s.SkippedPaths,
            e => Assert.Equal(("data/", "too_large", 1), (e.Path, e.Reason, e.Files)),
            e => Assert.Equal(("assets/img/", "binary", 2), (e.Path, e.Reason, e.Files)),
            e => Assert.Equal(("node_modules/", "vendored", 3), (e.Path, e.Reason, e.Files)),
            e => Assert.Equal(("yarn.lock", "generated", 1), (e.Path, e.Reason, e.Files)));
        Assert.Equal(7, s.FilesSkipped);
    }

    [Fact]
    public void A_commit_without_text_files_reviews_nothing()
    {
        using var snap = new TempSnapshot().AddBytes("a.bin", [0, 1]).Add("package-lock.json", "{}");
        Assert.Empty(snap.Select().Reviewed);
    }
}
