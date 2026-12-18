/**
 * Typed models mirroring docs/interfaces/shared-model.md (SM), mcp-api.md and api-web.md.
 *
 * Closed enums (SM 1.1) are modelled as string literal unions. Open enums are modelled as
 * `KnownValue | (string & {})` so the compiler suggests known values while unknown values
 * coming from a newer server remain valid and are rendered generically.
 */

/** Open enum helper: known literals plus any other string. */
export type Open<T extends string> = T | (string & {});

/** ISO 8601 / RFC 3339 UTC timestamp string (SM 1.3). */
export type Timestamp = string;

// ---------------------------------------------------------------------------
// Closed enums (SM 1.1)
// ---------------------------------------------------------------------------

export type Verdict = 'safe' | 'scary' | 'unsafe';
export const VERDICTS: readonly Verdict[] = ['safe', 'scary', 'unsafe'];
/** Level of one reason (SM 5.1). */
export type ReasonLevel = 'scary' | 'unsafe';

export type CheckStatus = 'queued' | 'running' | 'completed' | 'failed';
export type LookupMatch = 'confirmed' | 'ref_unconfirmed' | 'repository_unchecked';
export type RefType = 'default_branch' | 'branch' | 'tag' | 'commit';
/** Ref types a caller may pass as `refType` (SM 3.3). */
export type InputRefType = 'branch' | 'tag' | 'commit';
export const INPUT_REF_TYPES: readonly InputRefType[] = ['branch', 'tag', 'commit'];

export type Disposition = 'created' | 'joined' | 'already_current';
export type CoverageStatus = 'full' | 'partial';
export type AnonymousSubmission = 'open' | 'proof_of_work' | 'disabled';
/** Status of one model review (SM 7.6). */
export type ModelReviewStatus = 'completed' | 'failed';

// ---------------------------------------------------------------------------
// Open enums (SM 1.1)
// ---------------------------------------------------------------------------

/** SM 5.2 */
export type ReasonCategory = Open<
  | 'data_exfiltration'
  | 'remote_access'
  | 'remote_code_execution'
  | 'obfuscation'
  | 'destructive'
  | 'cryptomining'
  | 'prompt_injection'
  | 'other'
>;

/** SM 6.2 */
export type SkipReason = Open<'binary' | 'vendored' | 'generated' | 'too_large' | 'budget'>;

export type LookupReason = Open<
  'commit_not_checked' | 'ref_not_seen' | 'ref_stale' | 'repository_not_checked'
>;

export type FailureCode = Open<
  | 'repository_not_found'
  | 'ref_not_found'
  | 'repository_empty'
  | 'repository_too_large'
  | 'review_declined'
  | 'review_invalid'
  | 'timeout'
  | 'upstream_unavailable'
  | 'cancelled'
  | 'internal_error'
>;

export type ProblemCode = Open<
  | 'invalid_request'
  | 'invalid_repository'
  | 'invalid_ref'
  | 'unknown_model'
  | 'unauthorized'
  | 'forbidden'
  | 'anonymous_submission_disabled'
  | 'challenge_required'
  | 'challenge_invalid'
  | 'not_found'
  | 'conflict'
  | 'unsupported_host'
  | 'rate_limited'
  | 'internal_error'
  | 'queue_full'
  | 'checks_unavailable'
  | 'service_unavailable'
>;

export type HostKind = Open<'github' | 'gitlab' | 'gitea'>;

/** SM 6.6, 7.7 */
export type ModelProvider = Open<'anthropic' | 'openai_compatible'>;

// ---------------------------------------------------------------------------
// Domain objects
// ---------------------------------------------------------------------------

/** SM 2.2 */
export interface SupportedHost {
  host: string;
  kind: HostKind;
  displayName: string;
}

/** SM 2.4 */
export interface Repository {
  id: string | null;
  host: string;
  owner: string;
  name: string;
  slug: string;
  url: string;
  defaultBranch: string | null;
}

/** SM 3.4 */
export interface Ref {
  type: RefType;
  name: string | null;
}

/** SM 7.4 */
export interface ObservedRef {
  type: 'branch' | 'tag';
  name: string;
  observedAt: Timestamp;
}

/** SM 5.1 */
export interface Location {
  path: string;
  startLine: number | null;
  endLine: number | null;
  /** Built by the API; link only if it is http(s) (api-web.md 8.3). */
  url: string | null;
}

/** SM 5.1. `title` and `explanation` are untrusted LLM output: plain text only (api-web.md 8.3). */
export interface Reason {
  level: ReasonLevel;
  category: ReasonCategory;
  title: string;
  explanation: string;
  locations: Location[];
}

/** SM 7.3 */
export interface Coverage {
  status: CoverageStatus;
  filesReviewed: number;
  filesSkipped: number;
}

/** SM 7.4. `summary` is untrusted LLM output: plain text only (api-web.md 8.3). */
export interface ReportSummary {
  id: string;
  repository: Repository;
  commitSha: string;
  commitDate: Timestamp | null;
  refs: ObservedRef[];
  verdict: Verdict;
  summary: string;
  coverage: Coverage;
  model: string;
  engineVersion: string;
  isLatest: boolean;
  completedAt: Timestamp;
  /** Completed member reviews per verdict (SM 6.8). */
  votes: VoteTally;
  /** Every member of the report, in member order (SM 6.8). */
  reviewers: ReviewerResult[];
}

/** SM 7.4 */
export interface VoteTally {
  safe: number;
  scary: number;
  unsafe: number;
}

/** SM 7.4: one member of a report, compact. */
export interface ReviewerResult {
  reviewId: string;
  modelId: string;
  provider: ModelProvider;
  model: string | null;
  status: ModelReviewStatus;
  verdict: Verdict | null;
  failureCode: FailureCode | null;
}

