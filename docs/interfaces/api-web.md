# Contract: `repovouch-api` ↔ `repovouch-web`

Status: v1 contract. This document defines how the public website (`repovouch-web`, an Angular single-page application) talks to `repovouch-api`.

All domain types and HTTP conventions (problem details, rate limits, pagination) are defined in [`shared-model.md`](shared-model.md), referenced here as "SM section N". Endpoints shared with the MCP are defined once, in [`mcp-api.md`](mcp-api.md) section 6, and are profiled here for the browser. Endpoints that only the website needs are defined here (5.6 and 5.7).

The key words MUST, MUST NOT, SHOULD and MAY are used as defined in RFC 2119.

Contents:

1. Scope and principles
2. Authentication decision
3. Anonymous submission policy and proof of work
4. What the website needs, and where it gets it
5. Endpoint reference (browser profile)
6. CORS and browser requirements
7. Website routes and deep links
8. Presentation requirements
9. Website runtime configuration
10. Future

---

## 1. Scope and principles

- The website is a static single-page application. It has no backend of its own, no database, no sessions and no user accounts.
- It consumes the same `/api/v1` endpoints as every other client. There is no separate "web API".
- The API is the only place where repository strings and refs are parsed, and the only component that talks to the LLM that gives verdicts (SM sections 2.3, 3.3, 6). The website sends the user's input as typed (trimmed) and renders what comes back.
- Everything the website shows is public data about public repositories. There is nothing user-specific to protect.

---

## 2. Authentication decision

**The website calls the API as an anonymous caller: no token, no cookie, no session.** (Caller kinds are defined in SM section 10.2.)

Justification:

1. **A browser cannot keep a secret.** Any token shipped to a single-page application is readable by every visitor. A "web token" would give the appearance of protection without providing any.
2. **There is nothing private to gate.** RepoVouch only checks publicly readable repositories and every result is public by design. Reads need abuse protection, not authorization.
3. **No ambient credentials means no CSRF surface** and simple CORS (section 6).
4. **Abuse control does not need identity.** It is handled by layered, operator-tunable limits:

| Layer | Protects against | Mechanism |
|---|---|---|
| Per-IP `read` bucket | Scraping, hammering | 60 requests per minute per IP by default (SM section 10.4) |
| Per-IP `checks` bucket | One client flooding the queue | 3 new checks per day per IP by default |
| Global anonymous `checks` cap | Distributed flooding | 50 new checks per day across all anonymous callers by default |
| Deduplication | Repeated requests for the same ref | `joined` / `already_current` cost nothing (SM section 8.5) |
| Queue capacity | Overload from any source | `503 queue_full` |
| Submission mode (section 3) | Automated submission | Optional proof of work, or anonymous submission switched off |

5. **Operators keep control.** Two settings in `GET /api/v1/info` (`access.anonymousRead`, `access.anonymousSubmission`) let an operator run anything from a fully open public instance to a token-only private one. Every new check is an LLM call the operator pays for (`admin.md` section 5.3), so the `checks` limits are the ones that protect the budget.

Read endpoints are therefore anonymous with IP rate limiting, and check requests from the website are anonymous but more tightly limited.

### 2.1 Private instances (`anonymousRead = false`)

When an operator disables anonymous reads, a browser cannot call the API directly. The supported way to still offer a website is **proxied token mode**: the web container's reverse proxy adds `Authorization: Bearer <token>` to requests it forwards to the API (section 9), and the operator restricts who can reach the website (VPN, SSO proxy). The token never reaches the browser. The contract is unchanged; the API simply sees a token caller, and the limits of that one token are shared by all website users.

The website MUST work without code changes in both modes. It detects nothing; it only reacts to `/info` and to error responses (section 8.5).

---

## 3. Anonymous submission policy and proof of work

### 3.1 Modes

`ServerInfo.access.anonymousSubmission` (operator setting, default `proof_of_work`, because every new check is an LLM request the operator pays for):

| Mode | Behavior of anonymous `POST /api/v1/check-requests` | Website behavior |
|---|---|---|
| `open` | Accepted, subject to the anonymous `checks` limits. | Shows the "Request check" action. |
| `proof_of_work` | Accepted only with a valid `proof` (3.3), then subject to the same limits. | Solves a challenge in the background before submitting. |
| `disabled` | Rejected with `403 anonymous_submission_disabled`. | Hides the action and explains that checks can be requested through the MCP or API with a token from the operator (`operatorContact`). |

The mode applies to anonymous callers only. Token callers never need a proof.

### 3.2 Limits for anonymous callers

Defined in SM section 10.4 and published in `ServerInfo.limits` (`anonymousReadsPerMinute`, `anonymousChecksPerDay`). The global anonymous cap is not published. When either the per-IP or the global `checks` limit is exhausted the API answers `429 rate_limited` with `bucket = checks`.

