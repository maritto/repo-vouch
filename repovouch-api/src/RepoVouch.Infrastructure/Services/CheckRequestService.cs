using Microsoft.EntityFrameworkCore;
using RepoVouch.Core.Domain;
using RepoVouch.Infrastructure.Configuration;
using RepoVouch.Infrastructure.Data;
using RepoVouch.Infrastructure.Worker;

namespace RepoVouch.Infrastructure.Services;

/// <summary>Who submitted a request.</summary>
public sealed record Requester(RequesterKind Kind, string? TokenId)
{
    public static readonly Requester Anonymous = new(RequesterKind.Anonymous, null);
}

/// <summary>Deduplication (SM 8.5), creation and cancellation of check requests.</summary>
public sealed class CheckRequestService(
    RepoVouchDbContext db,
    RepoVouchSettings settings,
    LookupService lookup,
    RunningChecks runningChecks,
    WorkerSignal workerSignal,
    TimeProvider time)
{
    /// <summary>
    /// Serializes the dedup-then-create section of submissions. v1 runs a single API process (README), so an
    /// in-process lock is sufficient to guarantee that one ref key never gets two active requests.
    /// </summary>
    public static readonly SemaphoreSlim SubmissionLock = new(1, 1);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Units of the checks bucket a created submission costs (SM 8.5, 10.4): one per requested model without a completed review in the
    /// current report of the resolved commit; every requested model when there is no such report or the submission is forced.
    /// </summary>
    public static int UnitsFor(LookupEvaluation ev, IReadOnlyList<string> models, bool force) =>
        !force && ev.Match == LookupMatch.Confirmed && ev.ReportIsCurrent
            ? Math.Max(1, models.Count(m => !ev.ReportCompletedModels.Contains(m)))
            : models.Count;

    /// <summary>Rows 1 and 2 of SM 8.5 for the requested models. Returns null when the submission would be <c>created</c>.</summary>
    public async Task<(Disposition Disposition, CheckRequestRecord Request)?> TryDeduplicateAsync(LookupEvaluation ev, IReadOnlyList<string> models,
        bool force, Requester requester, CancellationToken ct)
    {
        // Row 1: an active request for the same ref key that runs every requested model (also applies to forced submissions).
        if (ev.ActiveRequestFor(models) is { } pending)
        {
            var active = await db.CheckRequests.AsNoTracking().SingleAsync(r => r.Id == pending.Id, ct);
            return (Disposition.Joined, active);
        }

        // Row 2: confirmed with a current report that has a completed review by every requested model, not forced.
        if (!force && ev.Covers(models) && ev.Report is not null && ev.Repository is not null)
        {
            var keyName = ev.Ref.KeyName;
            var reportId = ev.Report.Id;
            var existing = await db.CheckRequests.AsNoTracking()
                .Where(r => r.RepositoryId == ev.Repository.Id && r.RefType == ev.Ref.Type && r.RefName == keyName &&
                            r.Status == CheckStatus.Completed && r.ReportId == reportId)
                .OrderByDescending(r => r.FinishedAt).ThenByDescending(r => r.Id)
                .FirstOrDefaultAsync(ct);
            if (existing is not null) return (Disposition.AlreadyCurrent, existing);

            // The commit was checked through a different ref: create a completed request directly, without queueing.
            var now = Now;
            var completed = new CheckRequestRecord
            {
                Id = Ids.NewRequestId(new DateTimeOffset(now)),
                Status = CheckStatus.Completed,
                RepositoryId = ev.Repository.Id,
                RefType = ev.Ref.Type,
                Models = string.Join(',', models),
                RefName = keyName,
                RefTentative = ev.Ref.Tentative,
                ResolvedCommitSha = ev.Report.CommitSha,
                ReportId = ev.Report.Id,
                CreatedAt = now,
                StartedAt = now,
                FinishedAt = now,
                Attempts = 0,
                Forced = false,
                RequesterKind = requester.Kind,
                RequesterTokenId = requester.TokenId,
            };
            db.CheckRequests.Add(completed);
            await db.SaveChangesAsync(ct);
            return (Disposition.AlreadyCurrent, completed);
        }

        return null;
    }

    public Task<int> QueuedCountAsync(CancellationToken ct) => db.CheckRequests.CountAsync(r => r.Status == CheckStatus.Queued, ct);

    /// <summary>Row 3 of SM 8.5: creates a queued request (and the repository record if new).</summary>
    public async Task<CheckRequestRecord> CreateAsync(LookupEvaluation ev, IReadOnlyList<string> models, bool force, Requester requester,
        CancellationToken ct)
    {
        var now = Now;
        var at = new DateTimeOffset(now);
        var repoId = ev.Repository?.Id;
        if (ev.Repository is null)
        {
            var existing = await lookup.FindRepositoryAsync(ev.Identity, ct);
            if (existing is null)
            {
                var repo = new RepositoryRecord { Id = Ids.NewRepositoryId(at), CreatedAt = now };
                repo.SetIdentity(ev.Identity.Host, ev.Identity.Owner, ev.Identity.Name);
                db.Repositories.Add(repo);
                existing = repo;
            }
            repoId = existing.Id;
        }

        var request = new CheckRequestRecord
        {
            Id = Ids.NewRequestId(at),
            Status = CheckStatus.Queued,
            RepositoryId = repoId!,
            RefType = ev.Ref.Type,
            Models = string.Join(',', models),
            RefName = ev.Ref.KeyName,
            RefTentative = ev.Ref.Tentative,
            ResolvedCommitSha = ev.Ref.Type == RefType.Commit ? ev.Ref.Name : null,
            CreatedAt = now,
            Forced = force,
            RequesterKind = requester.Kind,
            RequesterTokenId = requester.TokenId,
        };
        db.CheckRequests.Add(request);
        await db.SaveChangesAsync(ct);
        workerSignal.Notify();
        return request;
    }

    /// <summary>Operator cancel (admin.md 3.7).</summary>
    public async Task<CheckRequestRecord> CancelAsync(string requestId, CancellationToken ct)
    {
        var request = Ids.IsValid(requestId, Ids.RequestPrefix)
            ? await db.CheckRequests.SingleOrDefaultAsync(r => r.Id == requestId, ct)
            : null;
        if (request is null) throw ProblemException.NotFound($"No check request with ID '{Truncate(requestId)}' exists.");
        if (request.Status is CheckStatus.Completed or CheckStatus.Failed)
            throw new ProblemException(ProblemCodes.Conflict,
                $"Check request {request.Id} is already {request.Status.ToString().ToLowerInvariant()} and cannot be cancelled.");

        request.Status = CheckStatus.Failed;
        request.FailureCode = FailureCodes.Cancelled;
        request.FailureMessage = "Cancelled by an operator.";
        request.FailureRetryable = true;
        request.FinishedAt = Now;
        request.NotBefore = null;
        await db.SaveChangesAsync(ct);
        runningChecks.Cancel(request.Id);
        return request;
    }

    private static string Truncate(string s) => s.Length <= 64 ? s : s[..64] + "...";

    internal RepoVouchSettings Settings => settings;
}
