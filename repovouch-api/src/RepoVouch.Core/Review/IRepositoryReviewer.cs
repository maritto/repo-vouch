namespace RepoVouch.Core.Review;

/// <summary>
/// The LLM that reviews one commit (SM 6.6). The reference implementation calls the Anthropic API; a fork can add another
/// provider behind this interface. Implementations never see anything but the file list and the selected file contents.
/// </summary>
public interface IRepositoryReviewer
{
    /// <summary>Whether the reviewer has what it needs to run (for example an API key). Drives <c>review.available</c>.</summary>
    bool IsConfigured { get; }

    /// <summary>
    /// Sends one review request. Returns the model's raw JSON answer (SM 6.5), or that it declined or was cut off.
    /// Throws <see cref="ReviewFailedException"/> when the provider cannot be used (unreachable, rate limited, rejected the request).
    /// </summary>
    Task<ReviewerAnswer> ReviewAsync(ReviewRequest request, CancellationToken cancellationToken);
}

/// <summary>What the reviewer is asked to read.</summary>
public sealed record ReviewRequest
{
    public required string RepositorySlug { get; init; }
    public required string CommitSha { get; init; }
    public required FileSelection Files { get; init; }

    /// <summary>True on the second request of a check; the reviewer may allow a longer answer.</summary>
    public bool IsRetry { get; init; }

    /// <summary>Why the previous answer was rejected, told to the model on the retry.</summary>
    public string? RetryNote { get; init; }
}

public enum ReviewerAnswerKind
{
    /// <summary>The model answered; <see cref="ReviewerAnswer.Json"/> still has to be validated.</summary>
    Answered,

    /// <summary>The model (and any fallback model) declined to review the content.</summary>
    Declined,

    /// <summary>The answer was cut off by the output limit.</summary>
    CutOff,
}

/// <param name="Model">ID of the model that produced the answer, as reported by the provider.</param>
public sealed record ReviewerAnswer(ReviewerAnswerKind Kind, string Model, string? Json = null);

/// <summary>A review that ends the check attempt without a report.</summary>
/// <param name="FailureCode">SM 8.4 failure code.</param>
/// <param name="RetryInWorker">True for transient provider problems that the worker retries within its attempts.</param>
public sealed class ReviewFailedException(string failureCode, string message, bool retryInWorker = false, Exception? inner = null)
    : Exception(message, inner)
{
    public string FailureCode { get; } = failureCode;
    public bool RetryInWorker { get; } = retryInWorker;

    /// <summary>The model that gave the last (declined or unusable) answer, when there was one.</summary>
    public string? Model { get; init; }
}
