// Package apitest holds JSON fixtures copied from the interface documentation
// (mcp-api.md section 6, shared-model.md) and a small fake RepoVouch API for
// tests. It is not used by production code.
package apitest

import (
	"encoding/json"
	"strings"
)

// Token is the example token of mcp-api.md section 2.
const Token = "rvk_3fJ8mQ2xT7bN5cV1zL9kR4wY6pH0sD8aG2eU5iO3tXq"

// IDs used by the fixtures.
const (
	RepoID       = "repo_01JEY4T3M8Q2ZK6W9V5XB7NDCH"
	ReportID     = "rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD"
	RequestID    = "req_01JF2Z8K4QW3N7T5XH9RBCDVEM"
	DoneReqID    = "req_01JEY5B2XG8N4VQ7D3WKT6HZ9A"
	FailedReqID  = "req_01JF30M7C5T9XK2B8QWE4HNZ6D"
	CheckedSHA   = "3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b"
	UncheckedSHA = "9b8e7d6c5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c"
)

const repositoryJSON = `{
  "id": "repo_01JEY4T3M8Q2ZK6W9V5XB7NDCH",
  "host": "github.com",
  "owner": "acme-labs",
  "name": "fast-json",
  "slug": "github.com/acme-labs/fast-json",
  "url": "https://github.com/acme-labs/fast-json",
  "defaultBranch": "main"
}`

// ReportSummaryJSON is the ReportSummary of shared-model.md section 7.4.
var ReportSummaryJSON = `{
  "id": "rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD",
  "repository": ` + repositoryJSON + `,
  "commitSha": "3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b",
  "commitDate": "2026-12-10T17:02:11Z",
  "refs": [
    { "type": "branch", "name": "main", "observedAt": "2026-12-12T09:14:06Z" }
  ],
  "verdict": "scary",
  "summary": "A JSON parsing library that does what it says. Two things to know: installing it downloads and runs a prebuilt binary, and it reports anonymous usage statistics to the project's server.",
  "coverage": { "status": "full", "filesReviewed": 212, "filesSkipped": 4 },
  "model": "claude-opus-5-5",
  "engineVersion": "1.0.0",
  "isLatest": true,
  "completedAt": "2026-12-12T09:14:41Z",
  "votes": { "safe": 0, "scary": 1, "unsafe": 0 },
  "reviewers": [
    {
      "reviewId": "rev_01JEY5C9P4H7RWA2T6M3ZKX8QD",
      "modelId": "claude-opus-5-5",
      "provider": "anthropic",
      "model": "claude-opus-5-5",
      "status": "completed",
      "verdict": "scary",
      "failureCode": null
    }
  ]
}`

// reasonsJSON are the reasons of the report of mcp-api.md section 6.5.
const reasonsJSON = `[
  {
    "level": "scary",
    "category": "remote_code_execution",
    "title": "Installing the package downloads and runs a prebuilt binary",
    "explanation": "The postinstall script fetches a platform-specific binary from the project's own download server and executes it. The download is not pinned to a checksum, so whoever controls that server controls what runs on your machine.",
    "locations": [
      {
        "path": "scripts/install.js",
        "startLine": 12,
        "endLine": 38,
        "url": "https://github.com/acme-labs/fast-json/blob/3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b/scripts/install.js#L12-L38"
      },
      {
        "path": "package.json",
        "startLine": 9,
        "endLine": 9,
        "url": "https://github.com/acme-labs/fast-json/blob/3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b/package.json#L9-L9"
      }
    ]
  },
  {
    "level": "scary",
    "category": "data_exfiltration",
    "title": "Sends anonymous usage statistics on first use",
    "explanation": "On first import the library posts its version, the Node.js version and the operating system to the project's statistics server. No file contents or credentials are sent, and an environment variable turns it off, but it is on by default and the README does not mention it.",
    "locations": [
      {
        "path": "src/telemetry.js",
        "startLine": 5,
        "endLine": 31,
        "url": "https://github.com/acme-labs/fast-json/blob/3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b/src/telemetry.js#L5-L31"
      }
    ]
  }
]`

