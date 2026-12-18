# Operator interface: tokens, queue, configuration

Status: v1 contract. This document defines what a server operator uses to run a RepoVouch instance: the admin REST endpoints, the bootstrap CLI, the configuration variables (including the LLM reviewer) and the health endpoints. All of it is implemented by `repovouch-api`.

**API-only in v1.** There is no operator UI. `repovouch-web` and `repovouch-mcp` MUST NOT call anything under `/api/v1/admin`. Operators use `curl`, scripts or the CLI.

Shared types and HTTP conventions are defined in [`shared-model.md`](shared-model.md), referenced as "SM section N".

Contents:

1. Access to admin endpoints
2. Token model
3. Admin endpoints
4. Command-line interface
5. Configuration
6. Health endpoints
7. Future

---

## 1. Access to admin endpoints

- All admin endpoints live under `/api/v1/admin` and require a token with the `admin` scope: `Authorization: Bearer rvk_...`.
- Missing or invalid token: `401 unauthorized`. Valid token without `admin`: `403 forbidden`. Anonymous access never applies here, regardless of `anonymousRead`.
- Admin endpoints follow the common conventions: problem details (SM section 10.3), the `read` rate-limit bucket (SM section 10.4), cursor pagination (SM section 10.5), `Cache-Control: no-store`.
- Admin endpoints send no CORS headers (`api-web.md` section 6.2).
- An `admin` token can also do everything `read` and `request` allow.

Operators SHOULD keep admin tokens off the machines that run the MCP: the MCP only needs `read` and `request`.

---

## 2. Token model

### 2.1 `Token` object

Public metadata of an API token. It never contains the secret.

| Field | Type | Description |
|---|---|---|
| `id` | `string` | `tok_` ID (SM section 1.4). Used in admin URLs. Not a credential. |
| `name` | `string` | Operator-chosen label, 1 to 100 characters. Not required to be unique. |
| `prefix` | `string` | The first 12 characters of the secret (`rvk_` plus 8), to help identify a token in the field. |
| `scopes` | `string[]` | Subset of `read`, `request`, `admin` (SM section 10.2). |
| `limits` | `TokenLimits` | Rate limits of this token. |
| `note` | `string \| null` | Free text, at most 500 characters (who it was issued to, why). |
| `createdAt` | `timestamp` | Creation time. |
| `expiresAt` | `timestamp \| null` | After this time the token is rejected. `null`: never expires. |
| `revokedAt` | `timestamp \| null` | Set when revoked. A revoked token is rejected. |
| `lastUsedAt` | `timestamp \| null` | Last successful authentication, updated at most once per minute. `null`: never used. |

`TokenLimits`:

| Field | Type | Description |
|---|---|---|
| `readsPerMinute` | `integer` | Size of the token's `read` bucket (SM section 10.4). 1 to 100000. |
| `checksPerDay` | `integer` | Size of the token's `checks` bucket. 0 to 100000. `0` makes the token read-only in practice. |

```json
{
  "id": "tok_01JEX9R7A2M5KD8ZQ3VW6TNHB4",
  "name": "laptop-claude",
  "prefix": "rvk_3fJ8mQ2x",
  "scopes": ["read", "request"],
  "limits": { "readsPerMinute": 120, "checksPerDay": 50 },
  "note": null,
  "createdAt": "2026-12-01T08:00:00Z",
  "expiresAt": null,
  "revokedAt": null,
  "lastUsedAt": "2026-12-13T10:00:12Z"
}
```

### 2.2 Secrets

- A token secret is `rvk_` followed by 43 base64url characters encoding 32 bytes from a cryptographically secure random generator (SM section 1.4).
- The secret is returned exactly once, in the response that creates the token. It cannot be retrieved later.
- The API stores only a SHA-256 hash of the secret (plus the 12-character `prefix`) and compares hashes in constant time.
- Secrets MUST NOT appear in logs, error messages or problem details.
- A token is valid when it exists, `revokedAt` is `null` and `expiresAt` is `null` or in the future. Revocation and expiry take effect immediately.

### 2.3 Tokens and rate limits

Each token has its own `read` and `checks` buckets (SM section 10.4), sized by its `limits`. Limits are fixed at creation in v1; to change them, create a new token and revoke the old one. A token can inspect its own limits and usage with `GET /api/v1/token` (`mcp-api.md` section 6.6).

