# repovouch-api

The REST API and background check worker of [RepoVouch](../docs/interfaces/README.md): it tells people and AI agents
whether a source repository is safe to use, pinned to an exact commit. Lookups answer from stored results only; when
a ref has not been confirmed, callers request a check, which is queued and run asynchronously by the worker: one LLM
code review (Claude by default) of exactly that commit, answering `safe`, `scary` or `unsafe` with reasons.

- ASP.NET Core on .NET 10, EF Core with PostgreSQL (SQLite for local development and tests).
- One process: REST API under `/api/v1` plus a hosted worker service that drains the queue.
- Nothing is executed. The worker downloads the commit tarball from GitHub, extracts it defensively, reads the text
  files and sends them to the LLM. It never executes, builds, installs or imports anything from the repository.
- Public domain (Unlicense), no attribution required. Anyone can fork and self-host; API tokens exist only to prevent abuse.

The interface contracts live in [`docs/interfaces`](../docs/interfaces): `shared-model.md` (domain model, HTTP rules),
`mcp-api.md` (core endpoints), `api-web.md` (website endpoints, CORS, proof of work), `admin.md` (operator interface).

## Layout

```
repovouch-api/
├── RepoVouch.slnx
├── src/
│   ├── RepoVouch.Core/             domain model, normalization, review (file selection, prompt, output validation, `IRepositoryReviewer`)
│   ├── RepoVouch.Infrastructure/   EF Core (entities, migrations), services, GitHub client, tar extraction, Claude reviewer, worker
│   └── RepoVouch.Api/              HTTP pipeline, endpoints, CLI (`repovouch-api token ...`), Program.cs
├── tests/
│   ├── RepoVouch.Core.Tests/       normalization, file selection, prompt, output validation, Claude reviewer (fake HTTP), extractor, rate limiter, PoW
│   └── RepoVouch.Api.Tests/        WebApplicationFactory + SQLite integration tests; GitHub and the LLM are faked
├── Dockerfile
└── .env.example
```

## Run locally

Requirements: .NET SDK 10. For PostgreSQL, any PostgreSQL 14+ (or `docker run -e POSTGRES_PASSWORD=change-me -e POSTGRES_USER=repovouch -e POSTGRES_DB=repovouch -p 5432:5432 postgres:17`).

```sh
# PostgreSQL (reference)
export REPOVOUCH_DB_CONNECTION="Host=localhost;Database=repovouch;Username=repovouch;Password=change-me"
# ...or SQLite, zero setup (dev/test only)
export REPOVOUCH_DB_CONNECTION="Data Source=repovouch-dev.db"

export GITHUB_TOKEN=ghp_...        # optional, raises GitHub API rate limits (60/h unauthenticated)
export ANTHROPIC_API_KEY=sk-ant-... # needed to run checks (each one is a paid LLM request); lookups work without it
export REPOVOUCH_ANONYMOUS_SUBMISSION=open   # local only: skip proof of work for curl
dotnet run --project src/RepoVouch.Api --urls http://localhost:8080
```

PowerShell: `$env:REPOVOUCH_DB_CONNECTION = "Data Source=repovouch-dev.db"`.

On start the API applies EF Core migrations (PostgreSQL) or creates the schema (SQLite), registers the bootstrap
admin token if configured, and starts the worker. Try it:

```sh
curl -s localhost:8080/api/v1/info
curl -s -X POST localhost:8080/api/v1/check-requests -H 'Content-Type: application/json' \
     -d '{"repository":"https://github.com/octocat/Hello-World"}'
curl -s "localhost:8080/api/v1/lookup?repository=octocat/Hello-World"
```

Tests (no network access needed; GitHub and the LLM are faked, no real checks run):

```sh
dotnet build
dotnet test
```

## Run with Docker

The root [`docker-compose.yml`](../docker-compose.yml) runs PostgreSQL, this API and the website. From the repository root:

```sh
cp repovouch-api/.env.example .env      # edit POSTGRES_PASSWORD, REPOVOUCH_WEB_BASE_URL, ANTHROPIC_API_KEY, GITHUB_TOKEN
docker compose up -d --build
docker compose exec api repovouch-api token create --name ops-admin --scope admin
```

The website is published on `http://localhost:8080`; its nginx proxies `/api/`, `/healthz` and `/readyz` to the API,
so the public API base is `http://localhost:8080/api/v1`. The API container is not published.

