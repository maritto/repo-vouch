using System.Text;
using RepoVouch.Core.Contracts;
using RepoVouch.Core.Domain;

namespace RepoVouch.Core.Review;

/// <summary>A regular file of the extracted snapshot. The snapshot is data only; nothing in it is ever executed.</summary>
public sealed record SnapshotFile(string Path, string FullPath, long Size);

/// <summary>Skip reasons of SM 6.2 (open enum).</summary>
public static class SkipReasons
{
    public const string Binary = "binary";
    public const string Vendored = "vendored";
    public const string Generated = "generated";
    public const string TooLarge = "too_large";
    public const string Budget = "budget";

    /// <summary>Reasons that make coverage partial.</summary>
    public static bool MakesPartial(string reason) => reason is TooLarge or Budget;
}

/// <summary>A file of the commit as the reviewer sees it in the file list.</summary>
/// <param name="SkipReason">Null when the file is sent to the reviewer.</param>
/// <param name="Lines">Line count of a text file; null for binary files.</param>
public sealed record SnapshotEntry(string Path, long Bytes, string? SkipReason, int? Lines);

/// <summary>A file sent to the reviewer.</summary>
public sealed record ReviewFile(string Path, string Content, int Lines);

/// <summary>Result of file selection and budgeting (SM 6.2, 6.3).</summary>
public sealed class FileSelection
{
    /// <summary>Every file of the commit, by path.</summary>
    public required IReadOnlyList<SnapshotEntry> Entries { get; init; }

    /// <summary>Files sent to the reviewer, in the order they were selected.</summary>
    public required IReadOnlyList<ReviewFile> Reviewed { get; init; }

    /// <summary>Skipped files, aggregated into directories where possible (SM 7.5), budget and too_large first, then by path.</summary>
    public required IReadOnlyList<SkippedPathDto> SkippedPaths { get; init; }

    public int FilesSkipped => Entries.Count - Reviewed.Count;

    public Domain.Coverage CoverageStatus => Entries.Any(e => e.SkipReason is { } r && SkipReasons.MakesPartial(r)) ? Domain.Coverage.Partial : Domain.Coverage.Full;

    public CoverageDto Coverage => new() { Status = CoverageStatus, FilesReviewed = Reviewed.Count, FilesSkipped = FilesSkipped };

    private Dictionary<string, SnapshotEntry>? _byPath;

    /// <summary>Exact-path lookup used by output validation (SM 6.5).</summary>
    public SnapshotEntry? Find(string path) =>
        (_byPath ??= Entries.ToDictionary(e => e.Path, StringComparer.Ordinal)).GetValueOrDefault(path);
}

/// <summary>Chooses which files of a snapshot the reviewer reads (SM 6.2, 6.3).</summary>
public static class FileSelector
{
    public const long MaxFileBytes = 256 * 1024;

    private static readonly HashSet<string> VendoredDirs = new(StringComparer.Ordinal)
    {
        "node_modules", "vendor", "third_party", "bower_components", "site-packages", ".venv", "venv", "Pods",
    };

    private static readonly HashSet<string> GeneratedDirs = new(StringComparer.Ordinal) { "dist", "out", "target", ".next", "__pycache__" };

    private static readonly HashSet<string> LockFiles = new(StringComparer.Ordinal)
    {
        "package-lock.json", "npm-shrinkwrap.json", "yarn.lock", "pnpm-lock.yaml", "Cargo.lock", "poetry.lock", "Pipfile.lock", "uv.lock",
        "go.sum", "composer.lock", "Gemfile.lock", "packages.lock.json",
    };