---

## 3. Admin endpoints

| # | Method and path | Purpose |
|---|---|---|
| 3.1 | `POST /api/v1/admin/tokens` | Create a token |
| 3.2 | `GET /api/v1/admin/tokens` | List tokens |
| 3.3 | `GET /api/v1/admin/tokens/{tokenId}` | Get one token |
| 3.4 | `DELETE /api/v1/admin/tokens/{tokenId}` | Revoke a token |
| 3.5 | `GET /api/v1/admin/queue` | View the check queue |
| 3.6 | `POST /api/v1/check-requests` with `force` | Force a re-check |
| 3.7 | `POST /api/v1/admin/check-requests/{requestId}/cancel` | Cancel a check request |

The examples use an admin token written as `rvk_ADMIN...` for brevity.

### 3.1 `POST /api/v1/admin/tokens`

Creates a token and returns its secret once.

Request body:

| Field | Type | Required | Description |
|---|---|---|---|
| `name` | `string` | yes | 1 to 100 characters. |
| `scopes` | `string[]` | no | Default `["read", "request"]`. Must be a non-empty subset of `read`, `request`, `admin`. |
| `limits` | `object` | no | May contain `readsPerMinute` and/or `checksPerDay`. Missing members take the server defaults (section 5). |
| `expiresAt` | `timestamp \| null` | no | Default `null`. Must be in the future. |
| `note` | `string \| null` | no | Default `null`. |

Response `201 Created` with `Location: /api/v1/admin/tokens/{id}`:

| Field | Type | Description |
|---|---|---|
| `token` | `Token` | The new token (2.1). |
| `secret` | `string` | The token secret. Shown only in this response. |

Errors: `400 invalid_request` (with `errors` per field).

```http
POST /api/v1/admin/tokens HTTP/1.1
Host: repovouch.example.org
Authorization: Bearer rvk_ADMIN...
Content-Type: application/json

{
  "name": "laptop-claude",
  "scopes": ["read", "request"],
  "limits": { "checksPerDay": 50 },
  "note": null
}
```

```http
HTTP/1.1 201 Created
Content-Type: application/json
Cache-Control: no-store
Location: /api/v1/admin/tokens/tok_01JEX9R7A2M5KD8ZQ3VW6TNHB4

{
  "token": {
    "id": "tok_01JEX9R7A2M5KD8ZQ3VW6TNHB4",
    "name": "laptop-claude",
    "prefix": "rvk_3fJ8mQ2x",
    "scopes": ["read", "request"],
    "limits": { "readsPerMinute": 120, "checksPerDay": 50 },
    "note": null,
    "createdAt": "2026-12-01T08:00:00Z",
    "expiresAt": null,
    "revokedAt": null,
    "lastUsedAt": null
  },
  "secret": "rvk_3fJ8mQ2xT7bN5cV1zL9kR4wY6pH0sD8aG2eU5iO3tXq"
}
```

Validation error example:

```http
HTTP/1.1 400 Bad Request
Content-Type: application/problem+json

{
  "type": "urn:repovouch:problem:invalid_request",
  "title": "Invalid request",
  "status": 400,
  "detail": "The request body is invalid.",
  "instance": "/api/v1/admin/tokens",
  "code": "invalid_request",
  "traceId": "5e2b7c9a0d1f4e63",
  "errors": {
    "name": ["The name field is required."],
    "scopes": ["Unknown scope 'write'."]
  }
}
```

### 3.2 `GET /api/v1/admin/tokens`

Lists tokens, newest first (`createdAt` descending, then `id` descending).

Query parameters:

| Parameter | Type | Default | Description |
|---|---|---|---|
| `includeRevoked` | `boolean` | `false` | Include revoked tokens. Expired tokens are always included. |
| `limit`, `cursor` | | | SM section 10.5. |

Response `200`: `Page<Token>`.

```http
GET /api/v1/admin/tokens?limit=50 HTTP/1.1
Host: repovouch.example.org
Authorization: Bearer rvk_ADMIN...
```