// ReportJSON is the Report of mcp-api.md section 6.5.
var ReportJSON = strings.TrimSuffix(strings.TrimSpace(ReportSummaryJSON), "}") + `,
  "startedAt": "2026-12-12T09:14:06Z",
  "reasons": ` + reasonsJSON + `,
  "skipped": [
    { "path": "dist/", "reason": "generated", "files": 2 },
    { "path": "docs/logo.png", "reason": "binary", "files": 1 },
    { "path": "package-lock.json", "reason": "generated", "files": 1 }
  ],
  "reviews": [
    {
      "id": "rev_01JEY5C9P4H7RWA2T6M3ZKX8QD",
      "commitSha": "3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b",
      "modelId": "claude-opus-5-5",
      "provider": "anthropic",
      "model": "claude-opus-5-5",
      "status": "completed",
      "verdict": "scary",
      "summary": "A JSON parsing library that does what it says. Two things to know: installing it downloads and runs a prebuilt binary, and it reports anonymous usage statistics to the project's server.",
      "reasons": ` + reasonsJSON + `,
      "coverage": { "status": "full", "filesReviewed": 212, "filesSkipped": 4 },
      "failure": null,
      "engineVersion": "1.0.0",
      "startedAt": "2026-12-12T09:14:06Z",
      "finishedAt": "2026-12-12T09:14:41Z"
    }
  ]
}`

// InfoJSON is mcp-api.md section 6.1.
const InfoJSON = `{
  "name": "RepoVouch at example.org",
  "description": "Community instance operated by Example Org.",
  "apiVersion": "v1",
  "serverVersion": "1.0.0",
  "engineVersion": "1.0.0",
  "webBaseUrl": "https://repovouch.example.org",
  "operatorContact": "mailto:security@example.org",
  "supportedHosts": [
    { "host": "github.com", "kind": "github", "displayName": "GitHub" }
  ],
  "defaultHost": "github.com",
  "review": {
    "available": true,
    "model": "claude-opus-5-5"
  },
  "access": {
    "anonymousRead": true,
    "anonymousSubmission": "open"
  },
  "limits": {
    "anonymousReadsPerMinute": 60,
    "anonymousChecksPerDay": 5,
    "refFreshnessSeconds": 86400,
    "maxRepositorySizeMb": 500,
    "maxPageSize": 100
  }
}`

// LookupConfirmedJSON is mcp-api.md section 6.2 example A.
var LookupConfirmedJSON = `{
  "match": "confirmed",
  "reason": null,
  "repository": ` + repositoryJSON + `,
  "ref": { "type": "commit", "name": "3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b" },
  "resolvedCommitSha": "3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b",
  "refObservedAt": null,
  "report": ` + ReportJSON + `,
  "related": null,
  "pendingRequest": null,
  "canRequestCheck": false,
  "evaluatedAt": "2026-12-13T10:00:00Z"
}`

// LookupRefUnconfirmedJSON is mcp-api.md section 6.2 example B.
var LookupRefUnconfirmedJSON = `{
  "match": "ref_unconfirmed",
  "reason": "commit_not_checked",
  "repository": ` + repositoryJSON + `,
  "ref": { "type": "commit", "name": "9b8e7d6c5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c" },
  "resolvedCommitSha": "9b8e7d6c5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c",
  "refObservedAt": null,
  "report": null,
  "related": {
    "refLastReport": null,
    "defaultBranchReport": ` + ReportSummaryJSON + `,
    "latestReport": ` + ReportSummaryJSON + `,
    "reportedCommitCount": 1
  },
  "pendingRequest": null,
  "canRequestCheck": true,
  "evaluatedAt": "2026-12-13T10:00:00Z"
}`

