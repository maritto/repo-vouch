using RepoVouch.Core.Domain;

namespace RepoVouch.Core.Review;

/// <summary>The aggregate verdict of several model reviews (SM 6.8).</summary>
public static class Vote
{
    /// <summary>
    /// Majority of the given verdicts; a tie resolves to the most severe of the tied verdicts (unsafe above scary above safe).
    /// With one verdict this is that verdict.
    /// </summary>
    public static Verdict Majority(IEnumerable<Verdict> verdicts)
    {
        var counts = Count(verdicts);
        if (counts.Safe + counts.Scary + counts.Unsafe == 0) throw new ArgumentException("At least one verdict is needed.", nameof(verdicts));
        var max = Math.Max(counts.Safe, Math.Max(counts.Scary, counts.Unsafe));
        // Checked from the most severe down, so a tie goes to the more severe verdict.
        if (counts.Unsafe == max) return Verdict.Unsafe;
        if (counts.Scary == max) return Verdict.Scary;
        return Verdict.Safe;
    }

    public static (int Safe, int Scary, int Unsafe) Count(IEnumerable<Verdict> verdicts)
    {
        int safe = 0, scary = 0, @unsafe = 0;
        foreach (var v in verdicts)
        {
            switch (v)
            {
                case Verdict.Safe: safe++; break;
                case Verdict.Scary: scary++; break;
                default: @unsafe++; break;
            }
        }
        return (safe, scary, @unsafe);
    }
}