```http
HTTP/1.1 200 OK
Content-Type: application/json
Cache-Control: no-store

{
  "items": [
    {
      "id": "tok_01JEX9R7A2M5KD8ZQ3VW6TNHB4",
      "name": "laptop-claude",
      "prefix": "rvk_3fJ8mQ2x",
      "scopes": ["read", "request"],
      "limits": { "readsPerMinute": 120, "checksPerDay": 50 },
      "note": null,
      "createdAt": "2026-12-01T08:00:00Z",
      "expiresAt": null,
      "revokedAt": null,
      "lastUsedAt": "2026-12-13T10:00:12Z"
    },
    {
      "id": "tok_01JEWZ4N6B8H2QK5T9XD3VMR7C",
      "name": "bootstrap",
      "prefix": "rvk_Qm7ZpL0a",
      "scopes": ["admin"],
      "limits": { "readsPerMinute": 120, "checksPerDay": 50 },
      "note": "Created from REPOVOUCH_BOOTSTRAP_ADMIN_TOKEN",
      "createdAt": "2026-11-30T19:22:10Z",
      "expiresAt": null,
      "revokedAt": null,
      "lastUsedAt": "2026-12-13T09:58:44Z"
    }
  ],
  "nextCursor": null
}
```

### 3.3 `GET /api/v1/admin/tokens/{tokenId}`

Response `200`: `Token`. Errors: `404 not_found`.

```http
GET /api/v1/admin/tokens/tok_01JEX9R7A2M5KD8ZQ3VW6TNHB4 HTTP/1.1
Host: repovouch.example.org
Authorization: Bearer rvk_ADMIN...
```

The response body is the `Token` object shown in 2.1.

### 3.4 `DELETE /api/v1/admin/tokens/{tokenId}`

Revokes a token: sets `revokedAt` to now. The record is kept for auditing. Requests using the token fail with `401 unauthorized` from that moment.

Response `204 No Content`. Revoking an already revoked token is also `204` (idempotent; `revokedAt` keeps its first value).

Errors: `404 not_found`; `409 conflict` when `tokenId` is the token that authenticates this very request (protection against locking yourself out; use another admin token or the CLI).

```http
DELETE /api/v1/admin/tokens/tok_01JEX9R7A2M5KD8ZQ3VW6TNHB4 HTTP/1.1
Host: repovouch.example.org
Authorization: Bearer rvk_ADMIN...
```

```http
HTTP/1.1 204 No Content
```

### 3.5 `GET /api/v1/admin/queue`

Shows check requests with operator-only details.

Query parameters:

| Parameter | Type | Default | Description |
|---|---|---|---|
| `status` | comma-separated list of `queued`, `running`, `completed`, `failed` | `queued,running` | Which statuses to list. |
| `limit`, `cursor` | | | SM section 10.5. |

Order: `createdAt` ascending, then `id` ascending (oldest first, which is processing order for queued requests).

Response `200`: `QueueView`

| Field | Type | Description |
|---|---|---|
| `counts` | `object` | `queued` (`integer`) and `running` (`integer`): totals on the server right now, independent of the filter and page. |
| `items` | `AdminCheckRequest[]` | The page. |
| `nextCursor` | `string \| null` | SM section 10.5. |

`AdminCheckRequest`: all fields of `CheckRequest` (SM section 8.2), plus:

| Field | Type | Description |
|---|---|---|
| `requestedBy` | `Requester` | Who created the request. |
| `attempts` | `integer` | How many times the worker has started it (0 to 3). |
| `forced` | `boolean` | Whether it was submitted with `force` (3.6). |

`Requester`:

| Field | Type | Description |
|---|---|---|
| `kind` | `enum(token, anonymous)` | Caller kind (SM section 10.2). |
| `tokenId` | `string \| null` | Set when `kind = token`. |
| `tokenName` | `string \| null` | Set when `kind = token`. |

The API does not expose client IP addresses, even to admins. For anonymous rate limiting it SHOULD keep only salted hashes of addresses, for no longer than the limit window.

```http
GET /api/v1/admin/queue HTTP/1.1
Host: repovouch.example.org
Authorization: Bearer rvk_ADMIN...
```

