# RepoVouch interface documentation

RepoVouch answers one question: **"Is this source repository safe to use?"**

A person (through the website) or an AI agent (through an MCP server) asks about a repository, optionally pinned to a branch, tag or commit. RepoVouch has an LLM read the code of exactly that commit and look for intentionally malicious or dangerous behaviour. The answer is `safe`, `scary` because..., or `unsafe` because.... If that ref has not been reviewed, RepoVouch says so clearly and lets the caller request a check. It is open source and self-hostable: anyone can run their own server, website and MCP.

These documents are the contracts between the three components. Each component is built from them independently.

| Document | Read it if you build | Content |
|---|---|---|
| [`shared-model.md`](shared-model.md) | everything | Domain model and common HTTP rules: repository identity, refs, verdicts, reasons, the LLM review, reports, check requests, lookup results, errors, rate limits, pagination. **Single source of truth for all shared types.** |
| [`mcp-api.md`](mcp-api.md) | `repovouch-mcp`, `repovouch-api` | The core REST endpoints (canonical definitions) and the MCP tool catalog. |
| [`api-web.md`](api-web.md) | `repovouch-web`, `repovouch-api` | How the website uses the API: anonymous access, proof of work, report list, CORS, routes, presentation rules. |
| [`admin.md`](admin.md) | `repovouch-api` | Operator interface: token management, queue, CLI, configuration (including the LLM), health. API-only in v1. |

Reading order: this file, then `shared-model.md`, then the contract for your component.

---

## Architecture

```mermaid
flowchart LR
    subgraph user["User's machine"]
        agent["AI agent / MCP host"]
        mcp["repovouch-mcp<br/>(Go, stdio or streamable HTTP)"]
        browser["Browser"]
        agent <-->|"MCP tools"| mcp
    end

    agent2["AI agent / MCP host<br/>(remote MCP user)"]

    subgraph server["RepoVouch server (self-hosted)"]
        web["repovouch-web<br/>(Angular static site + reverse proxy)"]
        rmcp["repovouch-mcp (optional, hosted)<br/>streamable HTTP, passthrough auth"]
        subgraph apiproc["repovouch-api (.NET 10)"]
            rest["REST API<br/>/api/v1"]
            worker["Check worker<br/>(background service)"]
        end
        db[("Database")]
        rest <--> db
        worker <--> db
    end

    subgraph ext["External services"]
        host["Source host<br/>(github.com)"]
        llm["LLM providers<br/>(Anthropic API, OpenAI-compatible APIs)"]
    end

    mcp -->|"HTTPS + Bearer token"| rest
    agent2 -->|"HTTPS /mcp + own Bearer token"| web
    web -->|"/mcp, Authorization as-is"| rmcp
    rmcp -->|"same Bearer token"| rest
    browser -->|"HTTPS, static files"| web
    browser -->|"HTTPS, anonymous<br/>(via web proxy or CORS)"| rest
    worker -->|"resolve refs,<br/>download snapshot"| host
    worker -->|"code review request"| llm
```

Request flow for the central scenario (a ref that has not been checked yet):

```mermaid
sequenceDiagram
    participant C as Client (MCP or website)
    participant A as repovouch-api
    participant W as Worker
    participant H as Source host
    participant L as LLM

    C->>A: GET /api/v1/lookup (repository, ref)
    A-->>C: match = ref_unconfirmed, canRequestCheck = true
    C->>A: POST /api/v1/check-requests
    A-->>C: 202, request queued
    W->>H: resolve ref to commit SHA
    W->>H: download snapshot of that commit
    W->>L: review these files (one request)
    L-->>W: verdict, summary, reasons
    W->>W: validate the answer, store report
    C->>A: GET /api/v1/check-requests/{id} (poll)
    A-->>C: completed: verdict and summary
    C->>A: GET /api/v1/reports/{id}
    A-->>C: full report with reasons
```

---

## Component responsibilities

### `repovouch-api` (ASP.NET Core, .NET 10)

- Owns the database and all domain logic. It is the only component that normalizes repository and ref input, deduplicates requests and talks to the LLM.
- Serves the REST API under `/api/v1` to token callers (MCP, scripts) and anonymous callers (website).
- Runs the check worker as a background service in the same process: takes queued requests, resolves refs against the source host, downloads the commit snapshot, sends the source files to the LLM for review, validates the answer and stores the report.
- Enforces authentication, scopes, rate limits, quotas and queue capacity.
- Provides the operator interface: admin endpoints, CLI, configuration, health endpoints.
- Never executes code from the repositories it reviews.