// LookupRepositoryUncheckedJSON is mcp-api.md section 6.2 example C.
const LookupRepositoryUncheckedJSON = `{
  "match": "repository_unchecked",
  "reason": "repository_not_checked",
  "repository": {
    "id": null,
    "host": "github.com",
    "owner": "someone",
    "name": "brand-new-tool",
    "slug": "github.com/someone/brand-new-tool",
    "url": "https://github.com/someone/brand-new-tool",
    "defaultBranch": null
  },
  "ref": { "type": "default_branch", "name": null },
  "resolvedCommitSha": null,
  "refObservedAt": null,
  "report": null,
  "related": null,
  "pendingRequest": null,
  "canRequestCheck": true,
  "evaluatedAt": "2026-12-13T10:00:00Z"
}`

// CheckRequestQueuedJSON is shared-model.md section 8.2 (queued example).
var CheckRequestQueuedJSON = `{
  "id": "req_01JF2Z8K4QW3N7T5XH9RBCDVEM",
  "status": "queued",
  "repository": ` + repositoryJSON + `,
  "ref": { "type": "commit", "name": "9b8e7d6c5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c" },
  "models": ["claude-opus-5-5"],
  "resolvedCommitSha": "9b8e7d6c5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c",
  "report": null,
  "failure": null,
  "queuePosition": 3,
  "pollAfterSeconds": 10,
  "createdAt": "2026-12-13T10:00:12Z",
  "startedAt": null,
  "finishedAt": null
}`

// CheckRequestRunningJSON is mcp-api.md section 6.4 example A.
var CheckRequestRunningJSON = `{
  "id": "req_01JF2Z8K4QW3N7T5XH9RBCDVEM",
  "status": "running",
  "repository": ` + repositoryJSON + `,
  "ref": { "type": "commit", "name": "9b8e7d6c5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c" },
  "models": ["claude-opus-5-5"],
  "resolvedCommitSha": "9b8e7d6c5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c",
  "report": null,
  "failure": null,
  "queuePosition": null,
  "pollAfterSeconds": 5,
  "createdAt": "2026-12-13T10:00:12Z",
  "startedAt": "2026-12-13T10:00:40Z",
  "finishedAt": null
}`

// CheckRequestCompletedForQueuedJSON is the queued request of the fixtures
// above after completion. The contract shows the completed shape only for a
// branch ref (mcp-api.md 6.3 example C); this variant keeps the commit ref.
var CheckRequestCompletedForQueuedJSON = `{
  "id": "req_01JF2Z8K4QW3N7T5XH9RBCDVEM",
  "status": "completed",
  "repository": ` + repositoryJSON + `,
  "ref": { "type": "commit", "name": "9b8e7d6c5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c" },
  "models": ["claude-opus-5-5"],
  "resolvedCommitSha": "9b8e7d6c5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c",
  "report": ` + strings.Replace(ReportSummaryJSON, CheckedSHA, UncheckedSHA, 1) + `,
  "failure": null,
  "queuePosition": null,
  "pollAfterSeconds": null,
  "createdAt": "2026-12-13T10:00:12Z",
  "startedAt": "2026-12-13T10:00:40Z",
  "finishedAt": "2026-12-13T10:01:20Z"
}`

// CheckRequestCompletedBranchJSON is the request of mcp-api.md 6.3 example C.
var CheckRequestCompletedBranchJSON = `{
  "id": "req_01JEY5B2XG8N4VQ7D3WKT6HZ9A",
  "status": "completed",
  "repository": ` + repositoryJSON + `,
  "ref": { "type": "branch", "name": "main" },
  "models": ["claude-opus-5-5"],
  "resolvedCommitSha": "3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b",
  "report": ` + ReportSummaryJSON + `,
  "failure": null,
  "queuePosition": null,
  "pollAfterSeconds": null,
  "createdAt": "2026-12-12T09:14:03Z",
  "startedAt": "2026-12-12T09:14:05Z",
  "finishedAt": "2026-12-12T09:14:41Z"
}`