```http
HTTP/1.1 200 OK
Content-Type: application/json
Cache-Control: no-store

{
  "counts": { "queued": 1, "running": 1 },
  "items": [
    {
      "id": "req_01JF2Z8K4QW3N7T5XH9RBCDVEM",
      "status": "running",
      "repository": {
        "id": "repo_01JEY4T3M8Q2ZK6W9V5XB7NDCH",
        "host": "github.com",
        "owner": "acme-labs",
        "name": "fast-json",
        "slug": "github.com/acme-labs/fast-json",
        "url": "https://github.com/acme-labs/fast-json",
        "defaultBranch": "main"
      },
      "ref": { "type": "commit", "name": "9b8e7d6c5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c" },
      "models": ["claude-opus-5-5"],
      "resolvedCommitSha": "9b8e7d6c5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c",
      "report": null,
      "failure": null,
      "queuePosition": null,
      "pollAfterSeconds": 3,
      "createdAt": "2026-12-13T10:00:12Z",
      "startedAt": "2026-12-13T10:00:40Z",
      "finishedAt": null,
      "requestedBy": {
        "kind": "token",
        "tokenId": "tok_01JEX9R7A2M5KD8ZQ3VW6TNHB4",
        "tokenName": "laptop-claude"
      },
      "attempts": 1,
      "forced": false
    },
    {
      "id": "req_01JF31P9E6W2M8ZT4KXB7QDH5N",
      "status": "queued",
      "repository": {
        "id": "repo_01JF30M6Z1R4D8VXA3K7TQ5WBN",
        "host": "github.com",
        "owner": "someone",
        "name": "brand-new-tool",
        "slug": "github.com/someone/brand-new-tool",
        "url": "https://github.com/someone/brand-new-tool",
        "defaultBranch": "main"
      },
      "ref": { "type": "branch", "name": "dev" },
      "models": ["claude-opus-5-5", "gpt-5"],
      "resolvedCommitSha": null,
      "report": null,
      "failure": null,
      "queuePosition": 1,
      "pollAfterSeconds": 5,
      "createdAt": "2026-12-13T10:07:00Z",
      "startedAt": null,
      "finishedAt": null,
      "requestedBy": { "kind": "anonymous", "tokenId": null, "tokenName": null },
      "attempts": 0,
      "forced": false
    }
  ],
  "nextCursor": null
}
```

### 3.6 Forced re-check

There is no separate endpoint. An admin token submits a normal check request (`mcp-api.md` section 6.3) with `"force": true`:

```http
POST /api/v1/check-requests HTTP/1.1
Host: repovouch.example.org
Authorization: Bearer rvk_ADMIN...
Content-Type: application/json

{
  "repository": "github.com/acme-labs/fast-json",
  "ref": "3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b",
  "refType": "commit",
  "force": true
}
```

Effect:

- The `already_current` rule of deduplication is skipped (SM section 8.5): a new request is created even though a current report exists. If a request for the same ref is already queued or running, that one is joined as usual and is not turned into a forced one.
- The worker skips reuse (SM sections 3.5 step 6, 6.7) and asks every requested model (`models`, or the default model) for a new review. The result is a new report for the same commit; the previous one stays retrievable with `isLatest = false`. Current reviews by other models still vote in the new report (SM section 6.8).
- The response is the normal `SubmitCheckResponse`, `202` with `disposition = created`. It costs one unit of check quota per requested model.
- `force` from a token without `admin` is `403 forbidden`. From an anonymous caller it is `401 unauthorized`.

Typical use: a second opinion on a surprising verdict. Two LLM reviews of the same commit can differ, and a report never expires on its own (SM section 7.2).

### 3.7 `POST /api/v1/admin/check-requests/{requestId}/cancel`

Cancels a queued or running check request.

Request: no body.

Response `200`: `AdminCheckRequest` with `status = failed` and `failure = { "code": "cancelled", "message": "Cancelled by an operator.", "retryable": true }`. For a running request the status changes immediately; the worker abandons the review (cancelling the LLM call) and discards any partial result.

Errors: `404 not_found`; `409 conflict` when the request is already `completed` or `failed`.

```http
POST /api/v1/admin/check-requests/req_01JF31P9E6W2M8ZT4KXB7QDH5N/cancel HTTP/1.1
Host: repovouch.example.org
Authorization: Bearer rvk_ADMIN...
Content-Length: 0
```