/** SM 7.5 */
export interface SkippedPath {
  path: string;
  reason: SkipReason;
  files: number;
}

/** SM 7.5 */
export interface Report extends ReportSummary {
  startedAt: Timestamp;
  reasons: Reason[];
  skipped: SkippedPath[];
  /** Full model reviews of all members, in the order of `reviewers` (SM 7.5). */
  reviews: ModelReview[];
}

/** SM 7.6. `summary` and reasons are untrusted LLM output: plain text only (api-web.md 8.3). */
export interface ModelReview {
  id: string;
  commitSha: string;
  modelId: string;
  provider: ModelProvider;
  model: string | null;
  status: ModelReviewStatus;
  verdict: Verdict | null;
  summary: string | null;
  reasons: Reason[];
  coverage: Coverage | null;
  failure: Failure | null;
  engineVersion: string;
  startedAt: Timestamp;
  finishedAt: Timestamp;
}

/** SM 7.7 */
export interface ModelInfo {
  id: string;
  provider: ModelProvider;
  model: string;
  isDefault: boolean;
}

/** mcp-api.md 6.7 */
export interface ModelList {
  models: ModelInfo[];
}

/** SM 8.3 */
export interface Failure {
  code: FailureCode;
  message: string;
  retryable: boolean;
}

/** SM 8.2 */
export interface CheckRequest {
  id: string;
  status: CheckStatus;
  repository: Repository;
  ref: Ref;
  /** Model IDs reviewing this request, in request order. At least one. */
  models: string[];
  resolvedCommitSha: string | null;
  report: ReportSummary | null;
  failure: Failure | null;
  queuePosition: number | null;
  pollAfterSeconds: number | null;
  createdAt: Timestamp;
  startedAt: Timestamp | null;
  finishedAt: Timestamp | null;
}

/** SM 9.4 */
export interface Related {
  refLastReport: ReportSummary | null;
  defaultBranchReport: ReportSummary | null;
  latestReport: ReportSummary;
  reportedCommitCount: number;
}

/** SM 9.4 */
export interface LookupResult {
  match: LookupMatch;
  reason: LookupReason | null;
  repository: Repository;
  ref: Ref;
  resolvedCommitSha: string | null;
  refObservedAt: Timestamp | null;
  /** The full report, non-null exactly when `match = confirmed`. */
  report: Report | null;
  related: Related | null;
  pendingRequest: CheckRequest | null;
  canRequestCheck: boolean;
  evaluatedAt: Timestamp;
}

/** SM 10.5 */
export interface Page<T> {
  items: T[];
  nextCursor: string | null;
}

// ---------------------------------------------------------------------------
// /info (mcp-api.md 6.1)
// ---------------------------------------------------------------------------

export interface ReviewInfo {
  /** `false`: new checks cannot be requested (`503 checks_unavailable`). */
  available: boolean;
  model: string;
}

export interface AccessInfo {
  anonymousRead: boolean;
  /**
   * Typed as open: an unknown future mode is treated like `disabled` by the website
   * (safest reading; the contract lists exactly three values).
   */
  anonymousSubmission: Open<AnonymousSubmission>;
}

export interface LimitsInfo {
  anonymousReadsPerMinute: number;
  anonymousChecksPerDay: number;
  refFreshnessSeconds: number;
  maxRepositorySizeMb: number;
  maxPageSize: number;
}

export interface ServerInfo {
  name: string;
  description: string | null;
  apiVersion: string;
  serverVersion: string;
  engineVersion: string;
  webBaseUrl: string | null;
  operatorContact: string | null;
  supportedHosts: SupportedHost[];
  defaultHost: string;
  review: ReviewInfo;
  access: AccessInfo;
  limits: LimitsInfo;
}

// ---------------------------------------------------------------------------
// Requests and submission (mcp-api.md 6.3, api-web.md 3.3, 5.7)
// ---------------------------------------------------------------------------

export interface LookupQuery {
  repository: string;
  ref?: string | null;
  refType?: InputRefType | null;
}

export interface ProofOfWork {
  challenge: string;
  nonce: string;
}

export interface SubmitCheckBody {
  repository: string;
  ref?: string | null;
  refType?: InputRefType | null;
  proof?: ProofOfWork | null;
  /** Model IDs; sent only when not just the default model (api-web.md 5.3, 8.2). */
  models?: string[] | null;
  // `force` is deliberately absent: the website never sends it (api-web.md 5.3).
}

export interface SubmitCheckResponse {
  disposition: Disposition;
  request: CheckRequest;
}

export interface Challenge {
  challenge: string;
  algorithm: Open<'sha256-leading-zero-bits'>;
  difficulty: number;
  expiresAt: Timestamp;
}

export interface ListReportsQuery {
  repository?: string | null;
  verdict?: Verdict | null;
  includeSuperseded?: boolean;
  limit?: number;
  cursor?: string | null;
}

// ---------------------------------------------------------------------------
// Problem details (SM 10.3, 10.4)
// ---------------------------------------------------------------------------

export interface Problem {
  type: string;
  title: string;
  status: number;
  detail: string;
  instance: string;
  code: ProblemCode;
  traceId: string;
  errors: Record<string, string[]> | null;
  // rate_limited and queue_full extras (SM 10.4)
  bucket?: Open<'read' | 'checks'>;
  limit?: number;
  retryAfterSeconds?: number;
  resetAt?: Timestamp;
}

// ---------------------------------------------------------------------------
// Website runtime configuration (api-web.md 9)
// ---------------------------------------------------------------------------

export interface WebConfig {
  apiBaseUrl: string;
}

export function isTerminalStatus(status: CheckStatus): boolean {
  return status === 'completed' || status === 'failed';
}
