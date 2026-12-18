using RepoVouch.Core.Domain;

namespace RepoVouch.Core.Review;

/// <summary>
/// Runs the review of one commit: at most two reviewer requests (the second after an invalid or cut-off answer), then
/// validation (SM 6.5). Never invents a verdict: everything else ends in <see cref="ReviewFailedException"/> (SM 6.6).
/// </summary>
public sealed class ReviewRunner(IRepositoryReviewer reviewer)
{
    public const string DeclinedMessage = "The reviewer model declined to review this repository. No verdict was produced.";

    public async Task<(ReviewResult Result, string Model)> RunAsync(ReviewRequest request, LocationUrlBuilder urlFor, CancellationToken ct)
    {
        string problem;
        string? lastModel = null;
        var attempt = request;
        for (var i = 1; ; i++)
        {
            var answer = await reviewer.ReviewAsync(attempt, ct);
            lastModel = answer.Model;
            switch (answer.Kind)
            {
                case ReviewerAnswerKind.Declined:
                    throw new ReviewFailedException(FailureCodes.ReviewDeclined, DeclinedMessage) { Model = answer.Model };
                case ReviewerAnswerKind.CutOff:
                    problem = "It was cut off by the output length limit. Keep the answer and your reasoning concise.";
                    break;
                default:
                    var validation = ReviewOutput.Validate(answer.Json, request.Files, urlFor);
                    if (validation.Result is { } result) return (result, answer.Model);
                    problem = validation.Problem!;
                    break;
            }

            if (i == 2)
                throw new ReviewFailedException(FailureCodes.ReviewInvalid,
                    $"The reviewer's answer was unusable twice. Last problem: {problem}") { Model = lastModel };
            attempt = request with { IsRetry = true, RetryNote = problem };
        }
    }
}