```http
HTTP/1.1 200 OK
Content-Type: application/json
Cache-Control: no-store

{
  "id": "req_01JF31P9E6W2M8ZT4KXB7QDH5N",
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
  "ref": { "type": "branch", "name": "dev" },
  "models": ["claude-opus-5-5", "gpt-5"],
  "resolvedCommitSha": null,
  "report": null,
  "failure": {
    "code": "cancelled",
    "message": "Cancelled by an operator.",
    "retryable": true
  },
  "queuePosition": null,
  "pollAfterSeconds": null,
  "createdAt": "2026-12-13T10:07:00Z",
  "startedAt": null,
  "finishedAt": "2026-12-13T10:08:10Z",
  "requestedBy": { "kind": "anonymous", "tokenId": null, "tokenName": null },
  "attempts": 0,
  "forced": false
}
```

```http
HTTP/1.1 409 Conflict
Content-Type: application/problem+json

{
  "type": "urn:repovouch:problem:conflict",
  "title": "Conflict",
  "status": 409,
  "detail": "Check request req_01JEY5B2XG8N4VQ7D3WKT6HZ9A is already completed and cannot be cancelled.",
  "instance": "/api/v1/admin/check-requests/req_01JEY5B2XG8N4VQ7D3WKT6HZ9A/cancel",
  "code": "conflict",
  "traceId": "9d4f1a6c2b7e4830",
  "errors": null
}
```

---

## 4. Command-line interface

The `repovouch-api` executable doubles as an operator CLI. Run with a `token` subcommand it does not start the web server; it connects to the database using the same configuration (section 5), performs the operation and exits. This is how the first admin token is created and how an operator recovers when no admin token is available.

| Command | Effect |
|---|---|
| `repovouch-api token create --name <name> [--scope <scope>]... [--reads-per-minute <n>] [--checks-per-day <n>] [--expires-at <timestamp>] [--note <text>]` | Same semantics and defaults as 3.1. `--scope` may be repeated. |
| `repovouch-api token list [--include-revoked]` | Same as 3.2, all pages. |
| `repovouch-api token revoke <tokenId>` | Same as 3.4, without the self-revocation check. |

Output contract:

- On success the command prints one JSON document to stdout and exits with code `0`. `token create` prints the 3.1 response body (`token` and `secret`); `token list` prints a JSON array of `Token`; `token revoke` prints the revoked `Token`.
- On failure it prints a one-line message to stderr and exits with code `1` (invalid arguments: code `2`).
- Nothing else is written to stdout, so the output can be piped into other tools.

Example with the reference deployment:

```
docker compose exec api repovouch-api token create --name ops-admin --scope admin
```

Alternative bootstrap without a shell: set `REPOVOUCH_BOOTSTRAP_ADMIN_TOKEN` (section 5).

---

## 5. Configuration

`repovouch-api` is configured through environment variables. Values that clients need are published by `GET /api/v1/info` (`mcp-api.md` section 6.1); the "Published as" column names the field.

### 5.1 Core

| Variable | Default | Description | Published as |
|---|---|---|---|
| `REPOVOUCH_DB_CONNECTION` | required | Database connection string. | |
| `REPOVOUCH_INSTANCE_NAME` | `RepoVouch` | Display name of the instance. | `name` |
| `REPOVOUCH_INSTANCE_DESCRIPTION` | unset | Free-text description. | `description` |
| `REPOVOUCH_OPERATOR_CONTACT` | unset | `mailto:` or `https:` URL. | `operatorContact` |
| `REPOVOUCH_WEB_BASE_URL` | unset | Public base URL of the website, no trailing slash. | `webBaseUrl` |
| `REPOVOUCH_CORS_ALLOWED_ORIGINS` | empty | Comma-separated origins, or `*` (`api-web.md` section 6.2). Empty: no CORS headers. | |
| `REPOVOUCH_TRUSTED_PROXIES` | empty | Comma-separated IP addresses or CIDR ranges of reverse proxies whose `X-Forwarded-For` header is trusted for determining the client IP. | |
| `REPOVOUCH_BOOTSTRAP_ADMIN_TOKEN` | unset | A token secret in the format of SM section 1.4. At startup, if no non-revoked token with the `admin` scope exists, the API registers this secret as a token named `bootstrap` with scope `admin`. Ignored otherwise. A malformed value prevents startup. |  |

### 5.2 Access and limits