    private static readonly HashSet<string> ManifestNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "package.json", "binding.gyp", "setup.py", "setup.cfg", "pyproject.toml", "requirements.txt", "Pipfile", "Cargo.toml", "build.rs",
        "go.mod", "composer.json", "Gemfile", "Rakefile", "Makefile", "GNUmakefile", "CMakeLists.txt", "Dockerfile", "build.gradle",
        "build.gradle.kts", "settings.gradle", "settings.gradle.kts", "pom.xml", "Directory.Build.props", "Directory.Build.targets",
    };

    private static readonly HashSet<string> ManifestExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csproj", ".fsproj", ".vbproj", ".gemspec", ".podspec",
    };

    private static readonly HashSet<string> ScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sh", ".bash", ".zsh", ".ps1", ".psm1", ".bat", ".cmd",
    };

    private static readonly HashSet<string> AutomationDirs = new(StringComparer.Ordinal) { ".github", ".circleci", ".husky", ".vscode", ".claude" };

    private static readonly HashSet<string> AutomationNames = new(StringComparer.Ordinal)
    {
        ".gitlab-ci.yml", ".mcp.json", ".cursorrules", "AGENTS.md", "CLAUDE.md",
    };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Estimated tokens of a file: UTF-8 bytes divided by 3, rounded up (SM 6.3).</summary>
    public static long EstimateTokens(long bytes) => (bytes + 2) / 3;

    public static FileSelection Select(IReadOnlyList<SnapshotFile> files, long budgetTokens, CancellationToken ct = default)
    {
        var entries = new List<SnapshotEntry>(files.Count);
        var candidates = new List<(SnapshotFile File, int Lines)>();
        foreach (var file in files.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var (isText, lines) = Inspect(file.FullPath);
            var reason = Classify(file.Path, file.Size, isText);
            if (reason is null) candidates.Add((file, lines));
            else entries.Add(new SnapshotEntry(file.Path, file.Size, reason, isText ? lines : null));
        }

        // Budget (SM 6.3): most relevant first; a file that does not fit is skipped and filling continues.
        var reviewed = new List<ReviewFile>();
        long used = 0;
        foreach (var (file, lines) in candidates.OrderBy(c => Priority(c.File.Path)).ThenBy(c => Depth(c.File.Path))
                     .ThenBy(c => c.File.Size).ThenBy(c => c.File.Path, StringComparer.Ordinal))
        {
            var tokens = EstimateTokens(file.Size);
            if (used + tokens > budgetTokens)
            {
                entries.Add(new SnapshotEntry(file.Path, file.Size, SkipReasons.Budget, lines));
                continue;
            }
            used += tokens;
            reviewed.Add(new ReviewFile(file.Path, ReadText(file.FullPath), lines));
            entries.Add(new SnapshotEntry(file.Path, file.Size, null, lines));
        }

        entries.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return new FileSelection { Entries = entries, Reviewed = reviewed, SkippedPaths = Aggregate(entries) };
    }

    /// <summary>Skip reason by path and size, checked in the order of SM 6.2; null when the file is a review candidate.</summary>
    public static string? Classify(string path, long size, bool isText)
    {
        if (!isText) return SkipReasons.Binary;
        var segments = path.Split('/');
        var dirs = segments.AsSpan(0, segments.Length - 1);
        var name = segments[^1];
        foreach (var d in dirs)
            if (VendoredDirs.Contains(d)) return SkipReasons.Vendored;
        foreach (var d in dirs)
            if (GeneratedDirs.Contains(d)) return SkipReasons.Generated;
        if (name.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".min.css", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".map", StringComparison.OrdinalIgnoreCase) || LockFiles.Contains(name))
            return SkipReasons.Generated;
        if (size > MaxFileBytes) return SkipReasons.TooLarge;
        return null;
    }

    /// <summary>Budget priority (SM 6.3): 0 manifests and install/build scripts, 1 CI, automation and agent files, 2 everything else.</summary>
    public static int Priority(string path)
    {
        var segments = path.Split('/');
        var name = segments[^1];
        var ext = System.IO.Path.GetExtension(name);
        if (ManifestNames.Contains(name) || ManifestExtensions.Contains(ext) || name.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase))
            return 0;
        if (ScriptExtensions.Contains(ext) && (segments.Length == 1 || segments[0] == "scripts")) return 0;
        if (AutomationNames.Contains(name) || name.StartsWith("README", StringComparison.OrdinalIgnoreCase)) return 1;
        for (var i = 0; i < segments.Length - 1; i++)
            if (AutomationDirs.Contains(segments[i])) return 1;
        return 2;
    }

    private static int Depth(string path) => path.Count(c => c == '/');

    /// <summary>Whether the file is UTF-8 text without NUL bytes, and its line count.</summary>
    public static (bool IsText, int Lines) Inspect(string fullPath)
    {
        var decoder = StrictUtf8.GetDecoder();
        var bytes = new byte[64 * 1024];
        var chars = new char[bytes.Length + 4];
        var newlines = 0;
        var any = false;
        byte last = 0;
        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            int n;
            while ((n = fs.Read(bytes, 0, bytes.Length)) > 0)
            {
                var span = bytes.AsSpan(0, n);
                if (span.Contains((byte)0)) return (false, 0);
                newlines += span.Count((byte)'\n');
                decoder.GetChars(bytes, 0, n, chars, 0, flush: false);
                last = bytes[n - 1];
                any = true;
            }
            decoder.GetChars([], 0, 0, chars, 0, flush: true);
        }
        catch (DecoderFallbackException)
        {
            return (false, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, 0);
        }
        return (true, !any ? 0 : newlines + (last == (byte)'\n' ? 0 : 1));
    }

    private static string ReadText(string fullPath)
    {
        var text = File.ReadAllText(fullPath, StrictUtf8);
        return text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
    }

    /// <summary>
    /// Skipped files as <see cref="SkippedPathDto"/>: a directory ending in "/" when every file under it was skipped for the same
    /// reason (the highest such directory), otherwise the file. Ordered budget and too_large first, then by path.
    /// </summary>
    public static List<SkippedPathDto> Aggregate(IReadOnlyList<SnapshotEntry> entries)
    {
        // For every directory, the set of outcomes of the files under it ("" = reviewed).
        var outcomes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            var outcome = e.SkipReason ?? "";
            for (var i = e.Path.IndexOf('/'); i >= 0; i = e.Path.IndexOf('/', i + 1))
            {
                var dir = e.Path[..(i + 1)];
                if (!outcomes.TryGetValue(dir, out var set)) outcomes[dir] = set = [];
                set.Add(outcome);
            }
        }

        var grouped = new Dictionary<(string Path, string Reason), int>();
        foreach (var e in entries)
        {
            if (e.SkipReason is not { } reason) continue;
            var key = e.Path;
            for (var i = e.Path.IndexOf('/'); i >= 0; i = e.Path.IndexOf('/', i + 1))
            {
                var dir = e.Path[..(i + 1)];
                if (outcomes[dir].Count == 1 && outcomes[dir].Contains(reason))
                {
                    key = dir;
                    break;
                }
            }
            grouped[(key, reason)] = grouped.GetValueOrDefault((key, reason)) + 1;
        }

        return grouped
            .OrderBy(g => SkipReasons.MakesPartial(g.Key.Reason) ? 0 : 1)
            .ThenBy(g => g.Key.Path, StringComparer.Ordinal)
            .Select(g => new SkippedPathDto { Path = g.Key.Path, Reason = g.Key.Reason, Files = g.Value })
            .ToList();
    }
}