Client IP addresses: the web proxy forwards the real client address in `X-Forwarded-For`. The API only honours that
header from `REPOVOUCH_TRUSTED_PROXIES`, which compose sets to the fixed subnet of the `frontend` network
(`REPOVOUCH_FRONTEND_SUBNET`, default `172.30.240.0/24`). Change that variable if it collides with a local network.
Without it, every anonymous visitor would share the web container's rate-limit bucket.

The image alone: `docker build -t repovouch/api:1 .` then `docker run -p 8080:8080 -e REPOVOUCH_DB_CONNECTION=... repovouch/api:1`.

## First token

Tokens are `rvk_` + 43 base64url characters; only a SHA-256 hash is stored, and the secret is shown once.

- CLI (works without any admin token; uses the same configuration as the server):
  ```sh
  repovouch-api token create --name ops-admin --scope admin          # in Docker: docker compose exec api repovouch-api ...
  dotnet run --project src/RepoVouch.Api -- token create --name ops-admin --scope admin   # from source
  ```
- Or set `REPOVOUCH_BOOTSTRAP_ADMIN_TOKEN=rvk_...` (43 base64url chars after the prefix). At startup, if no
  non-revoked admin token exists, it is registered as token `bootstrap`. Generate one with
  `openssl rand -base64 32 | tr '+/' '-_' | tr -d '=' | sed 's/^/rvk_/'`.

Then issue tokens for MCP users (scopes `read` and `request`, the default):

```sh
curl -s -X POST localhost:8080/api/v1/admin/tokens -H "Authorization: Bearer $ADMIN" \
     -H 'Content-Type: application/json' -d '{"name":"laptop-claude","limits":{"checksPerDay":50}}'
```

## Operate

| Task | How |
|---|---|
| Tokens | `POST/GET /api/v1/admin/tokens`, `GET/DELETE /api/v1/admin/tokens/{id}`; CLI `token create\|list [--include-revoked]\|revoke <id>` (one JSON document on stdout; exit 1 on failure, 2 on bad arguments) |
| Queue | `GET /api/v1/admin/queue?status=queued,running` (counts, requester, attempts, forced) |
| Cancel | `POST /api/v1/admin/check-requests/{id}/cancel` (running checks are abandoned at the next checkpoint) |
| Force re-check | `POST /api/v1/check-requests` with `"force": true` and an admin token |
| Health | `GET /healthz` (process up), `GET /readyz` (database reachable and migrated; 503 otherwise; `checks` says whether new checks can run) |
| Logs | stdout; EF Core and ASP.NET Core are at Warning (`appsettings.json`, override with `Logging__LogLevel__...`) |
| Upgrades | migrations are applied automatically at startup; back up the database first |

The worker retries transient failures (GitHub or the LLM provider unreachable, overloaded or rate limited; unexpected
errors) up to 3 attempts in total with a growing delay, then fails the request (`upstream_unavailable` /
`internal_error`). A request the LLM provider rejects (bad key, unknown model) fails at once with `internal_error`; the
details are in the log, never the key. Requests left
`running` by a crashed process are re-queued at startup. Rate-limit counters, proof-of-work replay protection and
the per-process challenge key are in memory: v1 assumes a single API instance, and they reset on restart.

## Configuration

All settings are environment variables (admin.md section 5); see [`.env.example`](.env.example) for the full list
with defaults. Invalid values stop the server at startup.

