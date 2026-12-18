using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RepoVouch.Core.Contracts;
using RepoVouch.Core.Domain;
using RepoVouch.Core.Review;
using RepoVouch.Infrastructure.Configuration;
using RepoVouch.Infrastructure.Data;

namespace RepoVouch.Infrastructure.Services;

/// <summary>Model reviews by ID, as loaded for a set of reports.</summary>
public sealed class ReviewLookup(IReadOnlyDictionary<string, ModelReviewRecord> byId)
{
    public static readonly ReviewLookup Empty = new(new Dictionary<string, ModelReviewRecord>());

    /// <summary>The members of a report (SM 6.8), in member order.</summary>
    public List<ModelReviewRecord> Members(ReportRecord report) =>
        ReadModel.ReviewIds(report).Select(id => byId.GetValueOrDefault(id)).OfType<ModelReviewRecord>().ToList();
}

/// <summary>Maps stored records to the wire model of shared-model.md.</summary>
public sealed class ReadModel(RepoVouchDbContext db, RepoVouchSettings settings)
{
    private static readonly JsonSerializerOptions Json = RepoVouchJson.Options;

    public static RepositoryDto Repository(RepositoryRecord r) => new()
    {
        Id = r.Id, Host = r.Host, Owner = r.Owner, Name = r.Name,
        Slug = $"{r.Host}/{r.Owner}/{r.Name}", Url = $"https://{r.Host}/{r.Owner}/{r.Name}", DefaultBranch = r.DefaultBranch,
    };

    public static RepositoryDto Repository(RepositoryIdentity id) => new()
    {
        Id = null, Host = id.Host, Owner = id.Owner, Name = id.Name, Slug = id.Slug, Url = id.Url, DefaultBranch = null,
    };

    public static RefDto Ref(RefType type, string keyName, RepositoryRecord? repo) => new()
    {
        Type = type,
        Name = type == RefType.DefaultBranch ? repo?.DefaultBranch : keyName,
    };

