using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RepoVouch.Core.Contracts;
using RepoVouch.Core.Domain;
using RepoVouch.Core.Hosts;
using RepoVouch.Core.Review;
using RepoVouch.Infrastructure.Configuration;
using RepoVouch.Infrastructure.Data;
using RepoVouch.Infrastructure.Hosts;
using RepoVouch.Infrastructure.Services;

namespace RepoVouch.Infrastructure.Worker;

/// <summary>Processes one check request: resolve (SM 3.5), reuse or review, store an immutable report.</summary>
public sealed class CheckProcessor(
    RepoVouchDbContext db,
    RepoVouchSettings settings,
    ISourceHostClient host,
    IReviewerRegistry registry,
    RunningChecks running,
    LookupService lookup,
    TimeProvider time,
    ILogger<CheckProcessor> log)
{
    public const int MaxAttempts = 3;

    /// <summary>A report lists at most this many skipped paths (SM 7.5).</summary>
    public const int MaxSkippedEntries = 100;

    private static readonly SemaphoreSlim ClaimLock = new(1, 1);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CommitLocks = new(StringComparer.Ordinal);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>Requests left in "running" by a crashed process go back to the queue.</summary>
    public async Task<int> RecoverInterruptedAsync(CancellationToken ct)
    {
        var stuck = await db.CheckRequests.Where(r => r.Status == CheckStatus.Running).ToListAsync(ct);
        foreach (var r in stuck)
        {
            if (r.Attempts >= MaxAttempts)
            {
                r.Status = CheckStatus.Failed;
                r.FailureCode = FailureCodes.InternalError;
                r.FailureMessage = "The check was interrupted too many times.";
                r.FailureRetryable = true;
                r.FinishedAt = Now;
            }
            else
            {
                r.Status = CheckStatus.Queued;
            }
        }
        await db.SaveChangesAsync(ct);
        return stuck.Count;
    }

    /// <summary>Takes the oldest eligible queued request (FIFO by createdAt) and marks it running.</summary>
    public async Task<string?> ClaimNextAsync(CancellationToken ct)
    {
        await ClaimLock.WaitAsync(ct);
        try
        {
            var now = Now;
            var next = await db.CheckRequests
                .Where(r => r.Status == CheckStatus.Queued && (r.NotBefore == null || r.NotBefore <= now))
                .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
                .FirstOrDefaultAsync(ct);
            if (next is null) return null;
            next.Status = CheckStatus.Running;
            next.Attempts++;
            next.StartedAt ??= now;
            next.NotBefore = null;
            await db.SaveChangesAsync(ct);
            return next.Id;
        }
        finally
        {
            ClaimLock.Release();
        }
    }

    /// <summary>Claims and processes one request. Returns false when the queue had nothing eligible.</summary>
    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        var id = await ClaimNextAsync(ct);
        if (id is null) return false;
        await ProcessAsync(id, ct);
        return true;
    }

    public async Task ProcessAsync(string requestId, CancellationToken stopping)
    {
        var req = await db.CheckRequests.SingleAsync(r => r.Id == requestId, stopping);
        if (req.Status != CheckStatus.Running) return;

        using var cancel = running.Register(requestId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(settings.CheckTimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, timeout.Token, cancel.Token);
        string? workDir = null;
        try
        {
            await RunAsync(req, d => workDir = d, linked.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            log.LogInformation("Check {RequestId} was cancelled by an operator; partial results discarded", requestId);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            await RequeueAsync(requestId, countAttempt: false, delay: TimeSpan.Zero);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            await FailAsync(requestId, FailureCodes.Timeout, $"The check exceeded the time limit of {settings.CheckTimeoutSeconds} seconds.");
        }
        catch (SourceHostException ex) when (!ex.Transient)
        {
            await FailAsync(requestId, ex.FailureCode, ex.Message);
        }
        catch (SnapshotTooLargeException ex)
        {
            await FailAsync(requestId, FailureCodes.RepositoryTooLarge, ex.Message);
        }
        catch (ReviewFailedException ex) when (!ex.RetryInWorker)
        {
            await FailAsync(requestId, ex.FailureCode, ex.Message);
        }
        catch (ReviewFailedException ex)
        {
            log.LogWarning("Check {RequestId}: LLM provider unavailable: {Message}", requestId, ex.Message);
            await TransientAsync(requestId, ex.FailureCode, ex.Message);
        }
        catch (SourceHostException ex)
        {
            log.LogWarning("Check {RequestId}: host unavailable: {Message}", requestId, ex.Message);
            await TransientAsync(requestId, FailureCodes.UpstreamUnavailable,
                "The source host could not be reached or rate-limited the server. " + ex.Message);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Check {RequestId} failed unexpectedly", requestId);
            await TransientAsync(requestId, FailureCodes.InternalError, "An unexpected error occurred in the check worker.");
        }
        finally
        {
            if (workDir is not null) TryDeleteDirectory(workDir);
        }
    }

    private async Task RunAsync(CheckRequestRecord req, Action<string> setWorkDir, CancellationToken ct)
    {
        var repo = await db.Repositories.SingleAsync(r => r.Id == req.RepositoryId, ct);

        // 1. Repository metadata.
        var meta = await host.GetRepositoryAsync(repo.Owner, repo.Name, ct);

        // 2. Canonical identity and default branch.
        repo = await ApplyCanonicalAsync(req, repo, meta, ct);
        repo.DefaultBranch = meta.DefaultBranch;
        await db.SaveChangesAsync(ct);

        // 3. Resolve the ref.
        string sha;
        (RefType Type, string Name)? pointer = null;
        switch (req.RefType)
        {
            case RefType.DefaultBranch:
                if (meta.DefaultBranch is null) throw new SourceHostException(SourceHostErrorKind.RepositoryEmpty, "The repository has no commits.");
                sha = await host.ResolveBranchAsync(repo.Owner, repo.Name, meta.DefaultBranch, ct);
                pointer = (RefType.Branch, meta.DefaultBranch);
                break;
            case RefType.Branch:
                try
                {
                    sha = await host.ResolveBranchAsync(repo.Owner, repo.Name, req.RefName, ct);
                    pointer = (RefType.Branch, req.RefName);
                }
                catch (SourceHostException ex) when (ex.Kind == SourceHostErrorKind.RefNotFound && req.RefTentative)
                {
                    try
                    {
                        sha = await host.ResolveTagAsync(repo.Owner, repo.Name, req.RefName, ct);
                    }
                    catch (SourceHostException tagEx) when (tagEx.Kind == SourceHostErrorKind.RefNotFound)
                    {
                        throw new SourceHostException(SourceHostErrorKind.RefNotFound,
                            $"Neither a branch nor a tag named '{req.RefName}' exists in {repo.Host}/{repo.Owner}/{repo.Name}.");
                    }
                    req.RefType = RefType.Tag; // SM 3.5: tentative branch rewritten to tag
                    pointer = (RefType.Tag, req.RefName);
                }
                break;
            case RefType.Tag:
                sha = await host.ResolveTagAsync(repo.Owner, repo.Name, req.RefName, ct);
                pointer = (RefType.Tag, req.RefName);
                break;
            default:
                sha = req.RefName;
                break;
        }

        // Verifies commit refs and provides the commit date.
        var commit = await host.GetCommitAsync(repo.Owner, repo.Name, sha, ct);
        sha = commit.Sha;

        // 4./5. Resolved SHA and pointer.
        var now = Now;
        req.ResolvedCommitSha = sha;
        req.RefTentative = false;
        if (pointer is { } p)
        {
            var existing = await db.RefPointers.SingleOrDefaultAsync(x => x.RepositoryId == repo.Id && x.Type == p.Type && x.Name == p.Name, ct);
            if (existing is null)
                db.RefPointers.Add(new RefPointerRecord { RepositoryId = repo.Id, Type = p.Type, Name = p.Name, CommitSha = sha, ObservedAt = now });
            else
            {
                existing.CommitSha = sha;
                existing.ObservedAt = now;
            }
        }
        await db.SaveChangesAsync(ct);
        ct.ThrowIfCancellationRequested();

        var models = req.ModelList(registry.Default.Id);

        // 6. Reuse a current report that has a completed review by every requested model.
        if (!req.Forced && await CoveringReportAsync(repo.Id, sha, models, ct) is { } current)
        {
            await CompleteAsync(req.Id, current.Id, null, []);
            return;
        }

        // Never review the same commit in two requests concurrently; a second request waits and reuses the results.
        var gate = CommitLocks.GetOrAdd(repo.Id + ":" + sha, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!req.Forced && await CoveringReportAsync(repo.Id, sha, models, ct) is { } reused)
            {
                await CompleteAsync(req.Id, reused.Id, null, []);
                return;
            }

            // 7. Run the models that have no result yet (SM 6.7): not in an earlier attempt of this request, and (unless forced)
            // without a current review of this commit.
            var own = await db.ModelReviews.AsNoTracking().Where(r => r.CheckRequestId == req.Id).ToListAsync(ct);
            var latestCurrent = await LatestCurrentReviewsAsync(repo.Id, sha, ct);
            var toRun = models.Where(m => own.All(o => o.ModelId != m) && (req.Forced || !latestCurrent.ContainsKey(m))).ToList();

            var fresh = new List<ModelReviewRecord>();
            var transient = new List<ReviewFailedException>();
            if (toRun.Count > 0)
            {
                var workDir = Path.Combine(Path.GetTempPath(), "repovouch", req.Id + "-" + Guid.NewGuid().ToString("N")[..8]);
                setWorkDir(workDir);
                Directory.CreateDirectory(workDir);
                var outcomes = await ReviewModelsAsync(req, repo, sha, toRun, workDir, ct);
                ct.ThrowIfCancellationRequested();
                var lastAttempt = req.Attempts >= MaxAttempts;
                foreach (var o in outcomes)
                {
                    if (o.Transient is { } t && !lastAttempt) transient.Add(t);
                    else if (o.Transient is { } given)
                        fresh.Add(Failed(req, repo, sha, o.ModelId, o.StartedAt, given.FailureCode,
                            given.Message + $" Gave up after {req.Attempts} attempts.", given.Model));
                    else fresh.Add(o.Review!);
                }
            }

            if (transient.Count > 0)
            {
                // Keep what finished for the retry; only the models without a result run again (SM 6.7).
                await SaveReviewsAsync(req.Id, fresh);
                throw transient[0];
            }

            // Members of the report (SM 6.8): requested models in request order, then the current reviews of the other models.
            var mine = own.Concat(fresh).ToList();
            var members = new List<ModelReviewRecord>();
            foreach (var m in models)
            {
                var r = mine.Where(x => x.ModelId == m).OrderBy(x => x.FinishedAt).LastOrDefault()
                        ?? latestCurrent.GetValueOrDefault(m);
                if (r is not null) members.Add(r);
            }
            members.AddRange(latestCurrent.Values.Where(r => !models.Contains(r.ModelId))
                .OrderBy(r => r.FinishedAt).ThenBy(r => r.Id, StringComparer.Ordinal));

            var requested = members.Where(r => models.Contains(r.ModelId)).ToList();
            if (requested.All(r => r.Status != ModelReviewStatus.Completed))
            {
                var first = requested.First();
                var message = requested.Count == 1
                    ? first.FailureMessage ?? "The review failed."
                    : "None of the requested models produced a review. " +
                      string.Join(" ", requested.Select(r => $"{r.ModelId}: {r.FailureMessage}"));
                await FailWithReviewsAsync(req.Id, first.FailureCode ?? FailureCodes.InternalError, message, fresh);
                return;
            }

            var report = BuildReport(repo, sha, commit.CommitDate, members, fresh);
            await CompleteAsync(req.Id, report.Id, report, fresh);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The latest report of the commit when it is current and has a completed review by every given model.</summary>
    private async Task<ReportRecord?> CoveringReportAsync(string repositoryId, string sha, IReadOnlyCollection<string> models, CancellationToken ct)
    {
        var latest = await lookup.LatestReportOfCommitAsync(repositoryId, sha, ct);
        if (latest is null || !ReadModel.IsCurrent(latest)) return null;
        var completed = await lookup.CompletedModelsAsync(latest, ct);
        return models.All(completed.Contains) ? latest : null;
    }

    /// <summary>Per model ID, the latest completed review of the commit made by the current engine version (SM 6.7).</summary>
    private async Task<Dictionary<string, ModelReviewRecord>> LatestCurrentReviewsAsync(string repositoryId, string sha, CancellationToken ct)
    {
        var engine = ReviewPrompt.EngineVersion;
        var reviews = await db.ModelReviews.AsNoTracking()
            .Where(r => r.RepositoryId == repositoryId && r.CommitSha == sha && r.Status == ModelReviewStatus.Completed && r.EngineVersion == engine)
            .ToListAsync(ct);
        return reviews.GroupBy(r => r.ModelId)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.FinishedAt).ThenBy(r => r.Id, StringComparer.Ordinal).Last());
    }

    /// <summary>SM 6.8: majority verdict (ties to the more severe), representative review, members in order.</summary>
    private ReportRecord BuildReport(RepositoryRecord repo, string sha, DateTime? commitDate, List<ModelReviewRecord> members,
        List<ModelReviewRecord> fresh)
    {
        var completed = members.Where(r => r.Status == ModelReviewStatus.Completed).ToList();
        var verdict = Vote.Majority(completed.Select(r => r.Verdict!.Value));
        var representative = completed.First(r => r.Verdict == verdict);
        var now = Now;
        return new ReportRecord
        {
            Id = Ids.NewReportId(new DateTimeOffset(now)),
            RepositoryId = repo.Id,
            CommitSha = sha,
            CommitDate = commitDate,
            Verdict = verdict,
            Summary = representative.Summary ?? "",
            Coverage = representative.Coverage ?? Coverage.Full,
            FilesReviewed = representative.FilesReviewed,
            FilesSkipped = representative.FilesSkipped,
            Model = representative.Model ?? representative.ModelId,
            EngineVersion = ReviewPrompt.EngineVersion,
            IsLatest = true,
            StartedAt = fresh.Count > 0 ? fresh.Min(r => r.StartedAt) : now,
            CompletedAt = now,
            ReasonsJson = representative.ReasonsJson,
            SkippedJson = representative.SkippedJson,
            ReviewIdsJson = JsonSerializer.Serialize(members.Select(r => r.Id), RepoVouchJson.Options),
        };
    }

    /// <summary>Handles renames/transfers (SM 2.3): attach the request to the canonical repository.</summary>
    private async Task<RepositoryRecord> ApplyCanonicalAsync(CheckRequestRecord req, RepositoryRecord repo, HostRepository meta, CancellationToken ct)
    {
        if (meta.Owner == repo.Owner && meta.Name == repo.Name) return repo;
        var sameKey = string.Equals(meta.Owner, repo.Owner, StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(meta.Name, repo.Name, StringComparison.OrdinalIgnoreCase);
        if (sameKey)
        {
            repo.SetIdentity(repo.Host, meta.Owner, meta.Name); // host casing
            return repo;
        }

        var ownerKey = meta.Owner.ToLowerInvariant();
        var nameKey = meta.Name.ToLowerInvariant();
        var canonical = await db.Repositories.SingleOrDefaultAsync(r => r.HostKey == repo.HostKey && r.OwnerKey == ownerKey && r.NameKey == nameKey, ct);
        if (canonical is null)
        {
            canonical = new RepositoryRecord { Id = Ids.NewRepositoryId(time.GetUtcNow()), CreatedAt = Now };
            canonical.SetIdentity(repo.Host, meta.Owner, meta.Name);
            db.Repositories.Add(canonical);
        }
        else
        {
            canonical.SetIdentity(canonical.Host, meta.Owner, meta.Name);
        }
        req.RepositoryId = canonical.Id;
        return canonical;
    }

    private sealed record ModelOutcome(string ModelId, DateTime StartedAt, ModelReviewRecord? Review, ReviewFailedException? Transient);

    /// <summary>Downloads the commit once and lets every given model review it, in parallel. Each model's failure is its own (SM 6.7).</summary>
    private async Task<List<ModelOutcome>> ReviewModelsAsync(CheckRequestRecord req, RepositoryRecord repo, string sha, List<string> modelIds,
        string workDir, CancellationToken ct)
    {
        var tarPath = Path.Combine(workDir, "snapshot.tar.gz");
        var srcDir = Path.Combine(workDir, "src");
        await using (var fs = new FileStream(tarPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            await host.DownloadSnapshotAsync(repo.Owner, repo.Name, sha, fs, settings.MaxRepositorySizeBytes, ct);

        ExtractionResult extracted;
        await using (var fs = new FileStream(tarPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            extracted = SafeTarExtractor.Extract(fs, srcDir, settings.MaxRepositorySizeBytes, settings.MaxSnapshotFiles, true, ct);
        File.Delete(tarPath);

        // File selection per input budget (SM 6.2, 6.3). Files are only read, never executed.
        var models = modelIds.Select(id => (Id: id, Model: registry.Find(id))).ToList();
        var selections = new Dictionary<long, FileSelection>();
        foreach (var budget in models.Where(m => m.Model is not null).Select(m => m.Model!.InputBudgetTokens).Distinct())
            selections[budget] = await Task.Run(() => FileSelector.Select(extracted.Files, budget, ct), ct);
        if (selections.Count > 0 && selections.Values.All(f => f.Reviewed.Count == 0))
            throw new ReviewFailedException(FailureCodes.RepositoryEmpty, "The commit has no text file to review.");

        var slug = $"{repo.Host}/{repo.Owner}/{repo.Name}";
        LocationUrlBuilder urlFor = (path, start, end) => HostLinks.FileUrl(host.Kind, repo.Host, repo.Owner, repo.Name, sha, path, start, end);
        var tasks = models.Select(m => ReviewOneAsync(req, repo, sha, slug, m.Id, m.Model,
            m.Model is null ? null : selections[m.Model.InputBudgetTokens], urlFor, ct));
        return (await Task.WhenAll(tasks)).ToList();
    }

    private async Task<ModelOutcome> ReviewOneAsync(CheckRequestRecord req, RepositoryRecord repo, string sha, string slug, string modelId,
        ReviewModel? model, FileSelection? files, LocationUrlBuilder urlFor, CancellationToken ct)
    {
        var startedAt = Now;
        ModelOutcome Fail(string code, string message, string? answeredBy = null) =>
            new(modelId, startedAt, Failed(req, repo, sha, modelId, startedAt, code, message, answeredBy, model?.Provider), null);

        if (model is null) return Fail(FailureCodes.InternalError, $"The model '{modelId}' is no longer configured on this server.");
        if (!model.Reviewer.IsConfigured) return Fail(FailureCodes.InternalError, $"No LLM API key is configured for the model '{modelId}'.");
        if (files!.Reviewed.Count == 0) return Fail(FailureCodes.RepositoryEmpty, "No file of the commit fits this model's input budget.");

        try
        {
            var request = new ReviewRequest { RepositorySlug = slug, CommitSha = sha, Files = files };
            var (result, answeredBy) = await new ReviewRunner(model.Reviewer).RunAsync(request, urlFor, ct);
            return new ModelOutcome(modelId, startedAt, new ModelReviewRecord
            {
                Id = Ids.NewReviewId(time.GetUtcNow()),
                RepositoryId = repo.Id,
                CommitSha = sha,
                CheckRequestId = req.Id,
                ModelId = modelId,
                Provider = model.Provider,
                Model = answeredBy,
                Status = ModelReviewStatus.Completed,
                Verdict = result.Verdict,
                Summary = result.Summary,
                Coverage = files.CoverageStatus,
                FilesReviewed = files.Reviewed.Count,
                FilesSkipped = files.FilesSkipped,
                ReasonsJson = JsonSerializer.Serialize(result.Reasons, RepoVouchJson.Options),
                SkippedJson = JsonSerializer.Serialize(files.SkippedPaths.Take(MaxSkippedEntries), RepoVouchJson.Options),
                EngineVersion = ReviewPrompt.EngineVersion,
                StartedAt = startedAt,
                FinishedAt = Now,
            }, null);
        }
        catch (ReviewFailedException ex) when (ex.RetryInWorker)
        {
            log.LogWarning("Check {RequestId}: LLM provider of {ModelId} unavailable: {Message}", req.Id, modelId, ex.Message);
            return new ModelOutcome(modelId, startedAt, null, ex);
        }
        catch (ReviewFailedException ex)
        {
            return Fail(ex.FailureCode, ex.Message, ex.Model);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Check {RequestId}: review by {ModelId} failed unexpectedly", req.Id, modelId);
            return new ModelOutcome(modelId, startedAt, null,
                new ReviewFailedException(FailureCodes.InternalError, "An unexpected error occurred in the check worker.", retryInWorker: true));
        }
    }

    private ModelReviewRecord Failed(CheckRequestRecord req, RepositoryRecord repo, string sha, string modelId, DateTime startedAt, string code,
        string message, string? answeredBy, string? provider = null) => new()
    {
        Id = Ids.NewReviewId(time.GetUtcNow()),
        RepositoryId = repo.Id,
        CommitSha = sha,
        CheckRequestId = req.Id,
        ModelId = modelId,
        Provider = provider ?? registry.Find(modelId)?.Provider ?? ModelProviders.Anthropic,
        Model = answeredBy,
        Status = ModelReviewStatus.Failed,
        FailureCode = code,
        FailureMessage = message,
        EngineVersion = ReviewPrompt.EngineVersion,
        StartedAt = startedAt,
        FinishedAt = Now,
    };

    /// <summary>Stores finished model reviews of a request that is still running (an operator may have cancelled it).</summary>
    private async Task SaveReviewsAsync(string requestId, List<ModelReviewRecord> reviews)
    {
        if (reviews.Count == 0) return;
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        if (!await db.CheckRequests.AnyAsync(r => r.Id == requestId && r.Status == CheckStatus.Running, CancellationToken.None))
        {
            await tx.RollbackAsync(CancellationToken.None);
            return;
        }
        db.ModelReviews.AddRange(reviews);
        await db.SaveChangesAsync(CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
    }

    /// <summary>Fails the request because no requested model completed, keeping the failed model reviews (SM 6.7).</summary>
    private async Task FailWithReviewsAsync(string requestId, string code, string message, List<ModelReviewRecord> reviews)
    {
        await SaveReviewsAsync(requestId, reviews);
        await FailAsync(requestId, code, message);
    }

    /// <summary>Completes the request with a report (inserting it and its new model reviews) unless an operator cancelled it meanwhile.</summary>
    private async Task CompleteAsync(string requestId, string reportId, ReportRecord? newReport, List<ModelReviewRecord> newReviews)
    {
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        var now = Now;
        var updated = await db.CheckRequests
            .Where(r => r.Id == requestId && r.Status == CheckStatus.Running)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, CheckStatus.Completed)
                .SetProperty(r => r.ReportId, reportId)
                .SetProperty(r => r.FinishedAt, now)
                .SetProperty(r => r.NotBefore, (DateTime?)null), CancellationToken.None);
        if (updated == 0)
        {
            await tx.RollbackAsync(CancellationToken.None);
            log.LogInformation("Check {RequestId} is no longer running; result discarded", requestId);
            return;
        }

        if (newReport is not null)
        {
            var previous = await db.Reports
                .Where(r => r.RepositoryId == newReport.RepositoryId && r.CommitSha == newReport.CommitSha && r.IsLatest)
                .ToListAsync(CancellationToken.None);
            foreach (var r in previous) r.IsLatest = false;
            db.ModelReviews.AddRange(newReviews);
            db.Reports.Add(newReport);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        await tx.CommitAsync(CancellationToken.None);
    }

    private async Task FailAsync(string requestId, string code, string message)
    {
        db.ChangeTracker.Clear();
        var now = Now;
        var retryable = FailureCodes.IsRetryable(code);
        await db.CheckRequests
            .Where(r => r.Id == requestId && r.Status == CheckStatus.Running)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, CheckStatus.Failed)
                .SetProperty(r => r.FailureCode, code)
                .SetProperty(r => r.FailureMessage, message)
                .SetProperty(r => r.FailureRetryable, retryable)
                .SetProperty(r => r.FinishedAt, now)
                .SetProperty(r => r.NotBefore, (DateTime?)null), CancellationToken.None);
    }

    private async Task TransientAsync(string requestId, string code, string message)
    {
        db.ChangeTracker.Clear();
        var attempts = await db.CheckRequests.Where(r => r.Id == requestId).Select(r => r.Attempts).SingleAsync(CancellationToken.None);
        if (attempts >= MaxAttempts) await FailAsync(requestId, code, message + $" Gave up after {attempts} attempts.");
        else await RequeueAsync(requestId, countAttempt: true, delay: TimeSpan.FromSeconds(30 * attempts));
    }

    private async Task RequeueAsync(string requestId, bool countAttempt, TimeSpan delay)
    {
        db.ChangeTracker.Clear();
        var notBefore = Now + delay;
        var decrement = countAttempt ? 0 : 1;
        await db.CheckRequests
            .Where(r => r.Id == requestId && r.Status == CheckStatus.Running)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, CheckStatus.Queued)
                .SetProperty(r => r.Attempts, r => r.Attempts - decrement)
                .SetProperty(r => r.NotBefore, (DateTime?)notBefore), CancellationToken.None);
    }

    private void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Could not delete work directory {Path}: {Message}", path, ex.Message);
        }
    }
}
