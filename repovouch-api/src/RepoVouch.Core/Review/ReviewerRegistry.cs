namespace RepoVouch.Core.Review;

/// <summary>One configured review model (SM 6.7) and the reviewer that calls it.</summary>
/// <param name="Id">Model ID (SM 1.4), what callers pass in <c>models</c>.</param>
/// <param name="Provider">Open enum, see <see cref="Domain.ModelProviders"/>.</param>
/// <param name="Model">The provider's model name.</param>
public sealed record ReviewModel(string Id, string Provider, string Model, bool IsDefault, long InputBudgetTokens, IRepositoryReviewer Reviewer);

/// <summary>The configured review models, in the operator's order. Exactly one is the default.</summary>
public interface IReviewerRegistry
{
    IReadOnlyList<ReviewModel> Models { get; }
    ReviewModel Default { get; }
    ReviewModel? Find(string id);
}

public sealed class ReviewerRegistry : IReviewerRegistry
{
    private readonly Dictionary<string, ReviewModel> _byId;

    public ReviewerRegistry(IEnumerable<ReviewModel> models)
    {
        Models = models.ToList();
        if (Models.Count == 0) throw new ArgumentException("At least one review model is needed.", nameof(models));
        if (Models.Count(m => m.IsDefault) != 1) throw new ArgumentException("Exactly one review model must be the default.", nameof(models));
        _byId = Models.ToDictionary(m => m.Id, StringComparer.Ordinal);
        Default = Models.Single(m => m.IsDefault);
    }

    public IReadOnlyList<ReviewModel> Models { get; }
    public ReviewModel Default { get; }
    public ReviewModel? Find(string id) => _byId.GetValueOrDefault(id);
}
