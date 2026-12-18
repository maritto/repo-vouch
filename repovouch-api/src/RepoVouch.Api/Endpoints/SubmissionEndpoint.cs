using System.Globalization;
using RepoVouch.Api.Http;
using RepoVouch.Core.Contracts;
using RepoVouch.Core.Domain;
using RepoVouch.Core.Review;
using RepoVouch.Infrastructure;
using RepoVouch.Infrastructure.Configuration;
using RepoVouch.Infrastructure.Services;

namespace RepoVouch.Api.Endpoints;

/// <summary><c>POST /api/v1/check-requests</c>, processed strictly in the order of mcp-api.md 6.3.</summary>
public static class SubmissionEndpoint
{
    public const int QueueFullRetryAfterSeconds = 60;

    public static async Task<IResult> Submit(HttpContext ctx, LookupService lookup, CheckRequestService checks, ApiRateLimits limits,
        ChallengeService challenges, ReadModel readModel, RepoVouchSettings s, IReviewerRegistry reviewers, CancellationToken ct)
    {
        var caller = ctx.GetCaller();
        // RateLimit-* headers of this endpoint describe the checks bucket (SM 10.4).
        ctx.SetRateLimit(limits.PeekChecks(caller));

        // 1. Validate and normalize.
        var body = await ApiHttp.ReadJsonBodyAsync<SubmitCheckInput>(ctx, ct);
        if (string.IsNullOrWhiteSpace(body.Repository))
            throw ProblemException.InvalidRequest("The 'repository' field is required.", "repository", "The repository field is required.");
        var identity = lookup.NormalizeRepository(body.Repository);
        var refType = RefNormalizer.ParseRefType(body.RefType);
        var force = body.Force ?? false;
        RefNormalizer.Normalize(body.Ref, refType); // syntax validation (invalid_ref) before authentication

        // 2. Authenticate and authorize.
        if (caller.IsInvalid) throw ApiGate.InvalidToken();
        if (caller.Token is { } token)
        {
            if (force && !token.HasScope(TokenScopes.Admin))
                throw new ProblemException(ProblemCodes.Forbidden, "'force' requires a token with the 'admin' scope.");
            if (!token.HasScope(TokenScopes.Request)) throw ApiGate.MissingScope(TokenScopes.Request);
        }
        else
        {
            if (!s.AnonymousRead) throw ApiGate.TokenRequired();
            if (force) throw new ProblemException(ProblemCodes.Unauthorized, "'force' requires an API token with the 'admin' scope.");
            if (s.AnonymousSubmission == AnonymousSubmissionMode.Disabled)
                throw new ProblemException(ProblemCodes.AnonymousSubmissionDisabled, "This server only accepts check requests made with an API token.");
        }

        // 3. Requested models (SM 6.7): none means the default model only.
        var models = ResolveModels(body.Models, reviewers);

        // 4. One unit of the read bucket.
        var (readAllowed, readSnapshot) = limits.ConsumeRead(caller);
        if (!readAllowed)
        {
            ctx.SetRateLimit(readSnapshot);
            throw ApiRateLimits.RateLimited(readSnapshot);
        }

        await CheckRequestService.SubmissionLock.WaitAsync(ct);
        try
        {
            // 5. Deduplication (free; no proof needed).
            var ev = await lookup.EvaluateAsync(identity, body.Ref, refType, ct);
            var dedup = await checks.TryDeduplicateAsync(ev, models, force, caller.Requester, ct);
            if (dedup is { } d)
            {
                return ApiHttp.Json(new SubmitCheckResponseDto
                {
                    Disposition = d.Disposition,
                    Request = await readModel.CheckRequestAsync(d.Request, ct),
                });
            }

            // 6. A new check needs a configured reviewer for every requested model and a running worker.
            if (!ReviewAvailability.ChecksAvailable(s, reviewers) || models.Any(m => reviewers.Find(m)?.Reviewer.IsConfigured != true))
                throw new ProblemException(ProblemCodes.ChecksUnavailable,
                    "This server cannot run new checks at the moment. Existing reports and lookups are unaffected.");

            // 7. Proof of work for anonymous callers.
            if (caller.IsAnonymous && s.AnonymousSubmission == AnonymousSubmissionMode.ProofOfWork) challenges.Verify(body.Proof);

            // 8. One unit of the checks bucket per model that needs a new review (SM 8.5, 10.4).
            var units = CheckRequestService.UnitsFor(ev, models, force);
            var (checksAllowed, checksSnapshot) = limits.ConsumeChecks(caller, units);
            ctx.SetRateLimit(checksSnapshot);
            if (!checksAllowed)
            {
                var global = caller.IsAnonymous && limits.PeekChecks(caller).Remaining >= units;
                throw ApiRateLimits.RateLimited(checksSnapshot, global, units);
            }

            // 9. Queue capacity. The units are given back: the request was not accepted.
            if (await checks.QueuedCountAsync(ct) >= s.MaxQueueLength)
            {
                limits.RefundChecks(caller, units);
                ctx.SetRateLimit(limits.PeekChecks(caller));
                throw new ProblemException(ProblemCodes.QueueFull, "The check queue is full. Try again later.",
                    extensions: new Dictionary<string, object?> { ["retryAfterSeconds"] = QueueFullRetryAfterSeconds },
                    headers: new Dictionary<string, string> { ["Retry-After"] = QueueFullRetryAfterSeconds.ToString(CultureInfo.InvariantCulture) });
            }

            // 10. Create.
            var created = await checks.CreateAsync(ev, models, force, caller.Requester, ct);
            ctx.Response.Headers.Location = $"/api/v1/check-requests/{created.Id}";
            return ApiHttp.Json(new SubmitCheckResponseDto
            {
                Disposition = Disposition.Created,
                Request = await readModel.CheckRequestAsync(created, ct),
            }, StatusCodes.Status202Accepted);
        }
        finally
        {
            CheckRequestService.SubmissionLock.Release();
        }
    }

    /// <summary>Configured model IDs in request order, duplicates removed; the default model when none are named (SM 6.7).</summary>
    public static List<string> ResolveModels(List<string>? requested, IReviewerRegistry reviewers)
    {
        if (requested is null || requested.Count == 0) return [reviewers.Default.Id];
        var models = new List<string>();
        foreach (var raw in requested)
        {
            if (raw is null) throw ProblemException.InvalidRequest("'models' must be an array of model IDs.", "models", "Entries must be strings.");
            var id = raw.Trim();
            if (reviewers.Find(id) is null)
            {
                var shown = id.Length <= 64 ? id : id[..64] + "...";
                throw new ProblemException(ProblemCodes.UnknownModel,
                    $"This server has no review model '{shown}'. GET /api/v1/models lists the available models.");
            }
            if (!models.Contains(id)) models.Add(id);
        }
        return models;
    }
}