### 3.3 Proof of work

A stateless, privacy-preserving hook that makes automated mass submission expensive without third-party CAPTCHA services.

`Challenge` (response of 5.7):

| Field | Type | Description |
|---|---|---|
| `challenge` | `string` | Opaque string issued by the server, at most 512 characters, containing only `A-Z a-z 0-9 . _ -`. |
| `algorithm` | `string` (open enum) | `sha256-leading-zero-bits` in v1. A website that does not know the algorithm MUST NOT submit and shows the "disabled" explanation instead. |
| `difficulty` | `integer` | Required number of leading zero bits, 1 to 32. Operator default: 18. |
| `expiresAt` | `timestamp` | The proof must be submitted before this time (5 minutes after issue). |

Solving (`sha256-leading-zero-bits`): find a `nonce`, a non-negative integer written in decimal ASCII without leading zeros, such that

```
SHA-256( UTF-8( challenge + ":" + nonce ) )
```

has at least `difficulty` leading zero bits (counting from the most significant bit of the first byte). The website iterates `nonce = 0, 1, 2, ...` in a Web Worker. At difficulty 18 this takes about 260,000 hashes on average.

`ProofOfWork` (the `proof` field of the submission body):

| Field | Type | Description |
|---|---|---|
| `challenge` | `string` | The `challenge` string, unchanged. |
| `nonce` | `string` | The solution, matching `^(0\|[1-9][0-9]{0,18})$`. |

Server-side verification, in this order: the challenge was issued by this server and is unmodified; it has not expired; it has not been verified before (each challenge is single-use); the hash condition holds. Any failure is `403 challenge_invalid`. A missing `proof` is `403 challenge_required`.

The proof is only examined when the submission would create a new request (step 7 of the processing order in `mcp-api.md` section 6.3). Submissions that end as `joined` or `already_current` never need one. The website therefore only needs a proof when the preceding lookup said `canRequestCheck = true`.

---

## 4. What the website needs, and where it gets it

| Website need | Endpoint | Defined in |
|---|---|---|
| Instance name, supported hosts, limits, submission mode | `GET /api/v1/info` | `mcp-api.md` 6.1, profile 5.1 |
| Search: look up a repository, branch, tag or commit | `GET /api/v1/lookup` | `mcp-api.md` 6.2, profile 5.2 |
| Request a check | `POST /api/v1/check-requests` | `mcp-api.md` 6.3, profile 5.3 |
| Follow a requested check | `GET /api/v1/check-requests/{requestId}` | `mcp-api.md` 6.4, profile 5.4 |
| Report detail page | `GET /api/v1/reports/{reportId}` | `mcp-api.md` 6.5, profile 5.5 |
| History of checks for one repository | `GET /api/v1/reports?repository=...` | here, 5.6 |
| Recent checks (public feed) | `GET /api/v1/reports` | here, 5.6 |
| Proof-of-work challenge | `POST /api/v1/challenges` | here, 5.7 |
| Review models for the model selector | `GET /api/v1/models` | `mcp-api.md` 6.7, profile 5.8 |

The website does not call `GET /api/v1/token` or any `/api/v1/admin/*` endpoint. There is no operator UI in v1.

---

## 5. Endpoint reference (browser profile)

For endpoints 5.1 to 5.5 the request parameters, response types and error codes are exactly those of `mcp-api.md` section 6. This section adds only what is specific to the browser. Browser requests carry no `Authorization` header; the examples assume same-origin deployment (section 9), so paths are relative.

Errors every call can return: `401 unauthorized` (only when `anonymousRead = false` and no proxy token is configured), `429 rate_limited`, `500`, `503` (SM section 10.3).

### 5.1 `GET /api/v1/info`

Called once at application start and cached for the session. The website uses:

| Field | Use |
|---|---|
| `name`, `description`, `operatorContact` | Header, footer, about page. |
| `supportedHosts`, `defaultHost` | Search box hint and client-side help text. Not for validation: the API validates. |
| `review.available` | Whether new checks can be requested at all (8.2). |
| `review.model`, `engineVersion` | "How we review" section (the default model), and to flag reports made by an older engine version (8.4). |
| `access.anonymousSubmission` | Whether and how to offer "Request check" (3.1). |
| `limits.anonymousChecksPerDay`, `limits.refFreshnessSeconds` | Explanatory text ("branch results are trusted for 24 hours"). |
| `limits.maxPageSize` | Upper bound for page-size controls. |

The full response example is in `mcp-api.md` section 6.1.

### 5.2 `GET /api/v1/lookup`

The search action. The website passes the search box content as `repository` and, when the user filled the optional ref field, `ref` (and `refType` only when the user explicitly picked one).

