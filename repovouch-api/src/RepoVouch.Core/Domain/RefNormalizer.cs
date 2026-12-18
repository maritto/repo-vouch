using System.Text.RegularExpressions;

namespace RepoVouch.Core.Domain;

/// <summary>
/// A normalized ref (SM 3.3/3.4). <see cref="Name"/> is null for <see cref="RefType.DefaultBranch"/>.
/// <see cref="Tentative"/> marks an untyped name that was auto-detected as a branch without evidence (SM 3.3 step 5.4).
/// </summary>
public sealed record NormalizedRef(RefType Type, string? Name, bool Tentative = false)
{
    public static readonly NormalizedRef DefaultBranch = new(RefType.DefaultBranch, null);

    /// <summary>The name part of the ref key: empty for default_branch (SM 3.4).</summary>
    public string KeyName => Type == RefType.DefaultBranch ? string.Empty : Name ?? string.Empty;
}

/// <summary>Ref normalization (SM 3.3). Performed by the API only.</summary>
public static partial class RefNormalizer
{
    public const int MaxNameLength = 255;

    [GeneratedRegex("^[0-9a-fA-F]{40}$")]
    private static partial Regex FullSha();

    /// <summary>Parses the <c>refType</c> input. Returns null for absent/empty; throws invalid_request for unknown values.</summary>
    public static RefType? ParseRefType(string? refType, string fieldName = "refType")
    {
        if (string.IsNullOrEmpty(refType)) return null;
        return refType switch
        {
            "branch" => RefType.Branch,
            "tag" => RefType.Tag,
            "commit" => RefType.Commit,
            // Contract gap: SM 3.3 assumes refType is one of the enum values. An unknown value is treated as a
            // mistyped field (invalid_request with a per-field message) rather than invalid_ref.
            _ => throw ProblemException.InvalidRequest($"'{refType}' is not a valid refType. Use branch, tag or commit.",
                fieldName, "Must be one of: branch, tag, commit."),
        };
    }

    /// <param name="refInput">Raw ref input.</param>
    /// <param name="refType">Parsed refType input or null for auto-detect.</param>
    /// <param name="knownPointer">Answers whether the repository has a known (branch, tag) pointer with the given name. May be null.</param>
    public static NormalizedRef Normalize(string? refInput, RefType? refType, Func<string, (bool HasBranch, bool HasTag)>? knownPointer = null)
    {
        var r = refInput?.Trim();

        // 1. Absent/empty means default branch.
        if (string.IsNullOrEmpty(r))
        {
            if (refType is not null)
                throw new ProblemException(ProblemCodes.InvalidRef, "'refType' was given without 'ref'. Omit refType to use the default branch.");
            return NormalizedRef.DefaultBranch;
        }

        switch (refType)
        {
            case RefType.Commit:
                if (!FullSha().IsMatch(r))
                    throw new ProblemException(ProblemCodes.InvalidRef,
                        $"'{Shorten(r)}' is not a full 40-character commit SHA. Abbreviated SHAs are not supported.");
                return new NormalizedRef(RefType.Commit, r.ToLowerInvariant());
            case RefType.Branch:
                return new NormalizedRef(RefType.Branch, ValidateName(StripPrefix(r, "refs/heads/")));
            case RefType.Tag:
                return new NormalizedRef(RefType.Tag, ValidateName(StripPrefix(r, "refs/tags/")));
        }

        // 5. Auto-detect.
        if (r.StartsWith("refs/heads/", StringComparison.Ordinal))
            return new NormalizedRef(RefType.Branch, ValidateName(r["refs/heads/".Length..]));
        if (r.StartsWith("refs/tags/", StringComparison.Ordinal))
            return new NormalizedRef(RefType.Tag, ValidateName(r["refs/tags/".Length..]));
        if (FullSha().IsMatch(r))
            return new NormalizedRef(RefType.Commit, r.ToLowerInvariant());

        var name = ValidateName(r);
        var known = knownPointer?.Invoke(name) ?? (false, false);
        if (known.HasBranch) return new NormalizedRef(RefType.Branch, name);
        if (known.HasTag) return new NormalizedRef(RefType.Tag, name);
        return new NormalizedRef(RefType.Branch, name, Tentative: true);
    }

    private static string StripPrefix(string value, string prefix) =>
        value.StartsWith(prefix, StringComparison.Ordinal) ? value[prefix.Length..] : value;

    /// <summary>Branch/tag name rules of SM 3.3 step 6.</summary>
    public static string ValidateName(string name)
    {
        string? problem = null;
        if (name.Length is 0 or > MaxNameLength) problem = $"must be 1 to {MaxNameLength} characters";
        else if (name.Any(c => c < 0x20 || c == 0x7F)) problem = "must not contain control characters";
        else if (name.IndexOfAny([' ', '~', '^', ':', '?', '*', '[', '\\']) >= 0) problem = "must not contain space, ~, ^, :, ?, *, [ or \\";
        else if (name.Contains("..", StringComparison.Ordinal)) problem = "must not contain '..'";
        else if (name.Contains("@{", StringComparison.Ordinal)) problem = "must not contain '@{'";
        else if (name.StartsWith('/') || name.EndsWith('/')) problem = "must not start or end with '/'";
        else if (name.EndsWith('.')) problem = "must not end with '.'";
        else if (name.EndsWith(".lock", StringComparison.Ordinal)) problem = "must not end with '.lock'";

        if (problem is not null)
            throw new ProblemException(ProblemCodes.InvalidRef, $"'{Shorten(name)}' is not a valid branch or tag name: it {problem}.");
        return name;
    }

    private static string Shorten(string s)
    {
        var clean = new string(s.Where(c => c >= 0x20 && c != 0x7F).ToArray());
        return clean.Length <= 80 ? clean : clean[..80] + "...";
    }
}