| Variable | Default | Notes |
|---|---|---|
| `REPOVOUCH_DB_CONNECTION` | required | Npgsql connection string, or `Data Source=file.db` for SQLite |
| `REPOVOUCH_INSTANCE_NAME`, `REPOVOUCH_INSTANCE_DESCRIPTION`, `REPOVOUCH_OPERATOR_CONTACT`, `REPOVOUCH_WEB_BASE_URL` | `RepoVouch`, unset | published by `/api/v1/info` |
| `REPOVOUCH_CORS_ALLOWED_ORIGINS` | empty | only for a website on another origin; `*` or a list |
| `REPOVOUCH_TRUSTED_PROXIES` | empty | IPs/CIDRs whose `X-Forwarded-For` is trusted |
| `REPOVOUCH_BOOTSTRAP_ADMIN_TOKEN` | unset | see "First token" |
| `REPOVOUCH_ANONYMOUS_READ` | `true` | `false`: every endpoint except `/info` needs a token |
| `REPOVOUCH_ANONYMOUS_SUBMISSION` | `proof_of_work` | `open`, `proof_of_work`, `disabled` |
| `REPOVOUCH_POW_DIFFICULTY` | `18` | leading zero bits, 1 to 32 |
| `REPOVOUCH_ANONYMOUS_READS_PER_MINUTE` / `_CHECKS_PER_DAY` / `_CHECKS_PER_DAY_GLOBAL` | `60` / `3` / `50` | per IP (IPv6 per /64) / global |
| `REPOVOUCH_TOKEN_DEFAULT_READS_PER_MINUTE` / `_CHECKS_PER_DAY` | `120` / `50` | defaults for new tokens |
| `REPOVOUCH_MAX_QUEUE_LENGTH`, `REPOVOUCH_MAX_PAGE_SIZE` | `500`, `100` | |
| `REPOVOUCH_WORKER_CONCURRENCY` | `2` | `0` disables the worker |
| `REPOVOUCH_CHECK_TIMEOUT_SECONDS` | `900` | per attempt: download and LLM review |
| `REPOVOUCH_MAX_REPOSITORY_SIZE_MB` | `500` | |
| `REPOVOUCH_REF_FRESHNESS_SECONDS` | `86400` | |
| `REPOVOUCH_GITHUB_TOKEN` (or `GITHUB_TOKEN`) | unset | for the worker; should have no private-repo access |
| `REPOVOUCH_LLM_MODELS_FILE` | unset | JSON file with several review models (below); when unset, the next four variables define one implicit model |
| `ANTHROPIC_API_KEY` | unset | key of the implicit model; without it `review.available` is `false` and new checks get `503 checks_unavailable`; never logged |
| `REPOVOUCH_LLM_MODEL` | `claude-opus-5-5` | the implicit model, published as `review.model`; its model ID is derived from it (lowercase, other characters become `-`) |
| `REPOVOUCH_LLM_EFFORT` | `high` | `low`, `medium`, `high`, `xhigh`, `max` (implicit model only) |
| `REPOVOUCH_LLM_INPUT_BUDGET_TOKENS` | `750000` | larger repositories get a partial review; default budget of every model |

### Review models

Without `REPOVOUCH_LLM_MODELS_FILE` nothing changes: one Anthropic model from the variables above, which is the default.
With it, the file (JSON; comments and trailing commas allowed) defines the models; full reference in admin.md section 5.4:

```jsonc
{
  "models": [
    { "id": "claude-opus-5-5", "provider": "anthropic", "model": "claude-opus-5-5", "api_key_env": "ANTHROPIC_API_KEY", "default": true },
    { "id": "gpt-5", "provider": "openai_compatible", "model": "gpt-5", "base_url": "https://api.openai.com/v1", "api_key_env": "OPENAI_API_KEY" },
    { "id": "local-llama", "provider": "openai_compatible", "model": "llama-4-70b", "base_url": "http://llm.internal:8000/v1", "input_budget_tokens": 100000 }
  ]
}
```

- `api_key_env` is the **name** of the variable with the key (required for `anthropic`, optional for `openai_compatible`).
  Optional per model: `effort` (Anthropic `low`..`max`; OpenAI-compatible `low`/`medium`/`high`, sent as `reasoning_effort`)
  and `input_budget_tokens`. Exactly one model has `"default": true`.
- Startup fails with a clear message on: unreadable or invalid JSON, unknown properties, bad or duplicate IDs, a missing
  key variable, a `base_url` that is not an absolute `http(s)` URL or contains credentials, a query or a fragment, or not
  exactly one default.
- `GET /api/v1/models` lists `id`, `provider`, `model` and `isDefault` only. Keys and base URLs never appear in
  responses, logs or the database; the OpenAI-compatible client does not follow redirects.
- A check request may name `models`; without, only the default model reviews. Each model is one paid LLM request and
  one unit of check quota (minus models that already have a current review of the commit, which are reused). The
  report's verdict is the majority vote, ties going to the more severe verdict (shared-model.md 6.8), and every model's
  own result is kept as a model review (`GET /api/v1/model-reviews`).
- Docker compose: mount the file into the `api` container (see `docker-compose.yml`) and put the key variables in `.env`.

Extensions not in admin.md: `REPOVOUCH_DB_PROVIDER` (`postgres`/`sqlite`, normally auto-detected),
`REPOVOUCH_GITHUB_API_URL`, `REPOVOUCH_WORKER_POLL_INTERVAL_MS`.

## Review