// CheckRequestFailedJSON is mcp-api.md section 6.4 example C.
const CheckRequestFailedJSON = `{
  "id": "req_01JF30M7C5T9XK2B8QWE4HNZ6D",
  "status": "failed",
  "repository": {
    "id": "repo_01JF30M6Z1R4D8VXA3K7TQ5WBN",
    "host": "github.com",
    "owner": "someone",
    "name": "brand-new-tool",
    "slug": "github.com/someone/brand-new-tool",
    "url": "https://github.com/someone/brand-new-tool",
    "defaultBranch": "main"
  },
  "ref": { "type": "branch", "name": "release-2" },
  "models": ["claude-opus-5-5"],
  "resolvedCommitSha": null,
  "report": null,
  "failure": {
    "code": "ref_not_found",
    "message": "Neither a branch nor a tag named 'release-2' exists in github.com/someone/brand-new-tool.",
    "retryable": false
  },
  "queuePosition": null,
  "pollAfterSeconds": null,
  "createdAt": "2026-12-13T10:05:00Z",
  "startedAt": "2026-12-13T10:05:02Z",
  "finishedAt": "2026-12-13T10:05:03Z"
}`

// ReviewDeclinedFailureJSON is the failure of a declined review (mcp-api.md
// section 6.4 example C).
const ReviewDeclinedFailureJSON = `{
  "code": "review_declined",
  "message": "The reviewer model declined to review this repository. No verdict was produced.",
  "retryable": false
}`

// SubmitCreatedJSON is mcp-api.md section 6.3 example A.
var SubmitCreatedJSON = `{ "disposition": "created", "request": ` + CheckRequestQueuedJSON + ` }`

// SubmitJoinedJSON is mcp-api.md section 6.3 example B.
var SubmitJoinedJSON = `{ "disposition": "joined", "request": ` + CheckRequestRunningJSON + ` }`

// SubmitAlreadyCurrentJSON is mcp-api.md section 6.3 example C.
var SubmitAlreadyCurrentJSON = `{ "disposition": "already_current", "request": ` + CheckRequestCompletedBranchJSON + ` }`

// IDs of the multi-model report fixture.
const (
	MultiReportID = "rpt_01JF4A1B2C3D4E5F6G7H8J9K0M"
	MultiReqID    = "req_01JF4A0T9V8W7X6Y5Z4A3B2C1D"
)

