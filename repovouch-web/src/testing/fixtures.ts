/** Test fixtures taken from the examples in docs/interfaces (mcp-api.md 6.x, api-web.md 5.x). */
import {
  CheckRequest,
  LookupResult,
  ModelInfo,
  ModelList,
  ModelReview,
  Problem,
  Report,
  ReportSummary,
  Repository,
  ReviewerResult,
  ServerInfo,
  Verdict,
} from '../app/core/models';

export const SHA = '3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b';
export const OTHER_SHA = '9b8e7d6c5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c';

export function serverInfo(overrides: Partial<ServerInfo> = {}): ServerInfo {
  return {
    name: 'RepoVouch at example.org',
    description: 'Community instance operated by Example Org.',
    apiVersion: 'v1',
    serverVersion: '1.0.0',
    engineVersion: '1.0.0',
    webBaseUrl: 'https://repovouch.example.org',
    operatorContact: 'mailto:security@example.org',
    supportedHosts: [{ host: 'github.com', kind: 'github', displayName: 'GitHub' }],
    defaultHost: 'github.com',
    review: { available: true, model: 'claude-opus-5-5' },
    access: { anonymousRead: true, anonymousSubmission: 'open' },
    limits: {
      anonymousReadsPerMinute: 60,
      anonymousChecksPerDay: 5,
      refFreshnessSeconds: 86400,
      maxRepositorySizeMb: 500,
      maxPageSize: 100,
    },
    ...overrides,
  };
}

export function repository(overrides: Partial<Repository> = {}): Repository {
  return {
    id: 'repo_01JEY4T3M8Q2ZK6W9V5XB7NDCH',
    host: 'github.com',
    owner: 'acme-labs',
    name: 'fast-json',
    slug: 'github.com/acme-labs/fast-json',
    url: 'https://github.com/acme-labs/fast-json',
    defaultBranch: 'main',
    ...overrides,
  };
}

export function reportSummary(overrides: Partial<ReportSummary> = {}): ReportSummary {
  return {
    id: 'rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD',
    repository: repository(),
    commitSha: SHA,
    commitDate: '2026-12-10T17:02:11Z',
    refs: [{ type: 'branch', name: 'main', observedAt: '2026-12-12T09:14:06Z' }],
    verdict: 'scary',
    summary:
      "A JSON parsing library that does what it says. Two things to know: installing it downloads and runs a prebuilt binary, and it reports anonymous usage statistics to the project's server.",
    coverage: { status: 'full', filesReviewed: 212, filesSkipped: 4 },
    model: 'claude-opus-5-5',
    engineVersion: '1.0.0',
    isLatest: true,
    completedAt: '2026-12-12T09:14:41Z',
    ...singleReviewer(overrides.verdict ?? 'scary'),
    ...overrides,
  };
}

/** `votes` and `reviewers` of a report reviewed by the default model only. */
export function singleReviewer(
  verdict: Verdict,
  modelId = 'claude-opus-5-5',
): { votes: ReportSummary['votes']; reviewers: ReviewerResult[] } {
  return {
    votes: {
      safe: verdict === 'safe' ? 1 : 0,
      scary: verdict === 'scary' ? 1 : 0,
      unsafe: verdict === 'unsafe' ? 1 : 0,
    },
    reviewers: [
      {
        reviewId: 'rev_01JEY5C9P4H7RWA2T6M3ZKX8QD',
        modelId,
        provider: 'anthropic',
        model: modelId,
        status: 'completed',
        verdict,
        failureCode: null,
      },
    ],
  };
}

/** SM 7.6 */
export function modelReview(overrides: Partial<ModelReview> = {}): ModelReview {
  return {
    id: 'rev_01JEY5C9P4H7RWA2T6M3ZKX8QD',
    commitSha: SHA,
    modelId: 'claude-opus-5-5',
    provider: 'anthropic',
    model: 'claude-opus-5-5',
    status: 'completed',
    verdict: 'scary',
    summary: 'A JSON parsing library that downloads and runs a prebuilt binary at install time.',
    reasons: [],
    coverage: { status: 'full', filesReviewed: 212, filesSkipped: 4 },
    failure: null,
    engineVersion: '1.0.0',
    startedAt: '2026-12-12T09:14:06Z',
    finishedAt: '2026-12-12T09:14:41Z',
    ...overrides,
  };
}

/** mcp-api.md 6.7 */
export function modelList(models?: ModelInfo[]): ModelList {
  return {
    models: models ?? [
      { id: 'claude-opus-5-5', provider: 'anthropic', model: 'claude-opus-5-5', isDefault: true },
      { id: 'gpt-5', provider: 'openai_compatible', model: 'gpt-5', isDefault: false },
    ],
  };
}

