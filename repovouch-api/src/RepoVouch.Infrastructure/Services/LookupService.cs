using Microsoft.EntityFrameworkCore;
using RepoVouch.Core.Contracts;
using RepoVouch.Core.Domain;
using RepoVouch.Infrastructure.Configuration;
using RepoVouch.Infrastructure.Data;

namespace RepoVouch.Infrastructure.Services;

/// <summary>Internal result of the lookup decision procedure (SM 9.3), shared by lookup and deduplication.</summary>
public sealed class LookupEvaluation
{
    public required RepositoryIdentity Identity { get; init; }
    public RepositoryRecord? Repository { get; init; }
    public required NormalizedRef Ref { get; init; }
    public required List<RefPointerRecord> Pointers { get; init; }
    public required LookupMatch Match { get; init; }
    public string? Reason { get; init; }
    /// <summary>Commit C of SM 9.3, or the stale pointer's commit.</summary>
    public string? ResolvedCommitSha { get; init; }
    public RefPointerRecord? Pointer { get; init; }
    /// <summary>Latest report of the resolved commit when confirmed.</summary>
    public ReportRecord? Report { get; init; }
    public bool ReportIsCurrent { get; init; }
    /// <summary>Model IDs with a completed review among the report's members (SM 6.8).</summary>
    public IReadOnlySet<string> ReportCompletedModels { get; init; } = new HashSet<string>();
    /// <summary>Queued or running requests with the same ref key, oldest first.</summary>
    public IReadOnlyList<CheckRequestRecord> ActiveRequests { get; init; } = [];
    public required string DefaultModelId { get; init; }
    public required DateTime EvaluatedAt { get; init; }

    /// <summary>The oldest active request with the same ref key (SM 9.4 <c>pendingRequest</c>).</summary>
    public CheckRequestRecord? PendingRequest => ActiveRequests.Count > 0 ? ActiveRequests[0] : null;

    /// <summary>Whether the confirmed report is current and has a completed review by every given model (SM 8.5 row 2).</summary>
    public bool Covers(IReadOnlyCollection<string> models) =>
        Match == LookupMatch.Confirmed && ReportIsCurrent && models.All(ReportCompletedModels.Contains);

    /// <summary>An active request with the same ref key whose models include all given models (SM 8.5 row 1).</summary>
    public CheckRequestRecord? ActiveRequestFor(IReadOnlyCollection<string> models) =>
        ActiveRequests.FirstOrDefault(r => models.All(r.ModelList(DefaultModelId).Contains));

    /// <summary>SM 9.4: a submission without models (the default model) would be created.</summary>
    public bool CanRequestCheck => ActiveRequestFor([DefaultModelId]) is null && !Covers([DefaultModelId]);
}

public sealed class LookupService(RepoVouchDbContext db, RepoVouchSettings settings, ReadModel readModel, TimeProvider time)
{
    public RepositoryIdentity NormalizeRepository(string? input) =>
        RepositoryNormalizer.Normalize(input, settings.SupportedHosts, settings.DefaultHost);

    public Task<RepositoryRecord?> FindRepositoryAsync(RepositoryIdentity id, CancellationToken ct) =>
        db.Repositories.SingleOrDefaultAsync(r => r.HostKey == id.HostKey && r.OwnerKey == id.OwnerKey && r.NameKey == id.NameKey, ct);

    /// <summary>Normalizes the ref against the repository's known pointers (SM 3.3 step 5.4) and evaluates SM 9.3.</summary>
    public async Task<LookupEvaluation> EvaluateAsync(RepositoryIdentity id, string? refInput, RefType? refType, CancellationToken ct)
    {
        var repo = await FindRepositoryAsync(id, ct);
        var pointers = repo is null
            ? []
            : await db.RefPointers.AsNoTracking().Where(p => p.RepositoryId == repo.Id).ToListAsync(ct);
        var nref = RefNormalizer.Normalize(refInput, refType, name => (
            pointers.Any(p => p.Type == RefType.Branch && p.Name == name),
            pointers.Any(p => p.Type == RefType.Tag && p.Name == name)));
        return await EvaluateAsync(id, repo, pointers, nref, ct);
    }