Always `200` with a `LookupResult` (SM section 9.4) for all three outcomes. The examples below complement `mcp-api.md` section 6.2 (confirmed commit, unchecked commit, unchecked repository) and use the same abbreviation of nested objects.

#### Example A: confirmed, default branch

Asked at 2026-12-12T15:30:00Z, about six hours after `main` was checked. The pointer is fresh, so the answer is `confirmed`, and it says which commit it applies to and when the branch was observed.

```http
GET /api/v1/lookup?repository=acme-labs%2Ffast-json HTTP/1.1
Accept: application/json
```

```http
HTTP/1.1 200 OK
Content-Type: application/json
Cache-Control: no-store
RateLimit-Limit: 60
RateLimit-Remaining: 58
RateLimit-Reset: 31

{
  "match": "confirmed",
  "reason": null,
  "repository": {
    "id": "repo_01JEY4T3M8Q2ZK6W9V5XB7NDCH",
    "host": "github.com",
    "owner": "acme-labs",
    "name": "fast-json",
    "slug": "github.com/acme-labs/fast-json",
    "url": "https://github.com/acme-labs/fast-json",
    "defaultBranch": "main"
  },
  "ref": { "type": "default_branch", "name": "main" },
  "resolvedCommitSha": "3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b",
  "refObservedAt": "2026-12-12T09:14:06Z",
  "report": {
    "id": "rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD",
    "verdict": "scary",
    "...": "the complete Report, exactly as shown in mcp-api.md section 6.5"
  },
  "related": null,
  "pendingRequest": null,
  "canRequestCheck": false,
  "evaluatedAt": "2026-12-12T15:30:00Z"
}
```

#### Example B: unconfirmed ref, stale branch

The same question asked at 2026-12-13T10:00:00Z. The observation of `main` is now older than `refFreshnessSeconds` (24 hours), so the server no longer vouches for the branch. It reports the last known state under `related` and lets the caller request a re-check.

```http
GET /api/v1/lookup?repository=github.com%2Facme-labs%2Ffast-json&ref=main&refType=branch HTTP/1.1
Accept: application/json
```

```http
HTTP/1.1 200 OK
Content-Type: application/json
Cache-Control: no-store
RateLimit-Limit: 60
RateLimit-Remaining: 59
RateLimit-Reset: 60

{
  "match": "ref_unconfirmed",
  "reason": "ref_stale",
  "repository": {
    "slug": "github.com/acme-labs/fast-json",
    "...": "the complete Repository, as in example A"
  },
  "ref": { "type": "branch", "name": "main" },
  "resolvedCommitSha": "3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b",
  "refObservedAt": "2026-12-12T09:14:06Z",
  "report": null,
  "related": {
    "refLastReport": {
      "id": "rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD",
      "repository": {
        "slug": "github.com/acme-labs/fast-json",
        "...": "the complete Repository, as in example A"
      },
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
    },
    "defaultBranchReport": {
      "id": "rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD",
      "...": "same ReportSummary as refLastReport (main is the default branch)"
    },
    "latestReport": {
      "id": "rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD",
      "...": "same ReportSummary as refLastReport"
    },
    "reportedCommitCount": 1
  },
  "pendingRequest": null,
  "canRequestCheck": true,
  "evaluatedAt": "2026-12-13T10:00:00Z"
}
```

The `scary` verdict here is the last known state of `main`, shown as related information. The lookup itself has no verdict.

Error example (a URL with a path suffix):

```http
HTTP/1.1 400 Bad Request
Content-Type: application/problem+json

{
  "type": "urn:repovouch:problem:invalid_repository",
  "title": "Invalid repository",
  "status": 400,
  "detail": "'github.com/acme-labs/fast-json/tree/main' contains extra path segments. Pass the branch, tag or commit in 'ref'.",
  "instance": "/api/v1/lookup",
  "code": "invalid_repository",
  "traceId": "7f3c2a9e41d84b0c",
  "errors": null
}
```

### 5.3 `POST /api/v1/check-requests`

Submitting a check from the website. Body and response as in `mcp-api.md` section 6.3. The website never sends `force`. It sends `models` only when the user selected something other than just the default model in the model selector (8.2).

Flow:

1. Offer the action only when the last lookup returned `canRequestCheck = true`, `review.available` is `true` and `access.anonymousSubmission` is not `disabled` (8.2).
2. If the mode is `proof_of_work`: call 5.7, solve the challenge, include the result as `proof`.
3. `POST`. On `202` or `200`, navigate to the request's status page (`/requests/{id}`, section 7) and start polling (5.4). A `200` with `already_current` can be shown immediately as a result.

#### Example: created, with proof of work

```http
POST /api/v1/check-requests HTTP/1.1
Accept: application/json
Content-Type: application/json

{
  "repository": "github.com/acme-labs/fast-json",
  "ref": "main",
  "refType": "branch",
  "proof": {
    "challenge": "v1.1797156300.kq3ZxF0v8mT2bN7c.Yb2m9QeX4sHk0TzLw7RrVg",
    "nonce": "184467"
  }
}
```