| Variable | Default | Description | Published as |
|---|---|---|---|
| `REPOVOUCH_ANONYMOUS_READ` | `true` | Allow reads without a token (SM section 10.2). | `access.anonymousRead` |
| `REPOVOUCH_ANONYMOUS_SUBMISSION` | `proof_of_work` | `open`, `proof_of_work` or `disabled` (`api-web.md` section 3.1). Every new check is a paid LLM request, so anonymous submission needs a proof of work by default. | `access.anonymousSubmission` |
| `REPOVOUCH_POW_DIFFICULTY` | `18` | Leading zero bits required by proof-of-work challenges, 1 to 32. | |
| `REPOVOUCH_ANONYMOUS_READS_PER_MINUTE` | `60` | Anonymous `read` bucket per IP. | `limits.anonymousReadsPerMinute` |
| `REPOVOUCH_ANONYMOUS_CHECKS_PER_DAY` | `3` | Anonymous `checks` bucket per IP. | `limits.anonymousChecksPerDay` |
| `REPOVOUCH_ANONYMOUS_CHECKS_PER_DAY_GLOBAL` | `50` | Cap on new checks per day by all anonymous callers together. | |
| `REPOVOUCH_TOKEN_DEFAULT_READS_PER_MINUTE` | `120` | Default `readsPerMinute` for new tokens. | |
| `REPOVOUCH_TOKEN_DEFAULT_CHECKS_PER_DAY` | `50` | Default `checksPerDay` for new tokens. | |
| `REPOVOUCH_MAX_QUEUE_LENGTH` | `500` | Maximum number of `queued` requests before `503 queue_full`. | |
| `REPOVOUCH_MAX_PAGE_SIZE` | `100` | Upper bound of `limit` (SM section 10.5). | `limits.maxPageSize` |

### 5.3 Worker and review

| Variable | Default | Description | Published as |
|---|---|---|---|
| `REPOVOUCH_WORKER_CONCURRENCY` | `2` | Number of checks processed in parallel. `0` disables the worker; checks are then unavailable. | `review.available` |
| `REPOVOUCH_CHECK_TIMEOUT_SECONDS` | `900` | Time limit for one check attempt: download and LLM review together. Exceeding it fails the request with `timeout`. | |
| `REPOVOUCH_MAX_REPOSITORY_SIZE_MB` | `500` | Largest snapshot downloaded. | `limits.maxRepositorySizeMb` |
| `REPOVOUCH_REF_FRESHNESS_SECONDS` | `86400` | SM section 3.4. | `limits.refFreshnessSeconds` |
| `REPOVOUCH_GITHUB_TOKEN` | unset | GitHub token used by the worker for higher host rate limits. It should have no access to private repositories; regardless, the worker refuses repositories that are not public (SM section 2.2). | |
| `REPOVOUCH_LLM_MODELS_FILE` | unset | Path of the models file (5.4) that defines several named review models. When set, the three `REPOVOUCH_LLM_MODEL`/`_EFFORT` variables and `ANTHROPIC_API_KEY` below only matter if the file refers to them. When unset, those variables define one implicit model, as before. | `GET /api/v1/models` |
| `ANTHROPIC_API_KEY` | unset | Without a models file: API key of the implicit Anthropic model. Without it the API still starts and serves lookups and reports, but cannot run checks: `review.available` is `false`, `/readyz` says so (section 6) and new submissions get `503 checks_unavailable`. With a models file, a model can name it in `api_key_env`. Never logged or published. | `review.available` |
| `REPOVOUCH_LLM_MODEL` | `claude-opus-5-5` | Without a models file: the Anthropic model that reviews repositories. Its model ID (SM section 1.4) is derived from it: lowercased, every character other than `a-z 0-9 . _ -` replaced by `-`, cut to 64 characters (`claude-opus-5-5` stays `claude-opus-5-5`). Every model review records the model that actually answered, which can be a fallback model (SM sections 6.6, 7.6). Changing it changes the default model ID, so commits become re-checkable on request for the new model; the old reviews stay and keep voting (SM sections 6.8, 7.2). Ignored when a models file is set. | `review.model` |
| `REPOVOUCH_LLM_EFFORT` | `high` | Without a models file: reasoning effort of the model: `low`, `medium`, `high`, `xhigh` or `max`. Higher is more thorough, slower and more expensive. Ignored when a models file is set (use `effort` there). | |
| `REPOVOUCH_LLM_INPUT_BUDGET_TOKENS` | `750000` | Most source text sent to one model in one check, in estimated tokens (SM section 6.3). Larger repositories get a partial review. Keep it at least 200,000 below the model's context window; the default suits a 1M-token model. With a models file it is the default of `input_budget_tokens`. | |

