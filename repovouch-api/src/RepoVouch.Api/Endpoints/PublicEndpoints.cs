using System.Globalization;
using Microsoft.EntityFrameworkCore;
using RepoVouch.Api.Http;
using RepoVouch.Core.Contracts;
using RepoVouch.Core.Domain;
using RepoVouch.Core.Review;
using RepoVouch.Infrastructure;
using RepoVouch.Infrastructure.Configuration;
using RepoVouch.Infrastructure.Data;
using RepoVouch.Infrastructure.Hosts;
using RepoVouch.Infrastructure.Services;

namespace RepoVouch.Api.Endpoints;

/// <summary>Core endpoints (mcp-api.md section 6) and the website endpoints (api-web.md 5.6, 5.7).</summary>
public static class PublicEndpoints
{
    public static void MapPublicEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/v1");

        api.MapGet("/info", Info).WithAccess(AccessKind.Public);
        api.MapGet("/lookup", Lookup).WithAccess(AccessKind.Read);
        api.MapPost("/check-requests", SubmissionEndpoint.Submit).WithAccess(AccessKind.Submission);
        api.MapGet("/check-requests/{requestId}", GetCheckRequest).WithAccess(AccessKind.Read);
        api.MapGet("/reports/{reportId}", GetReport).WithAccess(AccessKind.Read);
        api.MapGet("/reports", ListReports).WithAccess(AccessKind.Read);
        api.MapPost("/challenges", IssueChallenge).WithAccess(AccessKind.Challenge);
        api.MapGet("/token", GetToken).WithAccess(AccessKind.AnyToken);
        api.MapGet("/models", ListModels).WithAccess(AccessKind.Read);
        api.MapGet("/model-reviews", ListModelReviews).WithAccess(AccessKind.Read);
    }

    // 6.1
    private static IResult Info(HttpContext ctx, RepoVouchSettings s, IReviewerRegistry reviewers)
    {
        ctx.Response.Headers.CacheControl = "public, max-age=300";
        return ApiHttp.Json(new ServerInfoDto
        {
            Name = s.InstanceName,
            Description = s.InstanceDescription,
            ApiVersion = "v1",
            ServerVersion = ServerVersion.Value,
            EngineVersion = ReviewPrompt.EngineVersion,
            WebBaseUrl = s.WebBaseUrl,
            OperatorContact = s.OperatorContact,
            SupportedHosts = s.SupportedHosts.Select(h => new SupportedHostDto { Host = h.Host, Kind = h.Kind, DisplayName = h.DisplayName }).ToList(),
            DefaultHost = s.DefaultHost,
            Review = new ReviewInfoDto { Available = ReviewAvailability.ChecksAvailable(s, reviewers), Model = reviewers.Default.Model },
            Access = new AccessInfoDto { AnonymousRead = s.AnonymousRead, AnonymousSubmission = s.AnonymousSubmission },
            Limits = new LimitsInfoDto
            {
                AnonymousReadsPerMinute = s.AnonymousReadsPerMinute,
                AnonymousChecksPerDay = s.AnonymousChecksPerDay,
                RefFreshnessSeconds = s.RefFreshnessSeconds,
                MaxRepositorySizeMb = s.MaxRepositorySizeMb,
                MaxPageSize = s.MaxPageSize,
            },
        });
    }

    // 6.2
    private static async Task<IResult> Lookup(HttpContext ctx, LookupService lookup, CancellationToken ct)
    {
        var q = ctx.Request.Query;
        var repository = q["repository"].ToString();
        if (string.IsNullOrWhiteSpace(repository))
            throw ProblemException.InvalidRequest("The 'repository' query parameter is required.", "repository", "The repository parameter is required.");
        var id = lookup.NormalizeRepository(repository);
        var refType = RefNormalizer.ParseRefType(q["refType"].ToString());
        var ref_ = q.ContainsKey("ref") ? q["ref"].ToString() : null;
        var ev = await lookup.EvaluateAsync(id, ref_, refType, ct);
        return ApiHttp.Json(await lookup.ToDtoAsync(ev, ct));
    }

    // 6.4
    private static async Task<IResult> GetCheckRequest(HttpContext ctx, string requestId, RepoVouchDbContext db, ReadModel readModel, CancellationToken ct)
    {
        var record = Ids.IsValid(requestId, Ids.RequestPrefix)
            ? await db.CheckRequests.AsNoTracking().SingleOrDefaultAsync(r => r.Id == requestId, ct)
            : null;
        if (record is null) throw ProblemException.NotFound("No check request with this ID exists on this server.");
        var dto = await readModel.CheckRequestAsync(record, ct);
        if (dto.PollAfterSeconds is { } poll) ctx.Response.Headers.RetryAfter = poll.ToString(CultureInfo.InvariantCulture);
        return ApiHttp.Json(dto);
    }

    // 6.5
    private static async Task<IResult> GetReport(HttpContext ctx, string reportId, ReadModel readModel, CancellationToken ct)
    {
        var report = Ids.IsValid(reportId, Ids.ReportPrefix) ? await readModel.ReportAsync(reportId, ct) : null;
        if (report is null) throw ProblemException.NotFound("No report with this ID exists on this server.");
        ctx.Response.Headers.CacheControl = "public, max-age=60";
        return ApiHttp.Json(report);
    }

    // api-web.md 5.6
    private static async Task<IResult> ListReports(HttpContext ctx, LookupService lookup, RepoVouchDbContext db, ReadModel readModel,
        RepoVouchSettings s, CancellationToken ct)
    {
        var q = ctx.Request.Query;
        var limit = ApiHttp.ParseLimit(ctx.Request, s.MaxPageSize);
        var cursor = ApiHttp.ParseCursor(ctx.Request);
        var includeSuperseded = ApiHttp.ParseBool(ctx.Request, "includeSuperseded", false);
        Verdict? verdict = q["verdict"].ToString() switch
        {
            "" => null,
            "safe" => Verdict.Safe,
            "scary" => Verdict.Scary,
            "unsafe" => Verdict.Unsafe,
            _ => throw ProblemException.InvalidRequest("verdict must be safe, scary or unsafe.", "verdict",
                "Must be one of: safe, scary, unsafe."),
        };

        var query = db.Reports.AsNoTracking().AsQueryable();
        var repositoryParam = q["repository"].ToString();
        if (!string.IsNullOrWhiteSpace(repositoryParam))
        {
            var id = lookup.NormalizeRepository(repositoryParam);
            var repo = await lookup.FindRepositoryAsync(id, ct);
            if (repo is null) return ApiHttp.Json(new PageDto<ReportSummaryDto> { Items = [], NextCursor = null });
            query = query.Where(r => r.RepositoryId == repo.Id);
        }
        if (verdict is { } v) query = query.Where(r => r.Verdict == v);
        if (!includeSuperseded) query = query.Where(r => r.IsLatest);
        if (cursor is { } c)
            query = query.Where(r => r.CompletedAt < c.Time || (r.CompletedAt == c.Time && string.Compare(r.Id, c.Id) < 0));

        var items = await query.OrderByDescending(r => r.CompletedAt).ThenByDescending(r => r.Id).Take(limit + 1).ToListAsync(ct);
        var more = items.Count > limit;
        if (more) items.RemoveAt(items.Count - 1);
        return ApiHttp.Json(new PageDto<ReportSummaryDto>
        {
            Items = await readModel.SummariesAsync(items, ct),
            NextCursor = more ? ApiHttp.Cursor(items[^1].CompletedAt, items[^1].Id) : null,
        });
    }

    // 6.7: never keys, key variable names or base URLs.
    private static IResult ListModels(IReviewerRegistry reviewers) =>
        ApiHttp.Json(new ModelListDto
        {
            Models = reviewers.Models.Select(m => new ModelInfoDto { Id = m.Id, Provider = m.Provider, Model = m.Model, IsDefault = m.IsDefault }).ToList(),
        });

    // 6.8
    private static async Task<IResult> ListModelReviews(HttpContext ctx, LookupService lookup, RepoVouchDbContext db, RepoVouchSettings s,
        CancellationToken ct)
    {
        var q = ctx.Request.Query;
        var limit = ApiHttp.ParseLimit(ctx.Request, s.MaxPageSize);
        var cursor = ApiHttp.ParseCursor(ctx.Request);
        var repositoryParam = q["repository"].ToString();
        if (string.IsNullOrWhiteSpace(repositoryParam))
            throw ProblemException.InvalidRequest("The 'repository' query parameter is required.", "repository", "The repository parameter is required.");
        var commit = q["commit"].ToString().Trim().ToLowerInvariant();
        if (commit.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(commit, "^[0-9a-f]{40}$"))
            throw ProblemException.InvalidRequest("commit must be a 40-character commit SHA.", "commit", "Must be a 40-character commit SHA.");
        var model = q["model"].ToString().Trim();
        if (model.Length > 0 && !LlmModelsFile.IsValidModelId(model))
            throw ProblemException.InvalidRequest("model must be a model ID.", "model", "Must match ^[a-z0-9][a-z0-9._-]{0,63}$.");

        var id = lookup.NormalizeRepository(repositoryParam);
        var repo = await lookup.FindRepositoryAsync(id, ct);
        if (repo is null) return ApiHttp.Json(new PageDto<ModelReviewDto> { Items = [], NextCursor = null });

        var query = db.ModelReviews.AsNoTracking().Where(r => r.RepositoryId == repo.Id);
        if (commit.Length > 0) query = query.Where(r => r.CommitSha == commit);
        if (model.Length > 0) query = query.Where(r => r.ModelId == model);
        if (cursor is { } c)
            query = query.Where(r => r.FinishedAt < c.Time || (r.FinishedAt == c.Time && string.Compare(r.Id, c.Id) < 0));
        var items = await query.OrderByDescending(r => r.FinishedAt).ThenByDescending(r => r.Id).Take(limit + 1).ToListAsync(ct);
        var more = items.Count > limit;
        if (more) items.RemoveAt(items.Count - 1);
        return ApiHttp.Json(new PageDto<ModelReviewDto>
        {
            Items = items.Select(ReadModel.ModelReview).ToList(),
            NextCursor = more ? ApiHttp.Cursor(items[^1].FinishedAt, items[^1].Id) : null,
        });
    }

    // api-web.md 5.7
    private static IResult IssueChallenge(RepoVouchSettings s, ChallengeService challenges)
    {
        if (s.AnonymousSubmission != AnonymousSubmissionMode.ProofOfWork)
            throw ProblemException.NotFound("This server does not use proof-of-work challenges.");
        return ApiHttp.Json(challenges.Issue(), StatusCodes.Status201Created);
    }

    // 6.6
    private static IResult GetToken(HttpContext ctx, ApiRateLimits limits)
    {
        var caller = ctx.GetCaller();
        var read = limits.PeekRead(caller);
        var checks = limits.PeekChecks(caller);
        return ApiHttp.Json(new TokenInfoDto
        {
            Token = TokenService.ToDto(caller.Token!),
            Usage = new TokenUsageDto
            {
                Read = new BucketUsageDto { Limit = read.Limit, Remaining = read.Remaining, ResetAt = read.ResetAt },
                Checks = new BucketUsageDto { Limit = checks.Limit, Remaining = checks.Remaining, ResetAt = checks.ResetAt },
            },
        });
    }
}
