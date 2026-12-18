using System.Text.Json.Serialization;
using RepoVouch.Core.Domain;

namespace RepoVouch.Core.Contracts;

// Wire models of the shared domain model (shared-model.md). Every documented field is always serialized;
// null values are written as null, never omitted.

public sealed class RepositoryDto
{
    public string? Id { get; init; }
    public required string Host { get; init; }
    public required string Owner { get; init; }
    public required string Name { get; init; }
    public required string Slug { get; init; }
    public required string Url { get; init; }
    public string? DefaultBranch { get; init; }
}

public sealed class RefDto
{
    public required RefType Type { get; init; }
    public string? Name { get; init; }
}

public sealed class ObservedRefDto
{
    public required RefType Type { get; init; }
    public required string Name { get; init; }
    public required DateTime ObservedAt { get; init; }
}

public sealed class LocationDto
{
    public required string Path { get; init; }
    public int? StartLine { get; init; }
    public int? EndLine { get; init; }
    public string? Url { get; init; }
}

public sealed class ReasonDto
{
    public required ReasonLevel Level { get; init; }
    public required string Category { get; init; }
    public required string Title { get; init; }
    public required string Explanation { get; init; }
    public required List<LocationDto> Locations { get; init; }
}

public sealed class CoverageDto
{
    public required Coverage Status { get; init; }
    public required int FilesReviewed { get; init; }
    public required int FilesSkipped { get; init; }
}

public sealed class SkippedPathDto
{
    public required string Path { get; init; }
    public required string Reason { get; init; }
    public required int Files { get; init; }
}

public class ReportSummaryDto
{
    public required string Id { get; init; }
    public required RepositoryDto Repository { get; init; }
    public required string CommitSha { get; init; }
    public DateTime? CommitDate { get; init; }
    public List<ObservedRefDto> Refs { get; init; } = [];
    public required Verdict Verdict { get; init; }
    public required string Summary { get; init; }
    public required CoverageDto Coverage { get; init; }
    public required string Model { get; init; }
    public required string EngineVersion { get; init; }
    public required bool IsLatest { get; init; }
    public required DateTime CompletedAt { get; init; }
    public required VoteTallyDto Votes { get; init; }
    public List<ReviewerResultDto> Reviewers { get; init; } = [];
}

public sealed class ReportDto : ReportSummaryDto
{
    [JsonPropertyOrder(1)]
    public required DateTime StartedAt { get; init; }
    [JsonPropertyOrder(1)]
    public List<ReasonDto> Reasons { get; init; } = [];
    [JsonPropertyOrder(1)]
    public List<SkippedPathDto> Skipped { get; init; } = [];
    [JsonPropertyOrder(1)]
    public List<ModelReviewDto> Reviews { get; init; } = [];
}

/// <summary>SM 7.4: completed member reviews per verdict.</summary>
public sealed class VoteTallyDto
{
    public int Safe { get; init; }
    public int Scary { get; init; }
    public int Unsafe { get; init; }
}

/// <summary>SM 7.4: one member of a report, compact.</summary>
public sealed class ReviewerResultDto
{
    public required string ReviewId { get; init; }
    public required string ModelId { get; init; }
    public required string Provider { get; init; }
    public string? Model { get; init; }
    public required ModelReviewStatus Status { get; init; }
    public Verdict? Verdict { get; init; }
    public string? FailureCode { get; init; }
}

/// <summary>SM 7.6</summary>
public sealed class ModelReviewDto
{
    public required string Id { get; init; }
    public required string CommitSha { get; init; }
    public required string ModelId { get; init; }
    public required string Provider { get; init; }
    public string? Model { get; init; }
    public required ModelReviewStatus Status { get; init; }
    public Verdict? Verdict { get; init; }
    public string? Summary { get; init; }
    public List<ReasonDto> Reasons { get; init; } = [];
    public CoverageDto? Coverage { get; init; }
    public FailureDto? Failure { get; init; }
    public required string EngineVersion { get; init; }
    public required DateTime StartedAt { get; init; }
    public required DateTime FinishedAt { get; init; }
}

/// <summary>SM 7.7</summary>
public sealed class ModelInfoDto
{
    public required string Id { get; init; }
    public required string Provider { get; init; }
    public required string Model { get; init; }
    public required bool IsDefault { get; init; }
}

/// <summary>mcp-api.md 6.7</summary>
public sealed class ModelListDto
{
    public required List<ModelInfoDto> Models { get; init; }
}

public sealed class FailureDto
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public required bool Retryable { get; init; }
}

public class CheckRequestDto
{
    public required string Id { get; init; }
    public required CheckStatus Status { get; init; }
    public required RepositoryDto Repository { get; init; }
    public required RefDto Ref { get; init; }
    public List<string> Models { get; init; } = [];
    public string? ResolvedCommitSha { get; init; }
    public ReportSummaryDto? Report { get; init; }
    public FailureDto? Failure { get; init; }
    public int? QueuePosition { get; init; }
    public int? PollAfterSeconds { get; init; }
    public required DateTime CreatedAt { get; init; }
    public DateTime? StartedAt { get; init; }
    public DateTime? FinishedAt { get; init; }
}