### `repovouch-mcp` (Go)

- A thin, stateless MCP server that runs on the user's machine (stdio by default, streamable HTTP optionally).
- Configured with `REPOVOUCH_SERVER_URL` and `REPOVOUCH_API_TOKEN`.
- Optionally hosted by the operator as a remote MCP (`mcp-api.md` section 10): streamable HTTP in passthrough mode, where every MCP request carries the user's own token and the MCP forwards it to the API.
- Exposes five tools: `check_repository`, `request_check`, `get_check_status`, `get_report`, `list_models`.
- Translates tool calls to API calls and renders results for a language model, with explicit handling of the "unconfirmed ref" case and of untrusted review text.
- Holds no data, calls no LLM and makes no decisions about safety.

### `repovouch-web` (Angular)

- A static single-page application: search, lookup result, report detail, repository history, recent checks, check request submission and status, instance information.
- Calls the API anonymously (no token in the browser). Abuse protection is the API's job.
- Ships in a container whose web server also reverse-proxies `/api/` to the API, so that website and API share one origin, and optionally `/mcp` to a hosted `repovouch-mcp`.
- No operator UI in v1.

### Endpoint map

| Endpoint | Canonical definition | MCP | Website | Operator |
|---|---|---|---|---|
| `GET /api/v1/info` | `mcp-api.md` 6.1 | yes | yes | |
| `GET /api/v1/lookup` | `mcp-api.md` 6.2 | yes | yes | |
| `POST /api/v1/check-requests` | `mcp-api.md` 6.3 | yes | yes | yes (`force`) |
| `GET /api/v1/check-requests/{requestId}` | `mcp-api.md` 6.4 | yes | yes | |
| `GET /api/v1/reports/{reportId}` | `mcp-api.md` 6.5 | yes | yes | |
| `GET /api/v1/token` | `mcp-api.md` 6.6 | optional | | yes |
| `GET /api/v1/reports` | `api-web.md` 5.6 | | yes | |
| `POST /api/v1/challenges` | `api-web.md` 5.7 | | yes | |
| `POST /api/v1/admin/tokens` | `admin.md` 3.1 | | | yes |
| `GET /api/v1/admin/tokens` | `admin.md` 3.2 | | | yes |
| `GET /api/v1/admin/tokens/{tokenId}` | `admin.md` 3.3 | | | yes |
| `DELETE /api/v1/admin/tokens/{tokenId}` | `admin.md` 3.4 | | | yes |
| `GET /api/v1/admin/queue` | `admin.md` 3.5 | | | yes |
| `POST /api/v1/admin/check-requests/{requestId}/cancel` | `admin.md` 3.7 | | | yes |
| `GET /healthz`, `GET /readyz` | `admin.md` 6 | | | yes |

---

## Core ideas in brief