// ReportMultiJSON is a report with three member reviews (mcp-api.md section
// 6.5, second example): claude-opus-5-5 says scary, gpt-5 says safe and
// local-llama failed. The tie of one scary and one safe vote resolves to
// scary (shared-model.md section 6.8); summary and reasons are those of the
// representative review, claude-opus-5-5.
var ReportMultiJSON = Modify(ReportJSON, func(m map[string]any) {
	m["id"] = MultiReportID
	m["votes"] = map[string]any{"safe": 1, "scary": 1, "unsafe": 0}
	m["reviewers"] = []any{
		map[string]any{"reviewId": "rev_01JF4A0V1W2X3Y4Z5A6B7C8D9E", "modelId": "claude-opus-5-5", "provider": "anthropic", "model": "claude-opus-5-5", "status": "completed", "verdict": "scary", "failureCode": nil},
		map[string]any{"reviewId": "rev_01JF4A0V1W2X3Y4Z5A6B7C8D9F", "modelId": "gpt-5", "provider": "openai_compatible", "model": "gpt-5-2026-08-01", "status": "completed", "verdict": "safe", "failureCode": nil},
		map[string]any{"reviewId": "rev_01JF4A0V1W2X3Y4Z5A6B7C8D9G", "modelId": "local-llama", "provider": "openai_compatible", "model": nil, "status": "failed", "verdict": nil, "failureCode": "upstream_unavailable"},
	}
	claude := m["reviews"].([]any)[0].(map[string]any)
	claude["id"] = "rev_01JF4A0V1W2X3Y4Z5A6B7C8D9E"
	m["reviews"] = []any{
		claude,
		map[string]any{
			"id": "rev_01JF4A0V1W2X3Y4Z5A6B7C8D9F", "commitSha": CheckedSHA, "modelId": "gpt-5", "provider": "openai_compatible", "model": "gpt-5-2026-08-01",
			"status": "completed", "verdict": "safe",
			"summary":  "A JSON parsing library. The install script and the usage statistics are documented behaviour and not concerning.",
			"reasons":  []any{},
			"coverage": map[string]any{"status": "full", "filesReviewed": 212, "filesSkipped": 4},
			"failure":  nil, "engineVersion": "1.0.0", "startedAt": "2026-12-12T09:14:06Z", "finishedAt": "2026-12-12T09:14:39Z",
		},
		map[string]any{
			"id": "rev_01JF4A0V1W2X3Y4Z5A6B7C8D9G", "commitSha": CheckedSHA, "modelId": "local-llama", "provider": "openai_compatible", "model": nil,
			"status": "failed", "verdict": nil, "summary": nil, "reasons": []any{}, "coverage": nil,
			"failure":       map[string]any{"code": "upstream_unavailable", "message": "The model provider could not be reached.", "retryable": true},
			"engineVersion": "1.0.0", "startedAt": "2026-12-12T09:14:06Z", "finishedAt": "2026-12-12T09:15:02Z",
		},
	}
})

// ReportMultiSummaryJSON is ReportMultiJSON as a ReportSummary.
var ReportMultiSummaryJSON = Modify(ReportMultiJSON, func(m map[string]any) {
	for _, k := range []string{"startedAt", "reasons", "skipped", "reviews"} {
		delete(m, k)
	}
})

// CheckRequestCompletedMultiJSON is a completed request that three models
// reviewed, with ReportMultiSummaryJSON as its report.
var CheckRequestCompletedMultiJSON = Modify(CheckRequestCompletedForQueuedJSON, func(m map[string]any) {
	var rep map[string]any
	if err := json.Unmarshal([]byte(ReportMultiSummaryJSON), &rep); err != nil {
		panic(err)
	}
	m["id"] = MultiReqID
	m["ref"] = map[string]any{"type": "commit", "name": CheckedSHA}
	m["resolvedCommitSha"] = CheckedSHA
	m["models"] = []any{"claude-opus-5-5", "gpt-5", "local-llama"}
	m["report"] = rep
})

// ModelsJSON is mcp-api.md section 6.7.
const ModelsJSON = `{
  "models": [
    { "id": "claude-opus-5-5", "provider": "anthropic", "model": "claude-opus-5-5", "isDefault": true },
    { "id": "gpt-5", "provider": "openai_compatible", "model": "gpt-5", "isDefault": false }
  ]
}`

// Problem builds a problem+json body (shared-model.md section 10.3) with
// optional extra members.
func Problem(code string, status int, detail string, extra map[string]any) string {
	m := map[string]any{
		"type":     "urn:repovouch:problem:" + code,
		"title":    code,
		"status":   status,
		"detail":   detail,
		"instance": "/api/v1/test",
		"code":     code,
		"traceId":  "7f3c2a9e41d84b0c",
		"errors":   nil,
	}
	for k, v := range extra {
		m[k] = v
	}
	b, err := json.Marshal(m)
	if err != nil {
		panic(err)
	}
	return string(b)
}

// Modify decodes fixture JSON into a generic map, applies f and re-encodes it.
func Modify(fixture string, f func(m map[string]any)) string {
	var m map[string]any
	if err := json.Unmarshal([]byte(fixture), &m); err != nil {
		panic(err)
	}
	f(m)
	b, err := json.Marshal(m)
	if err != nil {
		panic(err)
	}
	return string(b)
}