`defaultHost` and `supportedHosts` are fixed to `github.com` in v1 and are not configurable.

**Cost.** Every model review is one LLM request of up to that model's input budget, billed to the operator's key for that model: roughly the budget times the model's input price for the largest repositories, usually far less. A check that names N models makes up to N such requests, so it costs N units of check quota (SM section 10.4); models that already reviewed the commit are reused, not asked again (SM section 6.7). Deduplication means a commit is reviewed once per model and engine version (plus forced re-checks). The `checks` limits and the anonymous submission mode (5.2) bound the daily spend; review them before opening an instance to the public. A check request occupies one queue entry however many models it names, and its models review in parallel, so one worker slot can make several LLM requests at the same time.

**Data.** A check sends the repository's source to the provider of every model that reviews it. Only public repositories are checked (SM section 2.2).

### 5.4 LLM models file

`REPOVOUCH_LLM_MODELS_FILE` names a JSON file (comments and trailing commas are allowed) with the review models of the instance (SM section 6.7). It is operator configuration: it is read once at startup and never comes from requests. There is no admin endpoint or UI for it.

```jsonc
{
  "models": [
    {
      "id": "claude-opus-5-5",
      "provider": "anthropic",
      "model": "claude-opus-5-5",
      "api_key_env": "ANTHROPIC_API_KEY",
      "effort": "high",
      "default": true
    },
    {
      "id": "gpt-5",
      "provider": "openai_compatible",
      "model": "gpt-5",
      "base_url": "https://api.openai.com/v1",
      "api_key_env": "OPENAI_API_KEY",
      "input_budget_tokens": 300000
    },
    {
      // A self-hosted server on the private network, without a key.
      "id": "local-llama",
      "provider": "openai_compatible",
      "model": "llama-4-70b",
      "base_url": "http://llm.internal:8000/v1",
      "input_budget_tokens": 100000
    }
  ]
}
```

| Property | Required | Description |
|---|---|---|
| `id` | yes | Model ID (SM section 1.4): `^[a-z0-9][a-z0-9._-]{0,63}$`, unique in the file. Callers pass it in `models`. Keep IDs stable: reuse of earlier reviews (SM section 6.7) is by ID. |
| `provider` | yes | `anthropic` or `openai_compatible`. |
| `model` | yes | The provider's model name, sent as the request's `model`. At most 200 characters. |
| `base_url` | `openai_compatible` only | Base URL of an OpenAI-compatible API, e.g. `https://api.openai.com/v1`; the reviewer posts to `{base_url}/chat/completions`. Absolute `https://` or `http://` URL without user name, password, query or fragment. Not allowed for `anthropic`. |
| `api_key_env` | `anthropic`: yes; `openai_compatible`: no | **Name** of the environment variable that holds the API key, e.g. `OPENAI_API_KEY`; never the key itself. The variable must be set and not empty. Without it an `openai_compatible` model is called without an `Authorization` header. |
| `effort` | no | `anthropic`: `low`, `medium`, `high` (default), `xhigh` or `max`, sent as `output_config.effort`. `openai_compatible`: `low`, `medium` or `high`, sent as `reasoning_effort`; omitted when not set. |
| `input_budget_tokens` | no | Input budget of this model (SM section 6.3), at least 1000. Default: `REPOVOUCH_LLM_INPUT_BUDGET_TOKENS`. |
| `default` | no | `true` for exactly one model: the one that reviews check requests that name no models, published as `review.model`. Default `false`. |

Startup fails with a one-line error naming the file, the model and the property when the file is missing or not valid JSON, has no models or more than 20, has an unknown property, a missing or invalid value, a duplicate `id`, a `base_url` that is not an allowed URL, an `api_key_env` whose variable is not set, or not exactly one `default`. Keys never appear in errors, logs or responses, and `GET /api/v1/models` (`mcp-api.md` section 6.7) publishes only `id`, `provider`, `model` and whether a model is the default, never `base_url` or `api_key_env`.

Security: `base_url` is trusted operator configuration (requests can only pick a configured model ID, never a URL), but the API sends repository source and the key to it, so point it only at providers you trust. Prefer `https://`; plain `http://` is meant for a server on a private network.

The default model decides `review.available` (`mcp-api.md` section 6.1) and `/readyz` `checks` (section 6). With a models file every model has its key at startup, so all of them can run.