    public static List<ObservedRefDto> ObservedRefs(string commitSha, IEnumerable<RefPointerRecord> repoPointers) =>
        repoPointers.Where(p => p.CommitSha == commitSha)
            .OrderBy(p => p.Type).ThenBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => new ObservedRefDto { Type = p.Type, Name = p.Name, ObservedAt = p.ObservedAt })
            .ToList();

    public static List<string> ReviewIds(ReportRecord report) =>
        JsonSerializer.Deserialize<List<string>>(report.ReviewIdsJson, Json) ?? [];

    /// <summary>Loads the member reviews of the given reports in one query.</summary>
    public async Task<ReviewLookup> ReviewsOfAsync(IEnumerable<ReportRecord> reports, CancellationToken ct)
    {
        var ids = reports.SelectMany(ReviewIds).Distinct().ToList();
        if (ids.Count == 0) return ReviewLookup.Empty;
        var reviews = await db.ModelReviews.AsNoTracking().Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        return new ReviewLookup(reviews);
    }

    public static VoteTallyDto Votes(IEnumerable<ModelReviewRecord> members)
    {
        var (safe, scary, @unsafe) = Vote.Count(members
            .Where(m => m.Status == ModelReviewStatus.Completed && m.Verdict is not null)
            .Select(m => m.Verdict!.Value));
        return new VoteTallyDto { Safe = safe, Scary = scary, Unsafe = @unsafe };
    }

    public static ReviewerResultDto Reviewer(ModelReviewRecord r) => new()
    {
        ReviewId = r.Id,
        ModelId = r.ModelId,
        Provider = r.Provider,
        Model = r.Model,
        Status = r.Status,
        Verdict = r.Status == ModelReviewStatus.Completed ? r.Verdict : null,
        FailureCode = r.Status == ModelReviewStatus.Failed ? r.FailureCode ?? FailureCodes.InternalError : null,
    };

    public static ModelReviewDto ModelReview(ModelReviewRecord r)
    {
        var completed = r.Status == ModelReviewStatus.Completed;
        var code = r.FailureCode ?? FailureCodes.InternalError;
        return new ModelReviewDto
        {
            Id = r.Id,
            CommitSha = r.CommitSha,
            ModelId = r.ModelId,
            Provider = r.Provider,
            Model = r.Model,
            Status = r.Status,
            Verdict = completed ? r.Verdict : null,
            Summary = completed ? r.Summary : null,
            Reasons = completed ? JsonSerializer.Deserialize<List<ReasonDto>>(r.ReasonsJson, Json) ?? [] : [],
            Coverage = completed && r.Coverage is { } c
                ? new CoverageDto { Status = c, FilesReviewed = r.FilesReviewed, FilesSkipped = r.FilesSkipped }
                : null,
            Failure = completed
                ? null
                : new FailureDto { Code = code, Message = r.FailureMessage ?? "The review failed.", Retryable = FailureCodes.IsRetryable(code) },
            EngineVersion = r.EngineVersion,
            StartedAt = r.StartedAt,
            FinishedAt = r.FinishedAt,
        };
    }

    public static ReportSummaryDto Summary(ReportRecord r, RepositoryRecord repo, IEnumerable<RefPointerRecord> repoPointers, ReviewLookup reviews)
    {
        var members = reviews.Members(r);
        return new ReportSummaryDto
        {
            Id = r.Id,
            Repository = Repository(repo),
            CommitSha = r.CommitSha,
            CommitDate = r.CommitDate,
            Refs = ObservedRefs(r.CommitSha, repoPointers),
            Verdict = r.Verdict,
            Summary = r.Summary,
            Coverage = Coverage(r),
            Model = r.Model,
            EngineVersion = r.EngineVersion,
            IsLatest = r.IsLatest,
            CompletedAt = r.CompletedAt,
            Votes = Votes(members),
            Reviewers = members.Select(Reviewer).ToList(),
        };
    }

    public static ReportDto Full(ReportRecord r, RepositoryRecord repo, IEnumerable<RefPointerRecord> repoPointers, ReviewLookup reviews)
    {
        var members = reviews.Members(r);
        return new ReportDto
        {
            Id = r.Id,
            Repository = Repository(repo),
            CommitSha = r.CommitSha,
            CommitDate = r.CommitDate,
            Refs = ObservedRefs(r.CommitSha, repoPointers),
            Verdict = r.Verdict,
            Summary = r.Summary,
            Coverage = Coverage(r),
            Model = r.Model,
            EngineVersion = r.EngineVersion,
            IsLatest = r.IsLatest,
            CompletedAt = r.CompletedAt,
            Votes = Votes(members),
            Reviewers = members.Select(Reviewer).ToList(),
            StartedAt = r.StartedAt,
            Reasons = JsonSerializer.Deserialize<List<ReasonDto>>(r.ReasonsJson, Json) ?? [],
            Skipped = JsonSerializer.Deserialize<List<SkippedPathDto>>(r.SkippedJson, Json) ?? [],
            Reviews = members.Select(ModelReview).ToList(),
        };
    }

    private static CoverageDto Coverage(ReportRecord r) =>
        new() { Status = r.Coverage, FilesReviewed = r.FilesReviewed, FilesSkipped = r.FilesSkipped };

    public async Task<Dictionary<string, List<RefPointerRecord>>> PointersByRepositoryAsync(IEnumerable<string> repositoryIds, CancellationToken ct)
    {
        var ids = repositoryIds.Distinct().ToList();
        var pointers = await db.RefPointers.AsNoTracking().Where(p => ids.Contains(p.RepositoryId)).ToListAsync(ct);
        return ids.ToDictionary(id => id, id => pointers.Where(p => p.RepositoryId == id).ToList());
    }

    public async Task<List<ReportSummaryDto>> SummariesAsync(IReadOnlyList<ReportRecord> reports, CancellationToken ct)
    {
        var repoIds = reports.Select(r => r.RepositoryId).Distinct().ToList();
        var repos = await db.Repositories.AsNoTracking().Where(r => repoIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        var pointers = await PointersByRepositoryAsync(repoIds, ct);
        var reviews = await ReviewsOfAsync(reports, ct);
        return reports.Select(r => Summary(r, repos[r.RepositoryId], pointers[r.RepositoryId], reviews)).ToList();
    }

    public async Task<ReportDto?> ReportAsync(string reportId, CancellationToken ct)
    {
        var report = await db.Reports.AsNoTracking().SingleOrDefaultAsync(r => r.Id == reportId, ct);
        if (report is null) return null;
        var repo = await db.Repositories.AsNoTracking().SingleAsync(r => r.Id == report.RepositoryId, ct);
        var pointers = await db.RefPointers.AsNoTracking().Where(p => p.RepositoryId == repo.Id).ToListAsync(ct);
        return Full(report, repo, pointers, await ReviewsOfAsync([report], ct));
    }

    public static int PollAfterSeconds(CheckStatus status, int? queuePosition) => status switch
    {
        CheckStatus.Queued => Math.Clamp(5 + ((queuePosition ?? 1) - 1) * 5 / 2, 5, 60),
        CheckStatus.Running => 3,
        _ => 0,
    };

    public async Task<CheckRequestDto> CheckRequestAsync(CheckRequestRecord r, CancellationToken ct) =>
        (await CheckRequestsAsync([r], admin: false, ct))[0];

    public async Task<AdminCheckRequestDto> AdminCheckRequestAsync(CheckRequestRecord r, CancellationToken ct) =>
        (AdminCheckRequestDto)(await CheckRequestsAsync([r], admin: true, ct))[0];

    public async Task<List<CheckRequestDto>> CheckRequestsAsync(IReadOnlyList<CheckRequestRecord> requests, bool admin, CancellationToken ct)
    {
        var repoIds = requests.Select(r => r.RepositoryId).Distinct().ToList();
        var repos = await db.Repositories.AsNoTracking().Where(r => repoIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        var reportIds = requests.Where(r => r.ReportId != null).Select(r => r.ReportId!).Distinct().ToList();
        var reports = await db.Reports.AsNoTracking().Where(r => reportIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        var pointers = await PointersByRepositoryAsync(repoIds.Concat(reports.Values.Select(r => r.RepositoryId)), ct);
        foreach (var missing in reports.Values.Select(r => r.RepositoryId).Where(id => !repos.ContainsKey(id)).Distinct().ToList())
            repos[missing] = await db.Repositories.AsNoTracking().SingleAsync(r => r.Id == missing, ct);
        var reviews = await ReviewsOfAsync(reports.Values, ct);
        var defaultModel = settings.DefaultModel.Id;

        // Queue positions (FIFO by createdAt, SM 8.1).
        Dictionary<string, int> positions = new();
        if (requests.Any(r => r.Status == CheckStatus.Queued))
        {
            var queued = await db.CheckRequests.AsNoTracking().Where(r => r.Status == CheckStatus.Queued)
                .Select(r => new { r.Id, r.CreatedAt }).ToListAsync(ct);
            var ordered = queued.OrderBy(q => q.CreatedAt).ThenBy(q => q.Id, StringComparer.Ordinal).Select(q => q.Id).ToList();
            for (var i = 0; i < ordered.Count; i++) positions[ordered[i]] = i + 1;
        }

        Dictionary<string, string> tokenNames = new();
        if (admin)
        {
            var tokenIds = requests.Where(r => r.RequesterTokenId != null).Select(r => r.RequesterTokenId!).Distinct().ToList();
            tokenNames = await db.ApiTokens.AsNoTracking().Where(t => tokenIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        }

        var list = new List<CheckRequestDto>();
        foreach (var r in requests)
        {
            var repo = repos[r.RepositoryId];
            int? position = r.Status == CheckStatus.Queued ? positions.GetValueOrDefault(r.Id, 1) : null;
            int? poll = r.Status is CheckStatus.Queued or CheckStatus.Running ? PollAfterSeconds(r.Status, position) : null;
            ReportSummaryDto? summary = null;
            if (r.Status == CheckStatus.Completed && r.ReportId is not null && reports.TryGetValue(r.ReportId, out var rep))
                summary = Summary(rep, repos[rep.RepositoryId], pointers[rep.RepositoryId], reviews);
            FailureDto? failure = r.Status == CheckStatus.Failed
                ? new FailureDto
                {
                    Code = r.FailureCode ?? FailureCodes.InternalError,
                    Message = r.FailureMessage ?? "The check failed.",
                    Retryable = r.FailureRetryable ?? FailureCodes.IsRetryable(r.FailureCode ?? FailureCodes.InternalError),
                }
                : null;

            if (admin)
            {
                list.Add(new AdminCheckRequestDto
                {
                    Id = r.Id, Status = r.Status, Repository = Repository(repo), Ref = Ref(r.RefType, r.RefName, repo),
                    Models = r.ModelList(defaultModel),
                    ResolvedCommitSha = r.ResolvedCommitSha, Report = summary, Failure = failure, QueuePosition = position,
                    PollAfterSeconds = poll, CreatedAt = r.CreatedAt, StartedAt = r.StartedAt, FinishedAt = r.FinishedAt,
                    RequestedBy = new RequesterDto
                    {
                        Kind = r.RequesterKind,
                        TokenId = r.RequesterKind == RequesterKind.Token ? r.RequesterTokenId : null,
                        TokenName = r.RequesterKind == RequesterKind.Token && r.RequesterTokenId != null ? tokenNames.GetValueOrDefault(r.RequesterTokenId) : null,
                    },
                    Attempts = r.Attempts,
                    Forced = r.Forced,
                });
            }
            else
            {
                list.Add(new CheckRequestDto
                {
                    Id = r.Id, Status = r.Status, Repository = Repository(repo), Ref = Ref(r.RefType, r.RefName, repo),
                    Models = r.ModelList(defaultModel),
                    ResolvedCommitSha = r.ResolvedCommitSha, Report = summary, Failure = failure, QueuePosition = position,
                    PollAfterSeconds = poll, CreatedAt = r.CreatedAt, StartedAt = r.StartedAt, FinishedAt = r.FinishedAt,
                });
            }
        }
        return list;
    }

    /// <summary>
    /// A report is current when it is the latest of its commit and was made by this engine version (SM 7.2). Which models it covers is
    /// checked separately (SM 8.5); the provider's model name is never compared, since a fallback model may have answered.
    /// </summary>
    public static bool IsCurrent(ReportRecord report) => report.IsLatest && report.EngineVersion == ReviewPrompt.EngineVersion;
}