1. **Verdicts attach to commits.** A report describes one commit SHA. Branches and tags are pointers that the server observed at some time; an observation older than `refFreshnessSeconds` (24 hours by default) is no longer trusted.
2. **Three lookup outcomes.** `confirmed` (this exact commit has a report), `ref_unconfirmed` (the repository is known but this ref is not confirmed; related information is shown, clearly marked as being about other commits), `repository_unchecked` (nothing known). The last two always allow requesting a check of exactly that ref.
3. **Lookups are cheap and passive.** They read stored data only. Only the worker talks to the source host.
4. **Requests are deduplicated.** Asking for a ref that is already queued, running or current returns the existing request and costs no quota.
5. **Two kinds of callers.** Token callers (MCP, scripts) with per-token limits; anonymous callers (website) with per-IP limits and an optional proof-of-work gate. Tokens exist to prevent abuse; there are no accounts, subscriptions or billing.
6. **Everything is public.** Only public repositories are checked, and every report and request is readable by anyone who can reach the API.
7. **An LLM gives the verdict.** A check is an LLM code review of one commit, by the default model or by several configured models whose majority vote is the verdict (every model's own verdict stays visible). The question is whether the code does something intentionally malicious or dangerous: sending data out, remote access, running remote code, hidden payloads, destruction, crypto-mining, prompt injection. Ordinary bugs and outdated dependencies are not the question. The answer is `safe`, `scary` or `unsafe`, with a summary and reasons that point at files.
8. **Repository code is never executed, and never trusted.** The worker only downloads and reads. File content is sent to the LLM as clearly delimited data, the answer is forced into a JSON schema and validated, and the review text is treated as untrusted by the website and the MCP.

---

## Deployment sketch

A server operator runs three containers, plus optionally a fourth for the remote MCP. Without it, each user runs the MCP locally and points it at the server; with it, users can also connect their MCP client to `https://{host}/mcp` with their own token (`mcp-api.md` section 10). The repository's `docker-compose.yml` is the tested version of this sketch and includes the remote MCP.

```yaml
# docker-compose.yml (sketch, not a tested file)
services:
  db:
    image: postgres:17
    environment:
      POSTGRES_DB: repovouch
      POSTGRES_USER: repovouch
      POSTGRES_PASSWORD: change-me
    volumes:
      - db-data:/var/lib/postgresql/data

  api:
    image: repovouch/api:1
    depends_on:
      - db
    environment:
      REPOVOUCH_DB_CONNECTION: "Host=db;Database=repovouch;Username=repovouch;Password=change-me"
      REPOVOUCH_INSTANCE_NAME: "RepoVouch at example.org"
      REPOVOUCH_OPERATOR_CONTACT: "mailto:security@example.org"
      REPOVOUCH_WEB_BASE_URL: "https://repovouch.example.org"
      REPOVOUCH_TRUSTED_PROXIES: "172.16.0.0/12"      # the web container's proxy
      REPOVOUCH_GITHUB_TOKEN: "${GITHUB_TOKEN}"       # optional, raises host rate limits
      ANTHROPIC_API_KEY: "${ANTHROPIC_API_KEY}"       # needed to run checks; lookups work without it
      REPOVOUCH_LLM_MODEL: "claude-opus-5-5"          # default
      REPOVOUCH_ANONYMOUS_SUBMISSION: "proof_of_work" # open | proof_of_work | disabled (default proof_of_work)
    healthcheck:
      test: ["CMD", "curl", "-f", "http://localhost:8080/readyz"]
    # not published: reached only through the web container

  web:
    image: repovouch/web:1
    depends_on:
      - api
    environment:
      REPOVOUCH_API_UPSTREAM: "http://api:8080"       # proxies /api/ to the API: same origin, no CORS
      REPOVOUCH_MCP_UPSTREAM: "http://mcp:8765"       # optional: proxies /mcp to the remote MCP
    ports:
      - "8080:80"                                     # put TLS termination in front of this

  mcp:                                                # optional remote MCP (mcp-api.md section 10)
    image: repovouch/mcp:1
    environment:
      REPOVOUCH_TRANSPORT: "http"
      REPOVOUCH_HTTP_ADDR: "0.0.0.0:8765"
      REPOVOUCH_MCP_AUTH: "passthrough"               # each client sends its own token; no token here
      REPOVOUCH_SERVER_URL: "http://api:8080"
      REPOVOUCH_ALLOW_INSECURE_SERVER_URL: "true"     # plain HTTP on the private container network only
      REPOVOUCH_MCP_PUBLIC_URL: "https://repovouch.example.org/mcp"   # accepted Host header
    # not published: reached only through the web container

volumes:
  db-data:
```

Notes:

- The database is private to `repovouch-api`. PostgreSQL is the reference choice; no other component connects to it, so the schema is not part of any contract.
- The API and the worker are one process in v1 (`REPOVOUCH_WORKER_CONCURRENCY` controls parallelism). Rate-limit state is per process, so v1 assumes a single API instance.
- Public URL layout with the sketch above: `https://repovouch.example.org/` serves the website and `https://repovouch.example.org/api/v1/...` reaches the API through the web container's proxy. MCP users set `REPOVOUCH_SERVER_URL=https://repovouch.example.org`.
- First admin token: `docker compose exec api repovouch-api token create --name ops-admin --scope admin`, or set `REPOVOUCH_BOOTSTRAP_ADMIN_TOKEN` (`admin.md` sections 4 and 5).
- The worker needs outbound HTTPS to the source host (`github.com`, `api.github.com`, `codeload.github.com`) and to the LLM providers of the configured models (`api.anthropic.com` by default). LLM settings, the models file and cost notes are in `admin.md` sections 5.3 and 5.4.
- Remote MCP: the API sees its calls as token calls from the MCP container. Limits are per token, so the API's `REPOVOUCH_TRUSTED_PROXIES` needs no entry for the MCP. The web proxy never adds `REPOVOUCH_WEB_API_TOKEN` on `/mcp`.

On a user's machine:

```json
{
  "mcpServers": {
    "repovouch": {
      "command": "repovouch-mcp",
      "env": {
        "REPOVOUCH_SERVER_URL": "https://repovouch.example.org",
        "REPOVOUCH_API_TOKEN": "rvk_..."
      }
    }
  }
}
```

Or, against a server that hosts the remote MCP, with nothing installed locally:

```sh
claude mcp add --transport http repovouch https://repovouch.example.org/mcp --header "Authorization: Bearer rvk_..."
```

---

## Glossary

| Term | Meaning |
|---|---|
| **Anonymous caller** | A client that sends no `Authorization` header; in practice the website. Limited per IP address. |
| **Check** | An LLM review of one commit of one repository, by one or more models. A successful check produces a report. |
| **Check request** | A caller's ask to check a repository at a ref (`req_...`). Goes through `queued`, `running`, then `completed` or `failed`. |
| **Commit SHA** | The 40-character identifier of a commit. The only thing a verdict attaches to. |
| **Confirmed** | Lookup outcome: the requested ref maps to a commit that has a report. |
| **Coverage** | How many files the reviewer saw. `partial` when source files were left out because they were too large or over the input budget. |
| **Current report** | The latest report of a commit, produced by the server's current engine version. A current report that has a review by every requested model means a new check would do no new work. |
| **Disposition** | Result of submitting a check request: `created`, `joined` (an active request existed) or `already_current` (a current result existed). |
| **Engine version** | Version of the review procedure: prompt, file selection and output validation. Changes whenever results could change. |
| **Fresh / stale pointer** | A ref pointer observed within / longer ago than `refFreshnessSeconds`. Stale pointers are not trusted. |
| **Host** | The service where a repository lives, e.g. `github.com`. v1 supports only GitHub. |
| **Lookup** | The passive query "what is known about this repository at this ref?". Never starts a check. |
| **Majority vote** | How a report's verdict is formed from several model reviews; ties go to the more severe verdict (`shared-model.md` section 6.8). |
| **MCP** | Model Context Protocol; the way AI agents call tools. `repovouch-mcp` is an MCP server. |
| **Model** | A configured review model (`claude-opus-5-5`, an OpenAI-compatible model, ...) with an ID; exactly one is the default. |
| **Model review** | One model's review of one commit (`rev_...`): its own verdict, summary and reasons, or its failure. |
| **Operator** | Whoever runs a RepoVouch server instance; issues tokens and sets limits. |
| **Remote MCP** | `repovouch-mcp` hosted by the operator at `https://{host}/mcp`; each MCP client authenticates with its own token, which the MCP passes through to the API. |
| **Proof of work** | Optional gate for anonymous check requests: the browser must solve a small hashing puzzle. |
| **Reason** | One thing the reviewer wants the user to know: level (`scary` or `unsafe`), category, title, explanation and file locations. |
| **Ref** | A way to name a commit: default branch, branch, tag or commit SHA. |
| **Ref key** | Repository plus ref type plus name; identifies "the same ref" for deduplication. |
| **Ref pointer** | The server's record that a branch or tag pointed at a given commit at a given time. |
| **Report** | The immutable result of a successful check of one commit (`rpt_...`): the majority verdict, summary, reasons, coverage, and every model review that took part. |
| **Repository** | Identified by host, owner and name; written as the slug `host/owner/name`. |
| **Repository unchecked** | Lookup outcome: the server has no report for any commit of the repository (the "unknown repository" case). |
| **Reviewer** | An LLM that reads the code, reached through `IRepositoryReviewer` in `repovouch-api`: Claude by default, or any OpenAI-compatible model the operator configures. |
| **Token** | Operator-issued API credential (`rvk_...`) with scopes and rate limits. Tokens prevent abuse; they are not accounts. |
| **Token caller** | A client that authenticates with a token; in practice the MCP and scripts. |
| **Unconfirmed ref** | Lookup outcome `ref_unconfirmed`: the repository has reports, but not for the requested ref (never checked, never seen, or stale). |
| **Verdict** | `safe`, `scary` or `unsafe`, given by the reviewer. Attaches to one commit. A ref without a report has no verdict. |
| **Worker** | The background part of `repovouch-api` that processes check requests. |

---

## v1 scope

In scope: public GitHub repositories; lookup by default branch, branch, tag or full commit SHA; asynchronous checks, each an LLM code review by one or more configured models (Claude by default; Anthropic and OpenAI-compatible providers) with a majority verdict; token and anonymous access with rate limits; MCP with five tools, local or hosted; public website; operator endpoints and CLI.

Out of scope for v1 (each document has a "Future" section with details): further LLM provider types, other git hosts, OAuth for the hosted MCP, private repositories, user accounts, billing, operator UI, live ref resolution during lookup, push notifications, running code in a sandbox.