```http
HTTP/1.1 202 Accepted
Content-Type: application/json
Location: /api/v1/check-requests/req_01JF2ZA6H3V8D5KQ9X2TBWN7CM
RateLimit-Limit: 3
RateLimit-Remaining: 2
RateLimit-Reset: 50370

{
  "disposition": "created",
  "request": {
    "id": "req_01JF2ZA6H3V8D5KQ9X2TBWN7CM",
    "status": "queued",
    "repository": {
      "id": "repo_01JEY4T3M8Q2ZK6W9V5XB7NDCH",
      "host": "github.com",
      "owner": "acme-labs",
      "name": "fast-json",
      "slug": "github.com/acme-labs/fast-json",
      "url": "https://github.com/acme-labs/fast-json",
      "defaultBranch": "main"
    },
    "ref": { "type": "branch", "name": "main" },
    "models": ["claude-opus-5-5"],
    "resolvedCommitSha": null,
    "report": null,
    "failure": null,
    "queuePosition": 1,
    "pollAfterSeconds": 5,
    "createdAt": "2026-12-13T10:00:30Z",
    "startedAt": null,
    "finishedAt": null
  }
}
```

(The challenge and nonce values are illustrative, not a real solution.) In `open` mode the request is the same without `proof`.

If `main` still points at the already-reported commit, this request completes within seconds: the worker re-resolves the branch, refreshes the pointer and attaches the existing report without a new review (SM section 3.5).

Web-specific errors:

| Code | Website reaction |
|---|---|
| `403 anonymous_submission_disabled` | Show the "disabled" explanation (3.1); refresh the cached `/info`. |
| `403 challenge_required` | The mode changed to `proof_of_work`; refresh `/info`, obtain a challenge, retry once. |
| `403 challenge_invalid` | Obtain a new challenge and retry once; then show an error. |
| `400 unknown_model` | The model list changed: reload the model selector (5.8) and show `detail`. Do not retry automatically. |
| `429 rate_limited`, `bucket = checks` | "The request limit for today is reached. It resets at `{resetAt}`." Do not retry. With several models selected, add that each model counts as one check. |
| `503 queue_full` | "The queue is full. Try again in `{retryAfterSeconds}` seconds." |
| `503 checks_unavailable` | "This instance cannot run new checks at the moment." Refresh the cached `/info`. Do not retry. |

Example of the disabled case:

```http
HTTP/1.1 403 Forbidden
Content-Type: application/problem+json

{
  "type": "urn:repovouch:problem:anonymous_submission_disabled",
  "title": "Anonymous submission disabled",
  "status": 403,
  "detail": "This server only accepts check requests made with an API token.",
  "instance": "/api/v1/check-requests",
  "code": "anonymous_submission_disabled",
  "traceId": "c0a8e2f17b934d55",
  "errors": null
}
```

### 5.4 `GET /api/v1/check-requests/{requestId}`

Status page and inline progress. Response as in `mcp-api.md` section 6.4; polling rules as in `mcp-api.md` section 7. In the browser, additionally:

- Wait `pollAfterSeconds` between polls; never poll faster.
- Pause polling while the document is hidden (`visibilitychange`) and resume with one immediate poll when it becomes visible.
- Stop on `completed` or `failed`. On `completed`, show the verdict and summary from the embedded `report` (8.4) and link to `/reports/{report.id}`. On `failed`, show the failure (8.4).
- On `429`, pause for `Retry-After` seconds, then resume.
- A status page is shareable: anyone can open `/requests/{requestId}`.

Example (completed; the request created in 5.3, the branch had not moved):

```http
GET /api/v1/check-requests/req_01JF2ZA6H3V8D5KQ9X2TBWN7CM HTTP/1.1
Accept: application/json
```

```http
HTTP/1.1 200 OK
Content-Type: application/json
Cache-Control: no-store

{
  "id": "req_01JF2ZA6H3V8D5KQ9X2TBWN7CM",
  "status": "completed",
  "repository": {
    "slug": "github.com/acme-labs/fast-json",
    "...": "the complete Repository, as in 5.3"
  },
  "ref": { "type": "branch", "name": "main" },
  "models": ["claude-opus-5-5"],
  "resolvedCommitSha": "3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b",
  "report": {
    "id": "rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD",
    "commitSha": "3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b",
    "refs": [
      { "type": "branch", "name": "main", "observedAt": "2026-12-13T10:00:32Z" }
    ],
    "verdict": "scary",
    "completedAt": "2026-12-12T09:14:41Z",
    "...": "the remaining ReportSummary fields, as in 5.2 example B"
  },
  "failure": null,
  "queuePosition": null,
  "pollAfterSeconds": null,
  "createdAt": "2026-12-13T10:00:30Z",
  "startedAt": "2026-12-13T10:00:31Z",
  "finishedAt": "2026-12-13T10:00:33Z"
}
```