public sealed class RequesterDto
{
    public required RequesterKind Kind { get; init; }
    public string? TokenId { get; init; }
    public string? TokenName { get; init; }
}

public sealed class AdminCheckRequestDto : CheckRequestDto
{
    [JsonPropertyOrder(1)]
    public required RequesterDto RequestedBy { get; init; }
    [JsonPropertyOrder(1)]
    public int Attempts { get; init; }
    [JsonPropertyOrder(1)]
    public bool Forced { get; init; }
}

public sealed class SubmitCheckResponseDto
{
    public required Disposition Disposition { get; init; }
    public required CheckRequestDto Request { get; init; }
}

public sealed class RelatedDto
{
    public ReportSummaryDto? RefLastReport { get; init; }
    public ReportSummaryDto? DefaultBranchReport { get; init; }
    public required ReportSummaryDto LatestReport { get; init; }
    public required int ReportedCommitCount { get; init; }
}

public sealed class LookupResultDto
{
    public required LookupMatch Match { get; init; }
    public string? Reason { get; init; }
    public required RepositoryDto Repository { get; init; }
    public required RefDto Ref { get; init; }
    public string? ResolvedCommitSha { get; init; }
    public DateTime? RefObservedAt { get; init; }
    public ReportDto? Report { get; init; }
    public RelatedDto? Related { get; init; }
    public CheckRequestDto? PendingRequest { get; init; }
    public required bool CanRequestCheck { get; init; }
    public required DateTime EvaluatedAt { get; init; }
}

public sealed class PageDto<T>
{
    public required List<T> Items { get; init; }
    public string? NextCursor { get; init; }
}

public sealed class QueueCountsDto
{
    public int Queued { get; init; }
    public int Running { get; init; }
}

public sealed class QueueViewDto
{
    public required QueueCountsDto Counts { get; init; }
    public required List<AdminCheckRequestDto> Items { get; init; }
    public string? NextCursor { get; init; }
}

public sealed class TokenLimitsDto
{
    public int ReadsPerMinute { get; init; }
    public int ChecksPerDay { get; init; }
}

public sealed class TokenDto
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Prefix { get; init; }
    public required List<string> Scopes { get; init; }
    public required TokenLimitsDto Limits { get; init; }
    public string? Note { get; init; }
    public required DateTime CreatedAt { get; init; }
    public DateTime? ExpiresAt { get; init; }
    public DateTime? RevokedAt { get; init; }
    public DateTime? LastUsedAt { get; init; }
}

public sealed class CreatedTokenDto
{
    public required TokenDto Token { get; init; }
    public required string Secret { get; init; }
}

public sealed class BucketUsageDto
{
    public int Limit { get; init; }
    public int Remaining { get; init; }
    public DateTime ResetAt { get; init; }
}

public sealed class TokenUsageDto
{
    public required BucketUsageDto Read { get; init; }
    public required BucketUsageDto Checks { get; init; }
}

public sealed class TokenInfoDto
{
    public required TokenDto Token { get; init; }
    public required TokenUsageDto Usage { get; init; }
}

public sealed class ReviewInfoDto
{
    public bool Available { get; init; }
    public required string Model { get; init; }
}

public sealed class AccessInfoDto
{
    public bool AnonymousRead { get; init; }
    public AnonymousSubmissionMode AnonymousSubmission { get; init; }
}

public sealed class LimitsInfoDto
{
    public int AnonymousReadsPerMinute { get; init; }
    public int AnonymousChecksPerDay { get; init; }
    public long RefFreshnessSeconds { get; init; }
    public int MaxRepositorySizeMb { get; init; }
    public int MaxPageSize { get; init; }
}

public sealed class SupportedHostDto
{
    public required string Host { get; init; }
    public required string Kind { get; init; }
    public required string DisplayName { get; init; }
}

public sealed class ServerInfoDto
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string ApiVersion { get; init; } = "v1";
    public required string ServerVersion { get; init; }
    public required string EngineVersion { get; init; }
    public string? WebBaseUrl { get; init; }
    public string? OperatorContact { get; init; }
    public required List<SupportedHostDto> SupportedHosts { get; init; }
    public required string DefaultHost { get; init; }
    public required ReviewInfoDto Review { get; init; }
    public required AccessInfoDto Access { get; init; }
    public required LimitsInfoDto Limits { get; init; }
}

public sealed class ChallengeDto
{
    public required string Challenge { get; init; }
    public required string Algorithm { get; init; }
    public required int Difficulty { get; init; }
    public required DateTime ExpiresAt { get; init; }
}

// ---- Request bodies ----

public sealed class ProofOfWorkInput
{
    public string? Challenge { get; set; }
    public string? Nonce { get; set; }
}

public sealed class SubmitCheckInput
{
    public string? Repository { get; set; }
    public string? Ref { get; set; }
    public string? RefType { get; set; }
    public List<string>? Models { get; set; }
    public bool? Force { get; set; }
    public ProofOfWorkInput? Proof { get; set; }
}

public sealed class TokenLimitsInput
{
    public int? ReadsPerMinute { get; set; }
    public int? ChecksPerDay { get; set; }
}

public sealed class CreateTokenInput
{
    public string? Name { get; set; }
    public List<string>? Scopes { get; set; }
    public TokenLimitsInput? Limits { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public string? Note { get; set; }
}
