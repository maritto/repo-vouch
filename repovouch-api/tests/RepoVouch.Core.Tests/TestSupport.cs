using System.Text;
using RepoVouch.Core.Review;

namespace RepoVouch.Core.Tests;

/// <summary>Files in a temp directory, listed as a snapshot for file selection.</summary>
public sealed class TempSnapshot : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "repovouch-tests", Guid.NewGuid().ToString("N"));

    public TempSnapshot() => Directory.CreateDirectory(Root);

    public TempSnapshot Add(string path, string content) => AddBytes(path, Encoding.UTF8.GetBytes(content));

    public TempSnapshot AddBytes(string path, byte[] content)
    {
        var full = Path.Combine(Root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
        return this;
    }

    /// <summary>A text file of exactly <paramref name="bytes"/> bytes and the given line count (at least 1).</summary>
    public TempSnapshot AddSized(string path, int bytes, int lines = 1)
    {
        var sb = new StringBuilder();
        for (var i = 1; i < lines; i++) sb.Append('\n');
        sb.Append('x', Math.Max(0, bytes - sb.Length));
        return Add(path, sb.ToString());
    }

    public IReadOnlyList<SnapshotFile> Files =>
        Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
            .Select(p => new SnapshotFile(Path.GetRelativePath(Root, p).Replace('\\', '/'), p, new FileInfo(p).Length))
            .ToList();

    public FileSelection Select(long budgetTokens = 750_000) => FileSelector.Select(Files, budgetTokens);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Scripted reviewer: returns the queued answers in order and records the requests.</summary>
public sealed class ScriptedReviewer(params ReviewerAnswer[] answers) : IRepositoryReviewer
{
    private readonly Queue<ReviewerAnswer> _answers = new(answers);
    public List<ReviewRequest> Requests { get; } = [];
    public bool IsConfigured => true;

    public Task<ReviewerAnswer> ReviewAsync(ReviewRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return Task.FromResult(_answers.Dequeue());
    }
}