Note `refs[0].observedAt`: the pointer was refreshed by this request, while the report itself (`completedAt`) is the one from the day before. No new review ran.

### 5.5 `GET /api/v1/reports/{reportId}`

Report detail page. Response: `Report` (SM section 7.5); full example in `mcp-api.md` section 6.5. No parameters, no pagination.

`404 not_found` renders a "report not found" page.

### 5.6 `GET /api/v1/reports`

Lists report summaries, newest first. This one endpoint serves both the **history of a repository** (with `repository`) and the **recent public feed** (without).

Authentication: anonymous when `anonymousRead = true`; otherwise scope `read`.

Query parameters:

| Parameter | Type | Default | Description |
|---|---|---|---|
| `repository` | string | none | Restrict to one repository. Normalized as in SM section 2.3. A well-formed repository the server does not know yields an empty page, not an error. |
| `verdict` | `enum(safe, scary, unsafe)` | none | Restrict to reports with this verdict. |
| `includeSuperseded` | `boolean` (`true` / `false`) | `false` | When `false`, only the latest report of each commit is listed (`isLatest = true`). When `true`, older reports of re-checked commits are included. |
| `limit` | integer | `20` | SM section 10.5. |
| `cursor` | string | none | SM section 10.5. |

Order: `completedAt` descending, then `id` descending.

Response `200`: `Page<ReportSummary>` (SM sections 10.5, 7.4).

Errors: `400 invalid_request` (bad `verdict`, `limit`, `cursor`, `includeSuperseded`), `400 invalid_repository`, `422 unsupported_host`.

#### Example A: recent feed

```http
GET /api/v1/reports?limit=2 HTTP/1.1
Accept: application/json
```

```http
HTTP/1.1 200 OK
Content-Type: application/json
Cache-Control: no-store
RateLimit-Limit: 60
RateLimit-Remaining: 57
RateLimit-Reset: 44

{
  "items": [
    {
      "id": "rpt_01JF1C2R8V5N9KQ4B7D3XTZHWM",
      "repository": {
        "id": "repo_01JF1B6Q9D3M7XZ2K5T8WHVNCA",
        "host": "github.com",
        "owner": "octo-tools",
        "name": "img-resize",
        "slug": "github.com/octo-tools/img-resize",
        "url": "https://github.com/octo-tools/img-resize",
        "defaultBranch": "master"
      },
      "commitSha": "c4d5e6f7a8b9c0d1e2f3a4b5c6d7e8f9a0b1c2d3",
      "commitDate": "2026-12-13T07:55:40Z",
      "refs": [
        { "type": "branch", "name": "master", "observedAt": "2026-12-13T08:40:52Z" }
      ],
      "verdict": "unsafe",
      "summary": "Presented as an image resizing tool, but its install script reads SSH keys and cloud credentials from the home directory and uploads them to a hard-coded server. Do not install it.",
      "coverage": { "status": "full", "filesReviewed": 38, "filesSkipped": 6 },
      "model": "claude-opus-5-5",
      "engineVersion": "1.0.0",
      "isLatest": true,
      "completedAt": "2026-12-13T08:41:19Z",
      "votes": { "safe": 0, "scary": 0, "unsafe": 1 },
      "reviewers": [
        {
          "reviewId": "rev_01JF1C2R8V5N9KQ4B7D3XTZHWM",
          "modelId": "claude-opus-5-5",
          "provider": "anthropic",
          "model": "claude-opus-5-5",
          "status": "completed",
          "verdict": "unsafe",
          "failureCode": null
        }
      ]
    },
    {
      "id": "rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD",
      "verdict": "scary",
      "...": "the complete ReportSummary of acme-labs/fast-json, as in 5.2 example B"
    }
  ],
  "nextCursor": "eyJ0IjoiMjAyNi0xMi0xMlQwOToxNDo0MVoiLCJpIjoicnB0XzAxSkVZNUM5UDRIN1JXQTJUNk0zWktYOFFEIn0"
}
```

#### Example B: history of one repository, last page

```http
GET /api/v1/reports?repository=github.com%2Facme-labs%2Ffast-json&includeSuperseded=true HTTP/1.1
Accept: application/json
```

```http
HTTP/1.1 200 OK
Content-Type: application/json
Cache-Control: no-store

{
  "items": [
    {
      "id": "rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD",
      "verdict": "scary",
      "...": "the complete ReportSummary, as in 5.2 example B"
    }
  ],
  "nextCursor": null
}
```

A repository with no reports (or unknown to the server) returns `{ "items": [], "nextCursor": null }`.