Engine version `1.0.0` (prompt, file selection and output validation; bumping it makes every report re-checkable).
A check is an LLM review of one commit by each requested model (shared-model.md sections 6, 6.7, 6.8). The snapshot is
downloaded once; each model gets its own file selection (by its budget) and runs steps 2 to 5 independently and in
parallel. Models that already have a current review of the commit are not asked again, and on a worker retry only the
models without a result run. The completed reviews vote; failed ones are listed but do not vote. With no completed
requested model the check fails with the first requested model's failure.

1. **File selection.** Every file is classified in this order: `binary` (not UTF-8, or a NUL byte), `vendored`
   (`node_modules/`, `vendor/`, `third_party/`, ...), `generated` (`dist/`, `out/`, `target/`, minified files, source
   maps, lockfiles), `too_large` (text over 256 KB). The rest is sent, tests included.
2. **Budget.** Size in tokens is estimated as bytes / 3. If everything does not fit in the model's input budget,
   manifests and install/build scripts go first, then CI, automation and agent files (`.github/`, `.vscode/`,
   `.claude/`, `AGENTS.md`, `README*`, ...), then the rest, shallowest and smallest first; the remainder is skipped
   as `budget`. `too_large` or `budget` makes coverage `partial`.
3. **Request (`anthropic`).** One streamed Messages API request through the official `Anthropic` NuGet SDK
   (`ClaudeRepositoryReviewer`): `model` and `output_config.effort` from the model's configuration,
   `output_config.format` = the JSON schema of shared-model.md 6.5 (structured outputs), no tools, no thinking settings
   (adaptive by default), no sampling parameters, no prefill. `max_tokens` is 64,000, 128,000 on the retry.
   `fallbacks: "default"` with beta `server-side-fallback-2026-07-01` retries a policy refusal (for example the cyber
   classifier) server-side on another model; the model review records the model that actually answered.
   **Request (`openai_compatible`).** One non-streamed `POST {base_url}/chat/completions` (`OpenAiCompatibleReviewer`):
   system and user message, `response_format` `json_schema` (strict) with the same schema, `reasoning_effort` when
   configured, `Authorization: Bearer` only when a key is configured, no tools, no sampling parameters, no output limit.
   `finish_reason` `length` counts as cut off, `content_filter` or a `refusal` as declined; one Markdown code fence around
   the JSON is tolerated. A malformed response (not JSON, no choices, no string content) is an invalid answer: retried
   once, then that model's review fails with `review_invalid`. HTTP 408/429/5xx and network errors are
   `upstream_unavailable`; other HTTP errors `internal_error`. Only status codes are logged.
4. **Prompt.** A fixed system prompt (`ReviewPrompt`) defines the question, `safe` / `scary` / `unsafe`, the categories
   and what is out of scope (bugs, vulnerable dependencies, leaked secrets). The user message holds the full file list
   with skip reasons, then every file between `<file_TOKEN path=...>` tags; `TOKEN` is random per request, so file
   content cannot close a file early. Instruction-like content is to be reported as `prompt_injection`.
5. **Outcome.** `stop_reason` is checked first: `refusal` (after fallbacks) fails the check with `review_declined`;
   `max_tokens` is retried once. The answer is validated (schema, verdict = highest reason level, every location an
   exact path of the commit; unknown paths are dropped) and retried once with the problem; a second unusable answer is
   `review_invalid`. Then it is tidied: lines outside the file become `null`, control characters are removed, text is
   cut to 600 / 120 / 1000 characters, at most 20 reasons and 10 locations, `unsafe` first, and file URLs are added.
   HTTP 429, 5xx and network errors are `upstream_unavailable` (retried by the worker); any other rejection is
   `internal_error` without retry.

Snapshot safety: the tarball download and the extracted size are both limited to `maxRepositorySizeMb`; only regular
files and directories are written (symlinks, hard links and devices are skipped); absolute paths, `..`, drive/stream
syntax and control characters are rejected; files are created with `CreateNew` and no archive mode bits are applied.
The worker runs as an unprivileged user in the container. Only public repositories are checked, so only public code is
sent to the LLM provider.

### Another LLM provider (forks)

Implement `RepoVouch.Core.Review.IRepositoryReviewer` (`IsConfigured`, `ReviewAsync`: build the prompt with
`ReviewPrompt`, return the raw JSON answer and the answering model, or `Declined` / `CutOff`), add a `provider` value to
`LlmModelsFile`, and create it in `DependencyInjection.CreateReviewers`. Validation and retries stay in
`ReviewRunner`. Bump `ReviewPrompt.EngineVersion` when a change can alter results.

## License

Public domain (Unlicense), see [LICENSE](LICENSE). No attribution required.