    public async Task<LookupEvaluation> EvaluateAsync(RepositoryIdentity id, RepositoryRecord? repo, List<RefPointerRecord> pointers,
        NormalizedRef nref, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        List<CheckRequestRecord> active = [];
        if (repo is not null)
        {
            var keyName = nref.KeyName;
            active = await db.CheckRequests.AsNoTracking()
                .Where(r => r.RepositoryId == repo.Id && r.RefType == nref.Type && r.RefName == keyName &&
                            (r.Status == CheckStatus.Queued || r.Status == CheckStatus.Running))
                .ToListAsync(ct);
            active = active.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
        }

        LookupEvaluation Result(LookupMatch match, string? reason, string? commit = null, RefPointerRecord? pointer = null,
            ReportRecord? report = null, bool current = false, IReadOnlySet<string>? completedModels = null) => new()
        {
            Identity = id, Repository = repo, Ref = nref, Pointers = pointers, Match = match, Reason = reason,
            ResolvedCommitSha = commit, Pointer = pointer, Report = report, ReportIsCurrent = current,
            ReportCompletedModels = completedModels ?? new HashSet<string>(), ActiveRequests = active,
            DefaultModelId = settings.DefaultModel.Id, EvaluatedAt = now,
        };

        // Pointer of a named ref (default branch: that branch's pointer), fresh or stale.
        RefPointerRecord? FindPointer()
        {
            if (repo is null || nref.Type == RefType.Commit) return null;
            var refName = nref.Type == RefType.DefaultBranch ? repo.DefaultBranch : nref.Name;
            var refKind = nref.Type == RefType.Tag ? RefType.Tag : RefType.Branch;
            return refName is null ? null : pointers.FirstOrDefault(p => p.Type == refKind && p.Name == refName);
        }

        // 1. Unknown repository or no reports. (A pointer can exist when checks resolved the ref but then failed.)
        if (repo is null || !await db.Reports.AnyAsync(r => r.RepositoryId == repo.Id, ct))
        {
            var knownPointer = FindPointer();
            return Result(LookupMatch.RepositoryUnchecked, LookupReasons.RepositoryNotChecked,
                nref.Type == RefType.Commit ? nref.Name : knownPointer?.CommitSha, knownPointer);
        }

        // 2. Determine commit C.
        string commit;
        RefPointerRecord? ptr = null;
        if (nref.Type == RefType.Commit)
        {
            commit = nref.Name!;
        }
        else
        {
            ptr = FindPointer();
            if (ptr is null) return Result(LookupMatch.RefUnconfirmed, LookupReasons.RefNotSeen);
            if ((now - ptr.ObservedAt).TotalSeconds > settings.RefFreshnessSeconds)
                return Result(LookupMatch.RefUnconfirmed, LookupReasons.RefStale, ptr.CommitSha, ptr);
            commit = ptr.CommitSha;
        }

        // 3. Latest report of C.
        var report = await LatestReportOfCommitAsync(repo.Id, commit, ct);
        if (report is null) return Result(LookupMatch.RefUnconfirmed, LookupReasons.CommitNotChecked, commit, ptr);
        return Result(LookupMatch.Confirmed, null, commit, ptr, report, ReadModel.IsCurrent(report), await CompletedModelsAsync(report, ct));
    }

    /// <summary>Model IDs with a completed review among the members of a report (SM 6.8).</summary>
    public async Task<IReadOnlySet<string>> CompletedModelsAsync(ReportRecord report, CancellationToken ct)
    {
        var ids = ReadModel.ReviewIds(report);
        var models = await db.ModelReviews.AsNoTracking()
            .Where(r => ids.Contains(r.Id) && r.Status == ModelReviewStatus.Completed)
            .Select(r => r.ModelId).ToListAsync(ct);
        return models.ToHashSet(StringComparer.Ordinal);
    }

    public Task<ReportRecord?> LatestReportOfCommitAsync(string repositoryId, string commitSha, CancellationToken ct) =>
        db.Reports.AsNoTracking()
            .Where(r => r.RepositoryId == repositoryId && r.CommitSha == commitSha)
            .OrderByDescending(r => r.CompletedAt).ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);

    public async Task<LookupResultDto> ToDtoAsync(LookupEvaluation ev, CancellationToken ct)
    {
        var repo = ev.Repository;
        var repoDto = repo is null ? ReadModel.Repository(ev.Identity) : ReadModel.Repository(repo);
        var report = ev.Report is not null && repo is not null
            ? ReadModel.Full(ev.Report, repo, ev.Pointers, await readModel.ReviewsOfAsync([ev.Report], ct))
            : null;

        RelatedDto? related = null;
        if (ev.Match == LookupMatch.RefUnconfirmed && repo is not null)
        {
            ReportSummaryDto? refLast = null;
            if (ev.Reason == LookupReasons.RefStale && ev.ResolvedCommitSha is not null)
            {
                var r = await LatestReportOfCommitAsync(repo.Id, ev.ResolvedCommitSha, ct);
                if (r is not null) refLast = ReadModel.Summary(r, repo, ev.Pointers, await readModel.ReviewsOfAsync([r], ct));
            }

            ReportSummaryDto? defaultBranch = null;
            if (repo.DefaultBranch is not null)
            {
                var dbPtr = ev.Pointers.FirstOrDefault(p => p.Type == RefType.Branch && p.Name == repo.DefaultBranch);
                if (dbPtr is not null)
                {
                    var r = await LatestReportOfCommitAsync(repo.Id, dbPtr.CommitSha, ct);
                    if (r is not null) defaultBranch = ReadModel.Summary(r, repo, ev.Pointers, await readModel.ReviewsOfAsync([r], ct));
                }
            }

            var latest = await db.Reports.AsNoTracking().Where(r => r.RepositoryId == repo.Id)
                .OrderByDescending(r => r.CompletedAt).ThenByDescending(r => r.Id).FirstAsync(ct);
            var commitCount = await db.Reports.Where(r => r.RepositoryId == repo.Id).Select(r => r.CommitSha).Distinct().CountAsync(ct);
            related = new RelatedDto
            {
                RefLastReport = refLast,
                DefaultBranchReport = defaultBranch,
                LatestReport = ReadModel.Summary(latest, repo, ev.Pointers, await readModel.ReviewsOfAsync([latest], ct)),
                ReportedCommitCount = commitCount,
            };
        }

        CheckRequestDto? pending = ev.PendingRequest is null ? null : await readModel.CheckRequestAsync(ev.PendingRequest, ct);

        return new LookupResultDto
        {
            Match = ev.Match,
            Reason = ev.Reason,
            Repository = repoDto,
            Ref = ReadModel.Ref(ev.Ref.Type, ev.Ref.KeyName, repo),
            ResolvedCommitSha = ev.Ref.Type == RefType.Commit ? ev.Ref.Name : ev.Pointer?.CommitSha,
            RefObservedAt = ev.Ref.Type == RefType.Commit ? null : ev.Pointer?.ObservedAt,
            Report = report,
            Related = related,
            PendingRequest = pending,
            CanRequestCheck = ev.CanRequestCheck,
            EvaluatedAt = ev.EvaluatedAt,
        };
    }
}