Notes for the feed: every completed check on the instance is public and appears here. There is no way to submit a "private" check in v1; the website SHOULD say so next to the "Request check" action.

### 5.7 `POST /api/v1/challenges`

Issues a proof-of-work challenge (3.3). Only meaningful to anonymous callers; no authentication.

Request: no body.

Response `201 Created`: `Challenge` (3.3).

Errors: `404 not_found` when `anonymousSubmission` is not `proof_of_work`; `429 rate_limited` (`read` bucket).

```http
POST /api/v1/challenges HTTP/1.1
Accept: application/json
Content-Length: 0
```

```http
HTTP/1.1 201 Created
Content-Type: application/json
Cache-Control: no-store
RateLimit-Limit: 60
RateLimit-Remaining: 56
RateLimit-Reset: 12

{
  "challenge": "v1.1797156300.kq3ZxF0v8mT2bN7c.Yb2m9QeX4sHk0TzLw7RrVg",
  "algorithm": "sha256-leading-zero-bits",
  "difficulty": 18,
  "expiresAt": "2026-12-13T10:05:00Z"
}
```

The internal structure of `challenge` is the API's business (for example a version, an expiry, a random salt and an HMAC). The website treats it as an opaque string.

### 5.8 `GET /api/v1/models`

The configured review models, for the model selector of the "Request check" action (8.2). Response and errors as in `mcp-api.md` section 6.7. The website loads it once, when it first shows the action, and caches it for the session; it reloads it after `400 unknown_model`. If the call fails, the website offers no selector and submits without `models` (the default model).

The model history of a repository or commit, `GET /api/v1/model-reviews` (`mcp-api.md` section 6.8), is available to the website but not required: a report's `reviews` already holds every model review that took part in it.

---

## 6. CORS and browser requirements

### 6.1 Recommended: same origin

The reference deployment serves the website and the API from one origin: the web container's reverse proxy forwards `/api/` to the API (section 9, and the deployment sketch in [`README.md`](README.md)). No CORS headers are involved and none are required.

### 6.2 Cross-origin deployments

When the website is hosted on a different origin, the API MUST answer CORS as follows. Allowed origins come from the operator setting `REPOVOUCH_CORS_ALLOWED_ORIGINS` (`admin.md` section 5): a comma-separated list of exact origins, or `*`.

| Aspect | Requirement |
|---|---|
| `Access-Control-Allow-Origin` | The request's `Origin` if it is in the allow list (plus `Vary: Origin`), or `*` when the operator configured `*`. No header for other origins. |
| `Access-Control-Allow-Methods` | `GET, POST, OPTIONS` |
| `Access-Control-Allow-Headers` | `Accept, Content-Type, Authorization` |
| `Access-Control-Expose-Headers` | `RateLimit-Limit, RateLimit-Remaining, RateLimit-Reset, Retry-After, Location, X-Request-Id` |
| `Access-Control-Max-Age` | `600` |
| `Access-Control-Allow-Credentials` | MUST NOT be sent. The API sets no cookies and uses no ambient credentials. |
| Preflight | `OPTIONS` on any `/api/v1` path returns `204`, is not rate limited and needs no authentication. |
| Scope | CORS applies to `/api/v1/*` except `/api/v1/admin/*`, which sends no CORS headers. |

`*` is safe for a public instance because nothing is authenticated by ambient credentials; it merely lets other sites read public data.

### 6.3 Requirements on the website's HTTP client

- Send requests with credentials omitted (`fetch` `credentials: "omit"`, Angular `withCredentials: false`).
- Send only `Accept` and, on `POST`, `Content-Type: application/json`. No custom headers.
- Never embed an API token in the application bundle, in `config.json` or in browser storage.
- Read `RateLimit-*` and `Retry-After` when present, but rely on the problem body (`retryAfterSeconds`, `resetAt`) for display, since it is available even when headers are not exposed by an intermediary.
- Treat any non-2xx response as `application/problem+json` and branch on `code` (SM section 10.3). If the body is not a problem document (for example an HTML error page from a proxy), show a generic "server unavailable" message.

---

## 7. Website routes and deep links

These routes are part of the contract, because the API (`ServerInfo.webBaseUrl`) and the MCP build links to them. Client-side routing MUST support direct navigation (the web server falls back to `index.html`).

| Route | Page | Data |
|---|---|---|
| `/` | Home: search box and recent checks | 5.1, 5.6 (feed) |
| `/repo/{slug}` | Repository page: lookup result plus history. `{slug}` is `host/owner/name` as path segments, e.g. `/repo/github.com/acme-labs/fast-json`. Optional query parameters `ref` and `refType` select the ref; without them the default branch is looked up. | 5.2, 5.6 (history) |
| `/reports/{reportId}` | Report detail | 5.5 |
| `/requests/{requestId}` | Check request status | 5.4 |
| `/about` | Instance information, how repositories are reviewed (SM section 6.4, `review.model`), limits | 5.1 |