/** mcp-api.md 6.5 */
export function report(overrides: Partial<Report> = {}): Report {
  const blob = `https://github.com/acme-labs/fast-json/blob/${SHA}`;
  const base: Report = {
    ...reportSummary({ verdict: overrides.verdict ?? 'scary' }),
    reviews: [],
    startedAt: '2026-12-12T09:14:06Z',
    reasons: [
      {
        level: 'scary',
        category: 'remote_code_execution',
        title: 'Installing the package downloads and runs a prebuilt binary',
        explanation:
          "The postinstall script fetches a platform-specific binary from the project's own download server and executes it.",
        locations: [
          { path: 'scripts/install.js', startLine: 12, endLine: 38, url: `${blob}/scripts/install.js#L12-L38` },
          { path: 'package.json', startLine: 9, endLine: 9, url: `${blob}/package.json#L9-L9` },
        ],
      },
      {
        level: 'scary',
        category: 'data_exfiltration',
        title: 'Sends anonymous usage statistics on first use',
        explanation: "On first import the library posts its version to the project's statistics server.",
        locations: [{ path: 'src/telemetry.js', startLine: 5, endLine: 31, url: `${blob}/src/telemetry.js#L5-L31` }],
      },
    ],
    skipped: [
      { path: 'dist/', reason: 'generated', files: 2 },
      { path: 'docs/logo.png', reason: 'binary', files: 1 },
      { path: 'package-lock.json', reason: 'generated', files: 1 },
    ],
    ...overrides,
  };
  if (!overrides.reviews) {
    base.reviews = [
      modelReview({
        verdict: base.verdict,
        summary: base.summary,
        reasons: base.reasons,
        coverage: base.coverage,
      }),
    ];
  }
  return base;
}

/**
 * A report reviewed by three models (SM 6.8): two vote `scary`, one `safe`, one failed.
 * The representative review is the first `scary` one.
 */
export function multiModelReport(overrides: Partial<Report> = {}): Report {
  const base = report();
  const reviews: ModelReview[] = [
    base.reviews[0],
    modelReview({
      id: 'rev_01JEY5C9QK2M6TZ8B4W1XNDH7S',
      modelId: 'gpt-5',
      provider: 'openai_compatible',
      model: 'gpt-5',
      verdict: 'safe',
      summary: 'A JSON parsing library. Nothing concerning found.',
      reasons: [],
    }),
    modelReview({
      id: 'rev_01JEY5C9QK2M6TZ8B4W1XNDH7T',
      modelId: 'local-llama',
      provider: 'openai_compatible',
      model: 'llama-4-70b',
      verdict: 'scary',
      summary: 'Runs a downloaded binary during installation.',
      reasons: [base.reasons[0]],
    }),
    modelReview({
      id: 'rev_01JEY5C9QK2M6TZ8B4W1XNDH7R',
      modelId: 'flaky-model',
      provider: 'openai_compatible',
      model: null,
      status: 'failed',
      verdict: null,
      summary: null,
      reasons: [],
      coverage: null,
      failure: {
        code: 'review_invalid',
        message: "The reviewer's answer was unusable twice. Last problem: The answer was not valid JSON.",
        retryable: true,
      },
    }),
  ];
  return {
    ...base,
    votes: { safe: 1, scary: 2, unsafe: 0 },
    reviewers: reviews.map((r) => ({
      reviewId: r.id,
      modelId: r.modelId,
      provider: r.provider,
      model: r.model,
      status: r.status,
      verdict: r.verdict,
      failureCode: r.failure?.code ?? null,
    })),
    reviews,
    ...overrides,
  };
}

export function checkRequest(overrides: Partial<CheckRequest> = {}): CheckRequest {
  return {
    id: 'req_01JF2ZA6H3V8D5KQ9X2TBWN7CM',
    status: 'queued',
    repository: repository(),
    ref: { type: 'branch', name: 'main' },
    models: ['claude-opus-5-5'],
    resolvedCommitSha: null,
    report: null,
    failure: null,
    queuePosition: 1,
    pollAfterSeconds: 5,
    createdAt: '2026-12-13T10:00:30Z',
    startedAt: null,
    finishedAt: null,
    ...overrides,
  };
}

export function confirmedLookup(overrides: Partial<LookupResult> = {}): LookupResult {
  return {
    match: 'confirmed',
    reason: null,
    repository: repository(),
    ref: { type: 'default_branch', name: 'main' },
    resolvedCommitSha: SHA,
    refObservedAt: '2026-12-12T09:14:06Z',
    report: report(),
    related: null,
    pendingRequest: null,
    canRequestCheck: false,
    evaluatedAt: '2026-12-12T15:30:00Z',
    ...overrides,
  };
}

export function unconfirmedLookup(overrides: Partial<LookupResult> = {}): LookupResult {
  return {
    match: 'ref_unconfirmed',
    reason: 'commit_not_checked',
    repository: repository(),
    ref: { type: 'commit', name: OTHER_SHA },
    resolvedCommitSha: OTHER_SHA,
    refObservedAt: null,
    report: null,
    related: {
      refLastReport: null,
      defaultBranchReport: reportSummary(),
      latestReport: reportSummary(),
      reportedCommitCount: 1,
    },
    pendingRequest: null,
    canRequestCheck: true,
    evaluatedAt: '2026-12-13T10:00:00Z',
    ...overrides,
  };
}

export function uncheckedLookup(overrides: Partial<LookupResult> = {}): LookupResult {
  return {
    match: 'repository_unchecked',
    reason: 'repository_not_checked',
    repository: repository({
      id: null,
      owner: 'someone',
      name: 'brand-new-tool',
      slug: 'github.com/someone/brand-new-tool',
      url: 'https://github.com/someone/brand-new-tool',
      defaultBranch: null,
    }),
    ref: { type: 'default_branch', name: null },
    resolvedCommitSha: null,
    refObservedAt: null,
    report: null,
    related: null,
    pendingRequest: null,
    canRequestCheck: true,
    evaluatedAt: '2026-12-13T10:00:00Z',
    ...overrides,
  };
}

export function problem(code: string, status: number, extra: Partial<Problem> = {}): Problem {
  return {
    type: `urn:repovouch:problem:${code}`,
    title: code,
    status,
    detail: `detail for ${code}`,
    instance: '/api/v1/test',
    code,
    traceId: 'trace-123',
    errors: null,
    ...extra,
  };
}
