using Microsoft.EntityFrameworkCore;
using RepoVouch.Api.Http;
using RepoVouch.Core.Contracts;
using RepoVouch.Core.Domain;
using RepoVouch.Infrastructure.Configuration;
using RepoVouch.Infrastructure.Data;
using RepoVouch.Infrastructure.Services;

namespace RepoVouch.Api.Endpoints;

/// <summary>Operator endpoints (admin.md section 3). All require the admin scope and send no CORS headers.</summary>
public static class AdminEndpoints
{
    public static void MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/v1/admin").WithAccess(AccessKind.Admin);
        admin.MapPost("/tokens", CreateToken);
        admin.MapGet("/tokens", ListTokens);
        admin.MapGet("/tokens/{tokenId}", GetToken);
        admin.MapDelete("/tokens/{tokenId}", RevokeToken);
        admin.MapGet("/queue", Queue);
        admin.MapPost("/check-requests/{requestId}/cancel", Cancel);
    }

    // 3.1
    private static async Task<IResult> CreateToken(HttpContext ctx, TokenService tokens, CancellationToken ct)
    {
        var input = await ApiHttp.ReadJsonBodyAsync<CreateTokenInput>(ctx, ct);
        var created = await tokens.CreateAsync(input, ct);
        ctx.Response.Headers.Location = $"/api/v1/admin/tokens/{created.Token.Id}";
        return ApiHttp.Json(created, StatusCodes.Status201Created);
    }

    // 3.2
    private static async Task<IResult> ListTokens(HttpContext ctx, TokenService tokens, RepoVouchSettings s, CancellationToken ct)
    {
        var includeRevoked = ApiHttp.ParseBool(ctx.Request, "includeRevoked", false);
        var limit = ApiHttp.ParseLimit(ctx.Request, s.MaxPageSize);
        var cursor = ApiHttp.ParseCursor(ctx.Request);
        var (items, last, more) = await tokens.ListAsync(includeRevoked, limit, cursor, ct);
        return ApiHttp.Json(new PageDto<TokenDto>
        {
            Items = items.Select(TokenService.ToDto).ToList(),
            NextCursor = more && last is not null ? ApiHttp.Cursor(last.CreatedAt, last.Id) : null,
        });
    }

    // 3.3
    private static async Task<IResult> GetToken(string tokenId, TokenService tokens, CancellationToken ct)
    {
        var token = await tokens.GetAsync(tokenId, ct) ?? throw ProblemException.NotFound("No token with this ID exists.");
        return ApiHttp.Json(TokenService.ToDto(token));
    }

    // 3.4
    private static async Task<IResult> RevokeToken(HttpContext ctx, string tokenId, TokenService tokens, CancellationToken ct)
    {
        var existing = await tokens.GetAsync(tokenId, ct) ?? throw ProblemException.NotFound("No token with this ID exists.");
        if (ctx.GetCaller().Token?.Id == existing.Id)
            throw new ProblemException(ProblemCodes.Conflict,
                "A token cannot revoke itself. Use another admin token or the CLI (repovouch-api token revoke).");
        await tokens.RevokeAsync(tokenId, ct);
        return Results.NoContent();
    }

    // 3.5
    private static async Task<IResult> Queue(HttpContext ctx, RepoVouchDbContext db, ReadModel readModel, RepoVouchSettings s, CancellationToken ct)
    {
        var limit = ApiHttp.ParseLimit(ctx.Request, s.MaxPageSize);
        var cursor = ApiHttp.ParseCursor(ctx.Request);
        var statusParam = ctx.Request.Query["status"].ToString();
        var statuses = new List<CheckStatus>();
        foreach (var part in (string.IsNullOrEmpty(statusParam) ? "queued,running" : statusParam).Split(',', StringSplitOptions.TrimEntries))
        {
            statuses.Add(part switch
            {
                "queued" => CheckStatus.Queued,
                "running" => CheckStatus.Running,
                "completed" => CheckStatus.Completed,
                "failed" => CheckStatus.Failed,
                _ => throw ProblemException.InvalidRequest($"Unknown status '{part}'.", "status",
                    "Must be a comma-separated list of queued, running, completed, failed."),
            });
        }

        var query = db.CheckRequests.AsNoTracking().Where(r => statuses.Contains(r.Status));
        if (cursor is { } c)
            query = query.Where(r => r.CreatedAt > c.Time || (r.CreatedAt == c.Time && string.Compare(r.Id, c.Id) > 0));
        var items = await query.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).Take(limit + 1).ToListAsync(ct);
        var more = items.Count > limit;
        if (more) items.RemoveAt(items.Count - 1);

        var queued = await db.CheckRequests.CountAsync(r => r.Status == CheckStatus.Queued, ct);
        var running = await db.CheckRequests.CountAsync(r => r.Status == CheckStatus.Running, ct);
        var dtos = await readModel.CheckRequestsAsync(items, admin: true, ct);
        return ApiHttp.Json(new QueueViewDto
        {
            Counts = new QueueCountsDto { Queued = queued, Running = running },
            Items = dtos.Cast<AdminCheckRequestDto>().ToList(),
            NextCursor = more ? ApiHttp.Cursor(items[^1].CreatedAt, items[^1].Id) : null,
        });
    }

    // 3.7
    private static async Task<IResult> Cancel(string requestId, CheckRequestService checks, ReadModel readModel, CancellationToken ct)
    {
        var cancelled = await checks.CancelAsync(requestId, ct);
        return ApiHttp.Json(await readModel.AdminCheckRequestAsync(cancelled, ct));
    }
}