Link shapes used by other components: `{webBaseUrl}/reports/{reportId}` and `{webBaseUrl}/requests/{requestId}`.

The repository route takes whatever follows `/repo/` (all remaining path segments) and sends it to the API as `repository`. The website does not validate it.

---

## 8. Presentation requirements

### 8.1 The three lookup outcomes

The website MUST make the outcome unmistakable and MUST follow the presentation rule of SM section 9.4.

| `match` | Required presentation |
|---|---|
| `confirmed` | The report as described in 8.4: verdict badge, summary, reasons, coverage note, and the full commit SHA the verdict applies to. For a branch, tag or default-branch lookup, also: "`{ref}` pointed to this commit when last observed at `{refObservedAt}`". Link to the report page. If `canRequestCheck` is `true` (report no longer current), offer "Re-check". |
| `ref_unconfirmed` | A neutral "not confirmed" state with no verdict badge of its own. Headline by `reason`: `commit_not_checked`: "This commit has not been checked." `ref_not_seen`: "This branch or tag has not been checked." `ref_stale`: "This branch was last checked at commit `{resolvedCommitSha}` on `{refObservedAt}`. It may have changed since." Unknown reasons: "This ref cannot be confirmed." Below it, a clearly separated "What we know about this repository" block built from `related`, each entry labelled with its own commit and ref. Primary action: "Request check of this ref". |
| `repository_unchecked` | "This repository has not been checked." Primary action: "Request check". |

In every state, when `pendingRequest` is not `null`, replace the request action with the live status of that request (5.4).

A state without a verdict MUST NOT be styled like `safe`.

### 8.2 "Request check" action

Shown when `canRequestCheck = true`, `review.available = true` and `access.anonymousSubmission` is not `disabled`. It submits exactly the `repository`, `ref` and `refType` of the lookup that is on screen.

- **Model selector.** When `GET /api/v1/models` (5.8) lists more than one model, the action shows a list of checkboxes, one per model (label: `{id}` and, when different, `({model})`), with only the default model checked. At least one must stay checked. The selection is sent as `models` in list order; when only the default model is checked, `models` is omitted. Next to the selector: "Each selected model reviews the code independently; the verdict is their majority vote. Each model counts as one check against the daily limit." With a single model no selector is shown.

- When the mode is `disabled`, show the explanation of 3.1 with `operatorContact` instead.
- When `review.available` is `false`, show "This instance cannot run new checks at the moment." instead.

### 8.3 Untrusted content

A report's `summary` and its reasons' `title` and `explanation` are written by an LLM that read a possibly hostile repository (SM section 5.4). Paths (`locations[].path`, `skipped[].path`) and repository, owner, branch and tag names come from the repository or its host. All of it is attacker-influenced.

- Render it as plain text only: Angular interpolation, never `innerHTML` or sanitizer bypasses. Do not render Markdown from these fields and do not turn URLs inside the text into links.
- `locations[].url` and `repository.url`: render as links only if the URL scheme is `https` (or `http`); add `rel="noopener noreferrer nofollow"`. The link text is the path and line range, never the URL's own text.
- `failure.message` is written by the API but may quote repository-derived names; treat it as plain text as well.

### 8.4 Reports

Wherever a report or report summary is shown:

- **Verdict badge.** `safe`: green, "Safe". `scary`: amber, "Scary". `unsafe`: red, "Unsafe". The label is always shown; color is never the only signal.
- **Who decided** (SM section 4), next to the badge, in lists too. One reviewer: "Reviewed by `{modelId}`". Several: "Majority of `{n}` models: `{safe}` safe, `{scary}` scary, `{unsafe}` unsafe", where `{n}` counts the completed reviews, followed by each reviewer as "`{modelId}`: `{verdict}`" (or "`{modelId}`: failed") so that dissent is visible. The website shows the API's `verdict`, `votes` and `reviewers` as given and never recomputes the vote.
- **Summary** next to the badge. On the report page and the lookup result (not in feed or history lists), under a `safe` badge, add: "An AI reviewer read this commit and found nothing concerning. This is not a guarantee."
- **Partial review.** When `coverage.status` is `partial`, show "Partial review: some source files were not reviewed" next to the badge, in lists too.

On the lookup result and the report page, additionally:

- **Reasons**, in the API's order. Each shows its level (`scary` or `unsafe`, styled like the badges), a readable label for `category` (unknown values as "Other"), `title`, `explanation`, and its locations as links: text `{path}:{startLine}-{endLine}` (just `{path}` when the lines are `null`), target `url`.
- **Coverage note**: "`{filesReviewed}` files reviewed, `{filesSkipped}` skipped." The report page lists `skipped` grouped by reason ("binary", "third-party code", "generated", "too large", "over the review budget"), and says so when the list is shorter than `filesSkipped`.
- **Model reviews**, only when `reviews` has more than one entry: one block per model review in the API's order, headed by `{modelId}` (and `{model}` when different), with that model's own verdict badge, summary and reasons rendered like the report's (all untrusted, 8.3), or, for a failed review, "This model did not produce a verdict" and its `failure.message`. A heading explains that the verdict above is the majority vote of these reviews, with ties going to the more severe verdict (SM section 6.8).
- **Provenance**: "Reviewed by `{model}` (engine `{engineVersion}`) on `{completedAt}`." When `engineVersion` differs from `/info`, or `isLatest` is `false`, mark the report as outdated and link to a fresh lookup of its commit. A `model` that differs from `review.model` is not outdated: another configured model may have written the representative review, the default model may have changed, or a fallback model answered after a refusal (SM sections 6.8, 7.1).

On the request status page, a `failed` request shows `failure.message` and never a verdict badge. A request that is queued or running with more than one model lists its `models`. For `review_declined`, add: "The AI reviewer declined to review this repository. This is not a verdict."

### 8.5 Errors

| Situation | Presentation |
|---|---|
| `invalid_repository`, `invalid_ref` | Inline at the search form, showing `detail`. |
| `unsupported_host` | Inline, listing `supportedHosts` from `/info`. |
| `invalid_request` | Inline; map `errors` keys to form fields where possible. |
| `unknown_model` | See 5.3. |
| `rate_limited`, `bucket = read` | Non-blocking notice "Too many requests, retrying in N seconds"; retry automatically once after `retryAfterSeconds`. |
| `rate_limited`, `bucket = checks` | See 5.3. |
| `checks_unavailable` | See 5.3. |
| `unauthorized` | "This instance requires an API token and has no public website access." (misconfigured private instance, 2.1) |
| `not_found` | Not-found page for the report or request. |
| `5xx`, network failure | Generic failure with a retry button; show `traceId` when available. |

---

## 9. Website runtime configuration

The website is built once and configured at deploy time.

- On start it fetches `config.json` from its own origin (relative URL, `Cache-Control: no-cache`):

```json
{
  "apiBaseUrl": "/api/v1"
}
```

| Field | Type | Description |
|---|---|---|
| `apiBaseUrl` | `string` | Base URL of the API including `/api/v1`, without trailing slash. Relative (same origin, default `/api/v1`) or absolute (`https://api.example.org/api/v1`, requires CORS per 6.2). |

- The web container generates `config.json` and its proxy configuration from environment variables:

| Variable | Default | Description |
|---|---|---|
| `REPOVOUCH_API_BASE_URL` | `/api/v1` | Written to `config.json` as `apiBaseUrl`. |
| `REPOVOUCH_API_UPSTREAM` | none | If set (e.g. `http://api:8080`), the web server proxies `/api/`, `/healthz` and `/readyz` to this upstream, giving same-origin deployment. It MUST forward the client address in `X-Forwarded-For` so that per-IP limits work. |
| `REPOVOUCH_WEB_API_TOKEN` | none | Proxied token mode (2.1). If set, the proxy adds `Authorization: Bearer <value>` to forwarded `/api/` requests. Never exposed to the browser. Requires `REPOVOUCH_API_UPSTREAM`. |
| `REPOVOUCH_MCP_UPSTREAM` | none | Remote MCP (`mcp-api.md` section 10). If set (e.g. `http://mcp:8765`), the web server proxies `/mcp` to this upstream. It MUST forward the client's own `Authorization` header unchanged and MUST NOT add `REPOVOUCH_WEB_API_TOKEN` on `/mcp`; it forwards the client's `Host` (for the MCP's host check) and all MCP headers (`Accept`, `Mcp-Session-Id`, `Mcp-Protocol-Version`, `Last-Event-ID`), does not buffer responses (they may be server-sent event streams) and allows long reads (300 seconds). When unset, `/mcp` answers `404`. |

Everything else the website needs (instance name, hosts, limits, modes) comes from `GET /api/v1/info`, not from configuration.

---

## 10. Future

Not part of v1:

- Operator UI (token management, queue view); see `admin.md`.
- User accounts, sign-in, per-user history or private checks.
- Third-party CAPTCHA providers as additional `anonymousSubmission` modes.
- Server-sent events or WebSocket updates for check status.
- Badges (`/badge/{slug}.svg`), embeddable widgets and an RSS/Atom feed of recent checks.
- Repository aliases after renames, search across repositories, and filtering the feed by host or owner.
- Feedback on a reason ("this is wrong") and per-reason permalinks.
- Other git hosts are a server-side change; the website already reads hosts and file links from the API.
- A model history view per repository built on `GET /api/v1/model-reviews`.