**Anthropic reviewer** (`provider: anthropic`). Uses the Anthropic Messages API through the official .NET SDK:

- One streamed request per review (at most two per model and check, SM section 6.6), with no tools: the model can read what it is given and nothing else.
- `model` is the request's `model`, and `effort` its `output_config.effort` (always sent; the default model's own default is lower). Thinking stays at the model's default (adaptive); there are no sampling parameters and no prefill.
- The answer is constrained with structured outputs (`output_config.format` with the JSON schema of SM section 6.5).
- Refusals: the request sets `fallbacks: "default"` with the beta header `server-side-fallback-2026-07-01`, so a policy refusal on the configured model (for example by the cybersecurity classifier) is retried server-side on the model Anthropic recommends for that refusal category. The response names the model that answered; it is stored as the model review's `model`. Only text after the last fallback boundary of the response is used.
- `stop_reason` is checked before the content: `refusal` (the whole fallback chain declined) fails the model's review with `review_declined`. `max_tokens` is retried once with a larger output limit, then fails with `review_invalid`.
- Rate limits, overload, server and network errors are retried within the worker's normal attempts and end as `upstream_unavailable`. Any other rejection by the provider (invalid key, unknown model, invalid request) fails the model's review at once with `internal_error`; the details go to the log, never the key.

**OpenAI-compatible reviewer** (`provider: openai_compatible`). Works with any API that implements OpenAI's chat completions (OpenAI, and many hosted and self-hosted servers):

- One non-streamed `POST {base_url}/chat/completions` per review (at most two per model and check), with `Authorization: Bearer {key}` when `api_key_env` is set, no tools and no sampling parameters. The body has `model`, a `system` message with the review instructions, one `user` message with the files (SM section 6.4), `response_format` of type `json_schema` with the schema of SM section 6.5 (`strict: true`) and, when configured, `reasoning_effort`. No output limit is sent; the provider's default applies.
- The answer is `choices[0].message.content`. A `finish_reason` of `length` counts as cut off (retried once, then `review_invalid`); `content_filter` or a non-empty `message.refusal` fails the review with `review_declined`. One Markdown code fence around the JSON is tolerated. Anything else that is not a valid answer (no choices, missing content, a body that is not JSON, output that does not match the schema) is an invalid answer: retried once, then `review_invalid`. Malformed output never fails more than that model's review.
- The response's `model` field is stored as the model review's `model` (the configured name when the field is missing).
- HTTP 408, 429, 5xx, network errors and timeouts are `upstream_unavailable` and retried within the worker's attempts; any other HTTP error fails that model's review at once with `internal_error`. Only the status code is logged, never the response body, the key or the URL.

A fork that adds another provider implements `IRepositoryReviewer` and adds a `provider` value.

---

## 6. Health endpoints

Outside `/api/v1`, without authentication, rate limiting or CORS. Intended for container orchestration.

| Endpoint | `200` when | Otherwise |
|---|---|---|
| `GET /healthz` | The process is running. | no response |
| `GET /readyz` | The database is reachable and its schema is up to date. | `503` |

Both return `Content-Type: application/json`. `/healthz` returns `{ "status": "ok" }`.

`/readyz` also says whether checks can run:

```json
{ "status": "ok", "checks": "available" }
```

- `status`: `ok`, or `unavailable` with the `503`.
- `checks`: `available` when the default model's LLM key is configured and the worker is enabled (the same condition as `review.available` in `/info`), otherwise `unavailable`. It reflects configuration only; `/readyz` never calls an LLM provider.

Missing LLM configuration does not make the API unready: `/readyz` stays `200`, because lookups and reports still work.

---

## 7. Future

Not part of v1:

- Further LLM providers beyond `anthropic` and `openai_compatible` (SM section 6.6), and changing the models without a restart.
- LLM usage and cost per check, and a daily spend cap.
- Other git hosts (`supportedHosts`, SM section 2.2).
- Operator UI in `repovouch-web`.
- Updating a token in place (`PATCH`: limits, name, expiry) and rotating its secret.
- Per-token usage statistics and an audit log endpoint.
- Request priorities, re-queueing a failed request, and bulk cancel.
- Blocklists and allowlists for repositories or owners.
- Deleting reports or repositories (takedown handling).
- Multi-node deployments with shared rate-limit state.
