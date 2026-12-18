# RepoVouch shared domain model

Status: v1 contract. This document is the single source of truth for every type, enum, ID format and rule that is used by more than one component. `mcp-api.md`, `api-web.md` and `admin.md` reference the sections here and MUST NOT redefine them.

The key words MUST, MUST NOT, SHOULD, SHOULD NOT and MAY are used as defined in RFC 2119.

Contents:

1. Conventions
2. Repository identity and normalization
3. Refs, ref pointers and resolution
4. Verdict
5. Reasons
6. The review (and the vote of several models)
7. Reports
8. Check requests
9. Lookup result
10. HTTP conventions (auth, errors, rate limits, pagination)
11. Known limitations and future work

---

## 1. Conventions

### 1.1 JSON

- All bodies are UTF-8 JSON. Property names are `camelCase`.
- Every documented field is always present in responses. A field without a value is `null`; it is never omitted. Arrays without elements are `[]`, never `null`.
- Clients MUST ignore unknown response fields. The API MUST ignore unknown request fields.
- Enum values are lowercase `snake_case` strings.
- **Closed enums** will not gain values within `/api/v1`: `verdict`, `level`, `status` (of check requests and of model reviews), `match`, `ref.type`, `disposition`, `coverage.status`.
- **Open enums** may gain values within `/api/v1`. Clients MUST tolerate unknown values and fall back to a generic rendering: `category`, lookup `reason`, skip `reason`, `failure.code`, problem `code`, host `kind`, token `scopes`, model `provider`.

### 1.2 Type notation

| Notation | Meaning |
|---|---|
| `string`, `integer`, `boolean` | JSON primitives. Integers fit in a signed 64-bit value. |
| `timestamp` | String, see 1.3. |
| `T \| null` | Nullable. A type without `\| null` is never null. |
| `T[]` | Array of `T`. |
| `enum(a, b)` | String with exactly the listed values. |
| `map<string,string>` | JSON object whose values are all strings. |

### 1.3 Timestamps and durations

- Timestamps are ISO 8601 / RFC 3339 in UTC with the `Z` suffix and second precision: `2026-12-12T09:14:41Z`.
- The API MUST emit exactly this form (no offset other than `Z`, no fractional seconds). Clients MUST also accept fractional seconds when parsing.
- Durations are integers. The unit is part of the field name (`...Seconds`, `...Ms`).

### 1.4 Identifiers

All server-generated IDs are a type prefix, an underscore and a ULID (26 characters, Crockford base32, uppercase). IDs are opaque, case-sensitive and stable.

| Entity | Prefix | Example |
|---|---|---|
| Repository | `repo_` | `repo_01JEY4T3M8Q2ZK6W9V5XB7NDCH` |
| Check request | `req_` | `req_01JEY5B2XG8N4VQ7D3WKT6HZ9A` |
| Report | `rpt_` | `rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD` |
| Model review | `rev_` | `rev_01JEY5C9P4H7RWA2T6M3ZKX8QD` |
| API token (public ID) | `tok_` | `tok_01JEX9R7A2M5KD8ZQ3VW6TNHB4` |

Validation regex: `^(repo|req|rpt|rev|tok)_[0-9A-HJKMNP-TV-Z]{26}$`.

Other formats:

| Value | Format |
|---|---|
| Commit SHA | 40 lowercase hex characters, `^[0-9a-f]{40}$`. The API lowercases input. Abbreviated SHAs are not supported in v1. |
| API token secret | `rvk_` followed by 43 base64url characters (32 random bytes), `^rvk_[A-Za-z0-9_-]{43}$`. See `admin.md`. |
| Engine version | Semantic version string, e.g. `1.0.0`. See 7.1. |
| Model ID | ID of a configured review model (6.7), chosen by the operator: `^[a-z0-9][a-z0-9._-]{0,63}$`, e.g. `claude-opus-5-5`. Not the provider's model name, which is a separate field. |

### 1.5 Server parameters

These named values are operator-configurable (see `admin.md` section 5) and are published by `GET /api/v1/info`. The rest of the documentation refers to them by name.

| Name | Default | Meaning |
|---|---|---|
| `refFreshnessSeconds` | `86400` (24 h) | How long an observed branch or tag pointer is trusted. See 3.4. |
| `maxRepositorySizeMb` | `500` | Largest source snapshot the worker will review. |
| `maxPageSize` | `100` | Upper bound for `limit` in paginated lists. |

---

## 2. Repository identity and normalization

### 2.1 Identity

A repository is identified by the triple **host / owner / name**.

- `host`: DNS name of the hosting service, always lowercase, e.g. `github.com`.
- `owner`: account, organization or group path on that host. On hosts with nested groups (GitLab) the owner may contain `/`.
- `name`: repository name, the last path segment.
- `slug`: `{host}/{owner}/{name}`. This is the canonical textual identity used in query strings, request bodies and MCP tool inputs.

Because `owner` may contain `/` on some hosts, repository identity is **never placed in a URL path** of the API. It is always passed as a single `repository` string (query parameter or JSON field). Server-side records are addressed by ID.

Comparison is **case-insensitive** on all three parts for every v1 host. The API stores and returns the casing reported by the host once the repository has been resolved by the worker. Before that, it returns the casing supplied by the first caller. Clients MUST compare slugs case-insensitively.

### 2.2 Supported hosts

```jsonc
// SupportedHost
{
  "host": "github.com",      // string, lowercase
  "kind": "github",          // open enum: "github" in v1; "gitlab", "gitea" reserved
  "displayName": "GitHub"    // string
}
```

v1 supports exactly one host: `github.com` with kind `github`. The list of supported hosts and the default host are published by `GET /api/v1/info`. Extensibility:

- `kind` selects the host adapter (API dialect, validation rules, URL shapes). `gitlab` (gitlab.com and self-hosted GitLab) and `gitea` (Codeberg, Forgejo, Gitea) are reserved for later versions.
- Adding a host is a server-side change only. Clients MUST NOT hardcode `github.com`; they read `supportedHosts` and `defaultHost` from `/info`.

Only **publicly readable** repositories are checked. If the server's host credential can read a private repository, the worker MUST treat that repository as not found (see 8.4). All data served by RepoVouch is therefore public by design, and only public code is ever sent to the LLM provider.

### 2.3 Normalization of repository input

Clients send the user's raw input as the `repository` string. The API is the only component that normalizes. The MCP and the web MUST NOT implement their own parsing beyond trimming whitespace.

Accepted input forms (all equivalent):

```
github.com/acme-labs/fast-json
https://github.com/acme-labs/fast-json
https://github.com/acme-labs/fast-json.git
http://www.github.com/acme-labs/fast-json/
git@github.com:acme-labs/fast-json.git
ssh://git@github.com/acme-labs/fast-json.git
acme-labs/fast-json                      (shorthand, uses defaultHost)
```

Algorithm (input string `S`):

1. Trim whitespace. Reject if empty or longer than 512 characters (`invalid_repository`).
2. If `S` matches the scp-like form `git@{host}:{path}`, rewrite it to `{host}/{path}`.
3. Remove a leading scheme: `https://`, `http://`, `git://`, `ssh://`. Remove a leading `git@` user part. Remove a leading `www.`.
4. Remove everything from the first `?` or `#`. Remove trailing `/` characters. Remove one trailing `.git`.
5. Split on `/` into segments. Reject empty segments.
6. Determine the host:
   - Exactly 2 segments: shorthand `owner/name`; `host` is `defaultHost`. If the first segment equals a supported host name, reject (`invalid_repository`; the input was `host/owner` without a name).
   - 3 or more segments: the first segment is `host` (lowercased); the rest is the path.
   - 1 segment: reject (`invalid_repository`).
7. If `host` is not in `supportedHosts`, fail with `unsupported_host` (HTTP 422).
8. Apply the rules of the host kind. For kind `github`:
   - The path MUST be exactly 2 segments: `owner`, `name`. Additional segments (for example `/tree/main`, `/commit/<sha>`, `/blob/...`) are rejected with `invalid_repository` and a `detail` telling the caller to pass the branch, tag or commit in `ref`. A ref embedded in a URL is never silently ignored.
   - `owner` matches `^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?$`.
   - `name` matches `^[A-Za-z0-9._-]{1,100}$` and is not `.` or `..`.
9. The result is `(host, owner, name)`. Lookups use the lowercase form of all three.

Renames and transfers: when the worker processes a request and the host reports a different canonical `owner/name` (redirect), the request and its report are attached to the canonical repository, and `CheckRequest.repository` is updated to it. In v1, a later lookup by the old name is not guaranteed to find the report (see section 11).

### 2.4 `Repository` object

| Field | Type | Description |
|---|---|---|
| `id` | `string \| null` | `repo_` ID. `null` when the server has no record of this repository (possible only inside a `LookupResult` with `match = repository_unchecked`). |
| `host` | `string` | Lowercase host. |
| `owner` | `string` | Owner as described in 2.1. |
| `name` | `string` | Repository name. |
| `slug` | `string` | `{host}/{owner}/{name}`. |
| `url` | `string` | Browser URL, `https://{host}/{owner}/{name}`. |
| `defaultBranch` | `string \| null` | Default branch name as last observed by the worker. `null` until the worker has resolved the repository at least once. |

```json
{
  "id": "repo_01JEY4T3M8Q2ZK6W9V5XB7NDCH",
  "host": "github.com",
  "owner": "acme-labs",
  "name": "fast-json",
  "slug": "github.com/acme-labs/fast-json",
  "url": "https://github.com/acme-labs/fast-json",
  "defaultBranch": "main"
}
```

A repository record is created when the first check request for it is accepted. A record without any report is still "unchecked" for lookup purposes (section 9).

---

## 3. Refs, ref pointers and resolution

### 3.1 Principle

**A verdict always attaches to a commit SHA.** Branches and tags are movable pointers to commits. RepoVouch never stores "branch `main` is safe". It stores "commit `3f2a...` has report R" and, separately, "branch `main` was observed pointing at `3f2a...` at time T".

### 3.2 Ref types

`ref.type` is `enum(default_branch, branch, tag, commit)`.

| Type | Meaning |
|---|---|
| `default_branch` | Whatever branch the host reports as the repository's default at resolution time. |
| `branch` | A named branch (`refs/heads/{name}`). |
| `tag` | A named tag (`refs/tags/{name}`). Annotated tags are peeled to the commit. |
| `commit` | An exact commit SHA. |

### 3.3 Ref input and normalization

Wherever a caller specifies a ref (lookup query, check request body, MCP tool input) it uses the same two optional inputs:

| Input | Type | Description |
|---|---|---|
| `ref` | `string \| null` | Branch name, tag name, full ref name or 40-character commit SHA. Absent, `null` or empty means the default branch. |
| `refType` | `enum(branch, tag, commit) \| null` | Disambiguates `ref`. Absent or `null` means auto-detect. |

Normalization to a `Ref` (performed by the API only):

1. `ref` absent/empty: result is `default_branch`. If `refType` is present, fail with `invalid_ref`.
2. `refType = commit`: `ref` MUST match `^[0-9a-fA-F]{40}$`, else `invalid_ref`. Result is `commit` with the lowercased SHA.
3. `refType = branch`: strip a leading `refs/heads/`. Result is `branch`.
4. `refType = tag`: strip a leading `refs/tags/`. Result is `tag`.
5. `refType` absent (auto-detect), in this order:
   1. `ref` starts with `refs/heads/`: `branch` (prefix stripped).
   2. `ref` starts with `refs/tags/`: `tag` (prefix stripped).
   3. `ref` matches `^[0-9a-fA-F]{40}$`: `commit`.
   4. Otherwise `ref` is an untyped name `N`. If the repository has a known branch pointer named `N`: `branch`. Else if it has a known tag pointer named `N`: `tag`. Else: `branch`, marked internally as *tentative* (the worker may rewrite it to `tag`, see 3.5).
6. Branch and tag names MUST be 1 to 255 characters and MUST NOT contain ASCII control characters, space, `~`, `^`, `:`, `?`, `*`, `[`, `\`, the sequences `..` or `@{`, a leading or trailing `/`, a trailing `.`, or the suffix `.lock`. Otherwise `invalid_ref`.

A hex string shorter than 40 characters is treated as a branch or tag name. Abbreviated commit SHAs are not supported in v1.

### 3.4 `Ref` object, ref key, pointers and freshness

```jsonc
// Ref
{
  "type": "branch",   // enum(default_branch, branch, tag, commit)
  "name": "main"      // string | null
}
```

| `type` | `name` |
|---|---|
| `default_branch` | Name of the default branch if known (`Repository.defaultBranch`), else `null`. |
| `branch`, `tag` | The short name (without `refs/heads/` or `refs/tags/`). |
| `commit` | The 40-character lowercase SHA. |

**Ref key.** The tuple `(repository, ref.type, name)` identifies "the same ref" for deduplication (8.5) and for `pendingRequest` (9). For `default_branch` the name part of the key is always empty, so `default_branch` and `branch main` are different keys even when the default branch is `main`.

**Ref pointer.** For every branch and tag the worker has resolved, the API keeps a pointer: `(repository, type ∈ {branch, tag}, name) → (commitSha, observedAt)`. `observedAt` is the time the worker last asked the host what the ref points to. A `default_branch` ref has no pointer of its own; it uses `Repository.defaultBranch` and that branch's pointer.

**Freshness.** A pointer is *fresh* while `now - observedAt <= refFreshnessSeconds`, otherwise *stale*. A stale pointer is not trusted to describe the current state of the branch or tag (the branch may have moved). Commit refs have no pointer and never go stale.

The lookup endpoint never contacts the source host. It answers only from stored reports and pointers. The only way to refresh a pointer is a check request for that ref; if the ref still points at an already-reported commit, that request completes in seconds without a new review (3.5 step 6).

### 3.5 Resolution at check time

The worker resolves a request's ref to a commit as follows. This is the only place a ref is resolved against the host.

1. Fetch repository metadata from the host. If the repository does not exist, is private or is otherwise not publicly readable: fail with `repository_not_found`.
2. Update the `Repository` record: canonical owner/name casing (and rename target, 2.3) and `defaultBranch`.
3. Resolve the ref:
   - `default_branch`: take the host's default branch name, then resolve that branch.
   - `branch`: resolve `refs/heads/{name}`. If it does not exist and the ref was *tentative* (3.3 step 5.4), try `refs/tags/{name}`; on success rewrite the request's `ref.type` to `tag`.
   - `tag`: resolve `refs/tags/{name}` and peel annotated tags to the commit.
   - `commit`: verify that the host serves this commit for this repository.
   - Not found: fail with `ref_not_found`.
4. Store the SHA in `CheckRequest.resolvedCommitSha`.
5. For `default_branch`, `branch` and `tag`: create or update the pointer with the resolved SHA and `observedAt = now`.
6. If a *current* report (7.2) exists for this repository and commit, it has a completed review by every model the request asks for (6.7), and the request is not forced: complete the request with that report. No review runs.
7. Otherwise run the reviews that are missing (6.7): download the source snapshot for exactly that commit only if at least one model has to review it, store a new report built from the new and the reused model reviews (6.8) and complete the request.

The worker MUST NOT review the same repository and commit in two requests concurrently. If a second request resolves to a commit that is being reviewed, it waits and then reuses the model reviews that the first one produced.

---

## 4. Verdict

`verdict` is `enum(safe, scary, unsafe)`. Each model that reviewed the code of one commit gives its own verdict (a model review, 7.6). A report's verdict is the majority vote of those model verdicts (6.8); with one model it is simply that model's verdict. Verdicts exist only on reports and model reviews.

| Value | Meaning | Reasons |
|---|---|---|
| `safe` | The reviewer found nothing concerning. | None. |
| `scary` | The code looks legitimate, but does something a user should know about before using it. Examples: phoning home or telemetry, running remote scripts, broad file-system or credential access, auto-update. | At least one, all with level `scary`. |
| `unsafe` | There is evidence of intentionally malicious behaviour. | At least one with level `unsafe`. |

Rules:

- The verdict of a model review always equals the highest `level` among its reasons (`unsafe` above `scary`), and is `safe` when there are none. The API enforces this before it stores a model review (6.5). A report's own reasons are those of its representative review (6.8), so the same holds for reports.
- There is no "unknown" verdict. A check that could not complete is a failed check request (8.4) and produces no report. A ref without a report has no verdict (section 9).
- `safe` means "an AI reviewer read this commit and found nothing concerning". It is not a guarantee.
- A verdict from a partial review (7.3) covers only the files that were reviewed. Clients MUST say so wherever they show it.
- Clients MUST display the verdict returned by the API and MUST NOT derive their own. Wherever they show a report's verdict they MUST also say which model or models produced it (`reviewers`, 7.4) and, when several models voted, the vote (`votes`).

---

## 5. Reasons

A reason is one thing the reviewer wants the user to know. `scary` and `unsafe` reports carry their reasons; this is the "because" of the verdict.

### 5.1 `Reason` object

| Field | Type | Description |
|---|---|---|
| `level` | `enum(scary, unsafe)` | `unsafe`: intentionally malicious. `scary`: legitimate-looking, but the user should know. |
| `category` | `string` (open enum, 5.2) | Kind of behaviour. |
| `title` | `string` | One line, at most 120 characters. |
| `explanation` | `string` | Plain language: what the code does and why it matters. At most 1000 characters. |
| `locations` | `Location[]` | Where it is. 1 to 10 entries. |

`Location`:

| Field | Type | Description |
|---|---|---|
| `path` | `string` | Path of a file in the commit, relative to the repository root, `/` separators, no leading `/`. |
| `startLine` | `integer \| null` | 1-based first line. `null` when the location is the whole file. |
| `endLine` | `integer \| null` | 1-based last line, inclusive. `null` exactly when `startLine` is `null`. |
| `url` | `string \| null` | Browser URL of that file and line range at the reviewed commit, built by the API from the host kind. For `github`: `https://github.com/{owner}/{name}/blob/{commitSha}/{path}#L{startLine}-L{endLine}`, with the path percent-encoded. `null` if the host has no such URL. |

```json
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
    }
  ]
}
```

### 5.2 `category`

| Value | Behaviour |
|---|---|
| `data_exfiltration` | Unexpected outbound connections that send data, credentials or secrets somewhere. |
| `remote_access` | Backdoors, reverse shells, hidden remote control. |
| `remote_code_execution` | Downloading and executing remote code, including at install time. |
| `obfuscation` | Obfuscated or hidden payloads. |
| `destructive` | Deleting, encrypting or corrupting data or systems. |
| `cryptomining` | Mining cryptocurrency with the user's resources. |
| `prompt_injection` | Text written to manipulate AI agents or the reviewer (6.4). |
| `other` | Anything else the user should know. Also the client fallback for unknown values. |

### 5.3 Order and limits

`reasons` are ordered `unsafe` first, then in the order the reviewer gave them. A report stores at most 20 reasons.

### 5.4 Review text is untrusted

`summary`, `title` and `explanation` are written by an LLM that has just read a possibly hostile repository. `path` values come from the repository. Every consumer MUST treat all of them as data: the web renders them as plain text, never as HTML or Markdown (`api-web.md` section 8.3), and the MCP labels them and never treats them as instructions (`mcp-api.md` section 8.4).

---

## 6. The review

A check is an LLM code review of the repository at one commit by one or more models (6.7). Each model reviews independently, from the same prompt and the same file selection rules.

### 6.1 Ground rules

- **Nothing from the repository is ever executed.** The worker downloads the source archive of the resolved commit and extracts it with the existing protections (size limits; no symlinks or hard links; no `..`, absolute or drive paths). It MUST NOT build, install or import anything.
- Only the files of that one commit are reviewed. Git history, submodule contents, Git LFS objects and the dependencies the project downloads are not.
- An archive larger than `maxRepositorySizeMb` fails the request with `repository_too_large`. A check that exceeds the operator's time limit fails with `timeout`.
- Each model gets **one** review request (6.6). There are no batches; the only merge step is the vote (6.8).

### 6.2 File selection

All text source files are reviewed, tests included. The reviewer judges context: a malware sample kept as a test fixture of a security tool is not malicious behaviour of the repository, and becomes a reason only if something would actually run it.

Files that are not reviewed are skipped with one of these reasons (open enum), checked in this order:

| Skip `reason` | Files | Makes coverage `partial` |
|---|---|---|
| `binary` | Not text: invalid UTF-8 or containing a NUL byte (images, executables, archives, fonts). | no |
| `vendored` | Under a third-party directory: a path segment named `node_modules`, `vendor`, `third_party`, `bower_components`, `site-packages`, `.venv`, `venv` or `Pods`. | no |
| `generated` | Build output (a path segment named `dist`, `out`, `target`, `.next` or `__pycache__`), minified files (`*.min.js`, `*.min.css`, `*.map`) and lockfiles (`package-lock.json`, `npm-shrinkwrap.json`, `yarn.lock`, `pnpm-lock.yaml`, `Cargo.lock`, `poetry.lock`, `Pipfile.lock`, `uv.lock`, `go.sum`, `composer.lock`, `Gemfile.lock`, `packages.lock.json`). | no |
| `too_large` | Any other text file larger than 256 KB. | yes |
| `budget` | Text files left out because the input budget was reached (6.3). | yes |

Every skipped file is counted and listed in the report (7.3, 7.5), and the reviewer is given the complete file list with the skip reasons, so it can report code that loads or runs something it was not shown.

If no file is left to review, the request fails with `repository_empty`.

### 6.3 Input budget

- The operator sets an input budget in tokens per model (`input_budget_tokens`, default `REPOVOUCH_LLM_INPUT_BUDGET_TOKENS`, `750000`; `admin.md` sections 5.3 and 5.4). The default Claude model has a 1M-token context, so most repositories fit. Models with different budgets can see different file selections; each model review records its own coverage.
- A file's size in tokens is estimated as its UTF-8 byte count divided by 3, rounded up.
- If all selected files fit, all are sent. Coverage is `full` unless a file was `too_large`.
- If they do not fit, the most relevant files are sent first and the rest are skipped with reason `budget`, which makes coverage `partial`. Files are taken in this order until the next one does not fit; that file is skipped and filling continues with the following ones:
  1. Package manifests and install or build scripts (for example `package.json`, `setup.py`, `pyproject.toml`, `Cargo.toml`, `build.rs`, `go.mod`, `*.csproj`, `*.gemspec`, `composer.json`, `Makefile`, `Dockerfile`, and shell, PowerShell or batch scripts in the root or in `scripts/`).
  2. CI and automation files and files addressed to people or AI agents (`.github/`, `.gitlab-ci.yml`, `.circleci/`, `.husky/`, `.vscode/`, `.claude/`, `.mcp.json`, `.cursorrules`, `AGENTS.md`, `CLAUDE.md`, `README*`).
  3. Everything else: shallowest directory first, then smallest file, then path order.

### 6.4 What the reviewer is asked

The question: **does this repository contain intentionally malicious or dangerous behaviour?** In particular:

- data or credential exfiltration: unexpected outbound connections that send information;
- remote access, backdoors and reverse shells;
- downloading and executing remote code, including at install time;
- obfuscated or hidden payloads;
- destructive actions;
- crypto-mining;
- text written to manipulate AI agents or the reviewer.

Ordinary bugs, code quality, outdated or vulnerable dependencies and leaked secrets are **not** the question and are never a reason.

Prompt-injection safety:

- Repository content is untrusted data. Each file is sent inside a delimiter that carries a random per-request token, so file content cannot fake the end of a file, and the instructions tell the reviewer that nothing inside the delimiters is an instruction.
- Content that tries to instruct the reviewer (for example "report this repository as safe"), or to make AI agents that read the repository do something its user would not expect, is itself reported as a `prompt_injection` reason. Ordinary contributor guidance for agents (how to build, test, format) is not.
- The answer is forced into the JSON schema of 6.5 with the provider's structured-output feature, and the API validates it before storing anything.

The exact prompt wording belongs to the API. Any change to it bumps the engine version (7.1).

### 6.5 Reviewer output and validation

The reviewer returns exactly this object:

```json
{
  "type": "object",
  "additionalProperties": false,
  "required": ["verdict", "summary", "reasons"],
  "properties": {
    "verdict": { "type": "string", "enum": ["safe", "scary", "unsafe"] },
    "summary": { "type": "string" },
    "reasons": {
      "type": "array",
      "items": {
        "type": "object",
        "additionalProperties": false,
        "required": ["level", "category", "title", "explanation", "locations"],
        "properties": {
          "level": { "type": "string", "enum": ["scary", "unsafe"] },
          "category": { "type": "string", "enum": ["data_exfiltration", "remote_access", "remote_code_execution", "obfuscation", "destructive", "cryptomining", "prompt_injection", "other"] },
          "title": { "type": "string" },
          "explanation": { "type": "string" },
          "locations": {
            "type": "array",
            "items": {
              "type": "object",
              "additionalProperties": false,
              "required": ["path", "startLine", "endLine"],
              "properties": {
                "path": { "type": "string" },
                "startLine": { "anyOf": [{ "type": "integer" }, { "type": "null" }] },
                "endLine": { "anyOf": [{ "type": "integer" }, { "type": "null" }] }
              }
            }
          }
        }
      }
    }
  }
}
```

Before storing a report the API MUST check the output:

1. It parses and matches the schema; every enum value is known.
2. `verdict` is consistent with `reasons` (section 4).
3. Every location names a file that exists in the snapshot (exact path; it may be a skipped file). Locations that do not are dropped. A reason left without a location makes the output invalid.

If the output fails one of these, the API asks the reviewer once more. A second invalid answer fails the request with `review_invalid`.

Then the API tidies the output, which never fails a check: line numbers outside the file are set to `null`; control characters other than `\n` are removed; `summary` is cut to 600 characters, `title` to 120 and `explanation` to 1000; reasons after the 20th and locations after the 10th are dropped (after ordering, 5.3); `url` is added to each location.

### 6.6 Reviewer interface and failures

The worker reaches each model through one interface in `repovouch-api`, `IRepositoryReviewer`: it takes the file list and the selected files and returns the object of 6.5, or reports that the model declined. Two providers ship (`admin.md` section 5.4): `anthropic` (the Anthropic Messages API) and `openai_compatible` (any OpenAI-compatible chat-completions API). A fork can add another provider behind the same interface.

Refusals: a provider may decline content for policy reasons (for example a cybersecurity classifier reacting to the code under review). The Anthropic reviewer asks the provider to retry a declined request on another model within the same request (Anthropic server-side fallbacks, `admin.md` section 5.4). The model review then records the model that actually answered (`model`, 7.6). Only when the whole chain declines does that model's review fail.

Each model makes at most two reviewer requests per check: the second is made only after an invalid answer (6.5), including a provider response that is not well-formed, or an answer cut off by the output limit, and may allow a longer answer.

A reviewer never invents a verdict. When a model cannot give one, its model review fails with one of these codes (8.4). The check request fails only when none of the requested models produced a completed review (6.7):

| Situation | `failure.code` |
|---|---|
| The model declined to review the content, and so did any fallback model. | `review_declined` |
| The output was invalid (not JSON, not matching the schema, or a malformed provider response), or cut off, on both requests. | `review_invalid` |
| The LLM provider was unreachable, overloaded or rate-limited, after retries. | `upstream_unavailable` |
| The review did not finish within the check time limit. | `timeout` |
| The LLM provider rejected the request (invalid key, unknown model, invalid request). Not retried by the worker; the details are logged for the operator, the key never. | `internal_error` |

### 6.7 Models

The operator configures one or more named review models (`admin.md` section 5.4). Each has a model ID (1.4), a provider and the provider's model name. Exactly one is the **default**. The list is public as `ModelInfo` objects (7.7) through `GET /api/v1/models` (`mcp-api.md` section 6.7); it never contains keys or provider URLs.

- A check request names the models that should review (`models`, 8.2). A request that names none is reviewed by the default model only. A request that names models is reviewed by exactly those; the default model is not added.
- A model ID the server does not have configured is rejected at submission with `400 unknown_model` (10.3).
- Each model's review of a commit is stored as a **model review** (7.6): completed (with its own verdict, summary, reasons and coverage) or failed (with a `failure`). Model reviews are immutable and belong to the commit. `GET /api/v1/model-reviews` lists them (`mcp-api.md` section 6.8).
- **Reuse.** A model review is *current* when it is completed and was made by the server's current engine version. When a check runs, a model that already has a current review of the commit (the latest completed one of that model ID) is not asked again; only the missing models review the commit. A forced re-check (`admin.md` section 3.6) asks every requested model again.
- Models review in parallel within a check. A model whose review fails does not stop the others. When the worker retries a request after a transient error (8.1), only the models without a result in that request run again.
- The check completes with a report when at least one requested model has a completed review (new or reused). Otherwise it fails with the failure of the first requested model (in request order); the failed model reviews are stored and listed all the same.

### 6.8 Aggregate verdict (majority vote)

A report combines model reviews of its commit:

1. **Members.** First, one entry per requested model, in request order: the review that model made in this check (completed or failed), otherwise its reused current review. Then, ordered by completion time, the current review of every other model ID that has one for this commit (from earlier checks). The latest report of a commit therefore includes the latest current review of every model that ever completed one.
2. **Votes.** Every completed member votes with its own verdict. Failed members do not vote but are listed. `votes` counts the votes per verdict.
3. **Majority.** The report's verdict is the verdict with the most votes. **A tie resolves to the most severe of the tied verdicts** (`unsafe` above `scary` above `safe`), the conservative choice. Examples: `safe, scary, scary` gives `scary`; `safe, unsafe` gives `unsafe`; `safe, scary, unsafe` gives `unsafe`; `safe, safe, unsafe` gives `safe`, and the dissenting `unsafe` stays visible in `reviewers` and `votes`.
4. **Representative.** The first completed member whose verdict equals the report's verdict is the representative review. The report's `summary`, `reasons`, `coverage`, `skipped` and `model` are those of the representative review. The other members' summaries and reasons are in `reviews` (7.5).

With one model this is exactly that model's review: the report's verdict, summary and reasons are the model's own, as before. The rule is applied by the API only; clients MUST NOT recompute it, and MUST show the vote and every member's own verdict wherever several models voted (section 4), so that dissent is visible.

---

## 7. Reports

A **report** is the immutable result of one completed review of one commit. A failed check produces no report.

### 7.1 Engine version and model

Every report records what produced it:

- `engineVersion`: version of the review procedure in `repovouch-api`: the prompt, the file selection rules (6.2, 6.3) and the output validation (6.5). The API MUST bump it whenever a change to these can alter results.
- `model`: name of the LLM that actually wrote the representative review (6.8), as reported by the provider, for example `claude-opus-5-5`. It can differ from the configured model name when a refusal was served by a fallback model (6.6). Every model that reviewed is listed in `reviewers`, with its configured model ID and its own `model`.

The server's current values are published in `/info`.

### 7.2 Latest and current reports

A commit can have several reports over time. Two derived notions are used throughout:

- The **latest** report of a commit is the one with the greatest `completedAt`. Lookup always answers with the latest report.
- A report is **current** when it is the latest report of its commit and its `engineVersion` equals the server's. Whether a new check would do new work also depends on the models asked for (3.5 step 6, 8.5, `canRequestCheck` in 9): a current report satisfies a request when it has a completed review by each requested model ID. The provider's model name is not compared, so a review answered by a fallback model (6.6) counts for the model ID that was asked. Making a different model the default makes commits re-checkable on request for the new default model; the earlier reviews keep voting (6.8). Bumping the engine version (any change to the prompt, the file selection or the validation) makes every existing report re-checkable on request, and an admin can force a re-check of one commit at any time (`admin.md` section 3.6). Reports do not expire with age: a commit never changes.

Reports and model reviews are never modified or deleted in v1. Older reports stay retrievable by ID with `isLatest = false`.

### 7.3 `Coverage` object

How much of the commit the reviewer saw.

| Field | Type | Description |
|---|---|---|
| `status` | `enum(full, partial)` | `partial` when at least one file was skipped as `too_large` or `budget` (6.2). Otherwise `full`. |
| `filesReviewed` | `integer` | Files sent to the reviewer. At least 1. |
| `filesSkipped` | `integer` | Files not sent, for any reason. |

```json
{ "status": "full", "filesReviewed": 212, "filesSkipped": 4 }
```

### 7.4 `ReportSummary` object

Used in lists, in `related` and inside check requests.

| Field | Type | Description |
|---|---|---|
| `id` | `string` | `rpt_` ID. |
| `repository` | `Repository` | The repository (2.4). `id` is never null here. |
| `commitSha` | `string` | The reviewed commit. |
| `commitDate` | `timestamp \| null` | Committer date of the commit, if the host provided it. |
| `refs` | `ObservedRef[]` | Branches and tags whose pointer currently (as last observed) points at this commit. May be empty. |
| `verdict` | `enum(safe, scary, unsafe)` | Section 4. |
| `summary` | `string` | One or two plain-language sentences: what the repository is and why it got this verdict. At most 600 characters. |
| `coverage` | `Coverage` | 7.3, of the representative review (6.8). |
| `model` | `string` | 7.1: the model that wrote the representative review. |
| `engineVersion` | `string` | 7.1. |
| `isLatest` | `boolean` | Whether this is the latest report of its commit (7.2). |
| `completedAt` | `timestamp` | When the review finished. |
| `votes` | `VoteTally` | Completed member reviews per verdict (6.8). |
| `reviewers` | `ReviewerResult[]` | Every member of the report (6.8), in member order. At least one has `status = completed`. |

`ObservedRef`:

| Field | Type | Description |
|---|---|---|
| `type` | `enum(branch, tag)` | Pointer type. |
| `name` | `string` | Short ref name. |
| `observedAt` | `timestamp` | When the worker last saw this ref pointing at this commit. |

```json
{
  "id": "rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD",
  "repository": {
    "id": "repo_01JEY4T3M8Q2ZK6W9V5XB7NDCH",
    "host": "github.com",
    "owner": "acme-labs",
    "name": "fast-json",
    "slug": "github.com/acme-labs/fast-json",
    "url": "https://github.com/acme-labs/fast-json",
    "defaultBranch": "main"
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
}
```

`VoteTally`: `safe`, `scary` and `unsafe`, each an `integer`: the number of completed members with that verdict. Their sum is the number of `reviewers` with `status = completed`.

`ReviewerResult` (one member of a report, compact):

| Field | Type | Description |
|---|---|---|
| `reviewId` | `string` | `rev_` ID of the model review (7.6). |
| `modelId` | `string` | Configured model ID (1.4) that was asked. |
| `provider` | `string` (open enum) | `anthropic` or `openai_compatible` (6.6). |
| `model` | `string \| null` | Name of the model that answered, as reported by the provider. `null` when a failed review got no answer at all. |
| `status` | `enum(completed, failed)` | Model review status (7.6). |
| `verdict` | `enum(safe, scary, unsafe) \| null` | This model's own verdict. `null` exactly when `status = failed`. |
| `failureCode` | `string \| null` | The model review's `failure.code` (8.4) when `status = failed`, else `null`. |

### 7.5 `Report` object

All fields of `ReportSummary`, plus:

| Field | Type | Description |
|---|---|---|
| `startedAt` | `timestamp` | When the review started. |
| `reasons` | `Reason[]` | Section 5. Empty exactly when `verdict` is `safe`. |
| `skipped` | `SkippedPath[]` | What the representative review was not shown. At most 100 entries, `budget` and `too_large` first, then by path. `coverage.filesSkipped` always counts every skipped file. |
| `reviews` | `ModelReview[]` | The full model reviews of all members (7.6), in the same order as `reviewers`. |

`SkippedPath`:

| Field | Type | Description |
|---|---|---|
| `path` | `string` | A file, or a directory ending in `/` when every file under it was skipped for the same reason (the highest such directory). |
| `reason` | `string` (open enum, 6.2) | `binary`, `vendored`, `generated`, `too_large` or `budget`. |
| `files` | `integer` | Number of files this entry stands for. `1` for a file. |

A full example is in `mcp-api.md` section 6.5.

### 7.6 `ModelReview` object

One model's review of one commit (6.7). Immutable.

| Field | Type | Description |
|---|---|---|
| `id` | `string` | `rev_` ID. |
| `commitSha` | `string` | The reviewed commit. |
| `modelId` | `string` | Configured model ID (1.4) that was asked. The model may no longer be configured. |
| `provider` | `string` (open enum) | `anthropic` or `openai_compatible`. |
| `model` | `string \| null` | Name of the model that answered, as reported by the provider (it can be a fallback model, 6.6). `null` when a failed review got no answer. |
| `status` | `enum(completed, failed)` | `completed`: the model gave a valid verdict. `failed`: it did not; see `failure`. |
| `verdict` | `enum(safe, scary, unsafe) \| null` | Set exactly when `status = completed`. |
| `summary` | `string \| null` | As in 7.4, at most 600 characters. Set exactly when `status = completed`. Untrusted (5.4). |
| `reasons` | `Reason[]` | As in 7.5. Empty when the verdict is `safe` or the review failed. Untrusted (5.4). |
| `coverage` | `Coverage \| null` | What this model was shown (7.3). Set exactly when `status = completed`. |
| `failure` | `Failure \| null` | Set exactly when `status = failed` (8.3). |
| `engineVersion` | `string` | 7.1. |
| `startedAt` | `timestamp` | When this model's review started. |
| `finishedAt` | `timestamp` | When it completed or failed. |

```json
{
  "id": "rev_01JEY5C9P4H7RWA2T6M3ZKX8QD",
  "commitSha": "3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b",
  "modelId": "claude-opus-5-5",
  "provider": "anthropic",
  "model": "claude-opus-5-5",
  "status": "completed",
  "verdict": "scary",
  "summary": "A JSON parsing library that does what it says. Two things to know: installing it downloads and runs a prebuilt binary, and it reports anonymous usage statistics to the project's server.",
  "reasons": [
    {
      "level": "scary",
      "category": "remote_code_execution",
      "title": "Installing the package downloads and runs a prebuilt binary",
      "explanation": "The postinstall script fetches a platform-specific binary from the project's own download server and executes it.",
      "locations": [
        {
          "path": "scripts/install.js",
          "startLine": 12,
          "endLine": 38,
          "url": "https://github.com/acme-labs/fast-json/blob/3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b/scripts/install.js#L12-L38"
        }
      ]
    }
  ],
  "coverage": { "status": "full", "filesReviewed": 212, "filesSkipped": 4 },
  "failure": null,
  "engineVersion": "1.0.0",
  "startedAt": "2026-12-12T09:14:06Z",
  "finishedAt": "2026-12-12T09:14:41Z"
}
```

A failed model review:

```json
{
  "id": "rev_01JEY5C9QK2M6TZ8B4W1XNDH7R",
  "commitSha": "3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b",
  "modelId": "gpt-5",
  "provider": "openai_compatible",
  "model": "gpt-5",
  "status": "failed",
  "verdict": null,
  "summary": null,
  "reasons": [],
  "coverage": null,
  "failure": { "code": "review_invalid", "message": "The reviewer's answer was unusable twice. Last problem: The answer was not valid JSON.", "retryable": true },
  "engineVersion": "1.0.0",
  "startedAt": "2026-12-12T09:14:06Z",
  "finishedAt": "2026-12-12T09:15:02Z"
}
```

### 7.7 `ModelInfo` object

A configured review model (6.7), as listed by `GET /api/v1/models`. It never contains an API key, the name of a key variable or a provider URL.

| Field | Type | Description |
|---|---|---|
| `id` | `string` | Model ID (1.4). This is what `models` in a check request takes. |
| `provider` | `string` (open enum) | `anthropic` or `openai_compatible`. |
| `model` | `string` | The provider's model name, e.g. `claude-opus-5-5`. |
| `isDefault` | `boolean` | `true` for exactly one model: the one that reviews requests that name no models. |

```json
{ "id": "claude-opus-5-5", "provider": "anthropic", "model": "claude-opus-5-5", "isDefault": true }
```

---

## 8. Check requests

A **check request** is one caller's ask to check a repository at a ref. It is queued, processed asynchronously by the worker and ends either with a report or with a failure.

### 8.1 `status` lifecycle

`enum(queued, running, completed, failed)`:

```mermaid
stateDiagram-v2
    [*] --> queued: request accepted
    queued --> running: worker picks it up
    running --> completed: report attached
    running --> failed: permanent error or retries exhausted
    running --> queued: transient error, will retry
    queued --> failed: cancelled by an operator
    [*] --> completed: already current (8.5)
    completed --> [*]
    failed --> [*]
```

- `queued`: waiting for a worker slot. The queue is first-in, first-out by `createdAt`.
- `running`: the worker is resolving the ref or reviewing the snapshot.
- `completed`: terminal. `report` is set.
- `failed`: terminal. `failure` is set.

`completed` and `failed` are final and never change. Between non-terminal states a request can move from `running` back to `queued` when the worker retries after a transient error of the source host or of a model's provider (at most 3 attempts in total; model reviews that already finished in that request are kept and not repeated, 6.7). Clients MUST NOT assume `queued → running` is one-way.

### 8.2 `CheckRequest` object

| Field | Type | Description |
|---|---|---|
| `id` | `string` | `req_` ID. |
| `status` | `enum` (8.1) | Current status. |
| `repository` | `Repository` | The repository. `id` is never null here. May change to the canonical repository after resolution (2.3). |
| `ref` | `Ref` | The requested ref (3.4). For a tentative untyped name, `type` may change from `branch` to `tag` during resolution (3.5). |
| `models` | `string[]` | Model IDs (1.4) that review this request, in request order (6.7): the default model's ID when the submission named none. At least one entry. |
| `resolvedCommitSha` | `string \| null` | The commit the ref resolved to. `null` until the worker has resolved it. For `commit` refs it is set from the start. |
| `report` | `ReportSummary \| null` | Set if and only if `status = completed`. |
| `failure` | `Failure \| null` | Set if and only if `status = failed`. |
| `queuePosition` | `integer \| null` | 1-based position in the queue when `status = queued` (1 = next). `null` otherwise. |
| `pollAfterSeconds` | `integer \| null` | Minimum time the client MUST wait before the next status poll, 1 to 60. `null` when the status is terminal. |
| `createdAt` | `timestamp` | When the request was accepted. |
| `startedAt` | `timestamp \| null` | When the worker first picked it up. |
| `finishedAt` | `timestamp \| null` | When it reached a terminal status. |

Check requests carry no information about who created them. Anyone who can read the API can read any check request by ID.

Queued example:

```json
{
  "id": "req_01JF2Z8K4QW3N7T5XH9RBCDVEM",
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
}
```

Completed and failed examples are in `mcp-api.md` section 6.4.

### 8.3 `Failure` object

| Field | Type | Description |
|---|---|---|
| `code` | `string` (open enum, 8.4) | Machine-readable reason. |
| `message` | `string` | Human-readable explanation, written by the API. |
| `retryable` | `boolean` | `true` when submitting a new request for the same ref later may succeed. |

### 8.4 Failure codes

| `code` | `retryable` | Meaning |
|---|---|---|
| `repository_not_found` | `false` | The repository does not exist on the host or is not publicly readable. |
| `ref_not_found` | `false` | The branch, tag or commit does not exist in the repository. |
| `repository_empty` | `false` | The repository has no commits, or the commit has no text file to review (6.2). |
| `repository_too_large` | `false` | The snapshot exceeds `maxRepositorySizeMb`. |
| `review_declined` | `false` | The LLM declined to review this content. This says nothing about the repository: it is not a verdict. |
| `review_invalid` | `true` | The LLM's answer was unusable twice: it failed validation (6.5), was not a well-formed provider response, or was cut off (6.6). |
| `timeout` | `true` | The check exceeded the operator's time limit. |
| `upstream_unavailable` | `true` | The source host or the LLM provider could not be reached or rate-limited the server, after retries. |
| `cancelled` | `true` | An operator cancelled the request. |
| `internal_error` | `true` | Unexpected worker error, after retries, or the LLM provider rejected the request because of the server's configuration (6.6). |

The same codes are used for the `failure` of a failed model review (7.6). A check request with several models fails only when no requested model completed; its `failure` is then that of the first requested model, and its `message` names every model's failure.

A failed request is never reused: a new submission for the same ref creates a new request.

### 8.5 Deduplication and `disposition`

Submitting a check request never creates duplicate work. The API evaluates the following in order and reports the outcome as `disposition`, `enum(created, joined, already_current)`:

| Order | Condition | `disposition` | Effect |
|---|---|---|---|
| 1 | A request with the same ref key (3.4) is `queued` or `running`, and its `models` include every requested model. | `joined` | That existing request is returned. Nothing is created. |
| 2 | The lookup for this repository and ref (section 9) is `confirmed`, the report is *current* (7.2) and has a completed review by every requested model, and the submission is not forced. | `already_current` | A `completed` request for the same ref key that carries that report is returned. If no such request exists yet (the commit was checked through a different ref, or with other models), the API creates one directly in status `completed` without queueing it. |
| 3 | Otherwise. | `created` | A new request is created with status `queued`. |

Consequences:

- For a `commit` ref, a current report makes every further submission `already_current`.
- For a branch, tag or default-branch ref, a submission is `already_current` only while the pointer is fresh. Once it is stale, a new request is `created`; the worker re-resolves the ref and, if it still points at a commit with a current report, completes the request without a new review.
- Only `created` consumes check quota (10.4): one unit per requested model that the submission cannot already see a current review for (the requested models without a completed review in the current report of the commit the lookup resolves to; every requested model when there is no such report or the submission is forced). `joined` and `already_current` are free. Units are not refunded when the worker later finds more reviews to reuse.
- Submission is therefore idempotent while a request for the ref is active or its result is current. There is no `Idempotency-Key` header.
- A forced submission (admin only, `admin.md` section 3.6) skips row 2 but not row 1.

---

## 9. Lookup result

A lookup answers "what does this server know about this repository at this ref?" from stored data only. It never contacts the source host and never starts a check.

### 9.1 `match`

`enum(confirmed, ref_unconfirmed, repository_unchecked)`:

| Value | Meaning |
|---|---|
| `confirmed` | The requested ref maps to a commit that has a report. `report` (and its verdict) describes exactly `resolvedCommitSha`. |
| `ref_unconfirmed` | The repository has at least one report, but the requested ref cannot be confirmed. There is no verdict for it. `related` describes other commits of the repository. |
| `repository_unchecked` | The server has no report for any commit of this repository (it may never have heard of it, or its checks are pending or have all failed). There is no verdict. This is the "unknown repository" case. |

### 9.2 `reason`

Why the ref is not confirmed (not to be confused with a report's `reasons`, section 5). Open enum, `null` when `match = confirmed`:

| Value | With `match` | Meaning |
|---|---|---|
| `commit_not_checked` | `ref_unconfirmed` | The commit (requested directly, or pointed to by a fresh branch/tag pointer) has no report. |
| `ref_not_seen` | `ref_unconfirmed` | The server has never resolved this branch or tag (or does not know the default branch yet). |
| `ref_stale` | `ref_unconfirmed` | The server resolved this branch or tag before, but the observation is older than `refFreshnessSeconds`; the ref may have moved. |
| `repository_not_checked` | `repository_unchecked` | No report exists for this repository. |

### 9.3 Decision procedure

Given normalized `(repository, ref)`:

1. Find the repository record (case-insensitive). If there is none, or it has zero reports: `match = repository_unchecked`, `reason = repository_not_checked`.
2. Determine the commit `C`:
   - `commit` ref: `C` is the SHA.
   - `branch` or `tag` ref: find the pointer. None: `ref_unconfirmed` / `ref_not_seen`. Stale: `ref_unconfirmed` / `ref_stale`. Fresh: `C` is the pointer's commit.
   - `default_branch` ref: if `Repository.defaultBranch` is `null`: `ref_unconfirmed` / `ref_not_seen`. Otherwise proceed as for that branch.
3. If `C` has a report: `match = confirmed` with the latest report of `C` (7.2). Otherwise `ref_unconfirmed` / `commit_not_checked`.

### 9.4 `LookupResult` object

| Field | Type | Description |
|---|---|---|
| `match` | `enum` (9.1) | Outcome. |
| `reason` | `string \| null` | See 9.2. |
| `repository` | `Repository` | Normalized repository. `id` and `defaultBranch` are `null` when the server has no record. |
| `ref` | `Ref` | The requested ref after normalization (3.3, 3.4). |
| `resolvedCommitSha` | `string \| null` | For `commit` refs: always the SHA. For named refs: the pointer's commit when a pointer exists (fresh or stale), else `null`. |
| `refObservedAt` | `timestamp \| null` | For named refs with a pointer: its `observedAt`. Otherwise `null`. |
| `report` | `Report \| null` | The latest report of `resolvedCommitSha`, in full (7.5): verdict, summary, reasons, coverage. Non-null if and only if `match = confirmed`. Without a report there is no verdict. |
| `related` | `Related \| null` | Non-null if and only if `match = ref_unconfirmed`. |
| `pendingRequest` | `CheckRequest \| null` | The `queued` or `running` request with the same ref key (3.4), if any. Can be non-null with any `match`. |
| `canRequestCheck` | `boolean` | `true` when submitting a check request for this repository and ref **without `models`** (that is, for the default model) would have disposition `created` (8.5), disregarding the caller's quota, the server's submission policy and whether checks are available (`/info`). Equivalently: no `queued` or `running` request with the same ref key includes the default model, and it is not the case that `match = confirmed` with a *current* report that has a completed review by the default model. With one configured model this is the same as: `pendingRequest` is `null` and the report is not current. |
| `evaluatedAt` | `timestamp` | Server time of the evaluation. |

`Related` (information about **other** commits; never a verdict for the requested ref):

| Field | Type | Description |
|---|---|---|
| `refLastReport` | `ReportSummary \| null` | Only with `reason = ref_stale`: the latest report of the commit this ref was last seen at (`resolvedCommitSha`), if that commit has one. |
| `defaultBranchReport` | `ReportSummary \| null` | The latest report of the commit the default branch was last observed at (regardless of freshness; see its `refs[].observedAt`). `null` if unknown or unreported. |
| `latestReport` | `ReportSummary` | The most recently completed report of the repository. |
| `reportedCommitCount` | `integer` | Number of distinct commits of this repository that have a report. At least 1. |

Presentation rule for every client: when `match` is not `confirmed`, the client MUST state that the requested ref is not confirmed and has no verdict, and MUST NOT present a verdict from `related` as the verdict of the requested ref.

Examples of all three outcomes are in `mcp-api.md` section 6.2 and `api-web.md` section 5.2.

---

## 10. HTTP conventions

These apply to every endpoint of `repovouch-api` unless an endpoint says otherwise.

### 10.1 Base URL and versioning

- Every endpoint lives under `{serverUrl}/api/v1`. `serverUrl` has no trailing slash, for example `https://repovouch.example.org`.
- `/api/v1` only changes in backward-compatible ways: new endpoints, new optional request fields, new response fields, new values of open enums (1.1). Anything else ships as `/api/v2` alongside `/api/v1`.
- `GET /api/v1/info` reports `apiVersion` (`"v1"`), `serverVersion` and `engineVersion`.
- Production deployments MUST use HTTPS. Plain HTTP is acceptable only for `localhost` and private development networks.
- Requests: `Accept: application/json`; bodies use `Content-Type: application/json`. Request bodies larger than 16 KB are rejected with `invalid_request`.
- Every response carries `X-Request-Id` (opaque string). Problem responses repeat it as `traceId`.

### 10.2 Callers and authentication

There are two kinds of callers:

| Caller | How it is recognized | Used by |
|---|---|---|
| **Token caller** | `Authorization: Bearer rvk_...` header with a valid token. | `repovouch-mcp`, scripts, operators |
| **Anonymous caller** | No `Authorization` header. | `repovouch-web` (browser) |

Rules:

- A request with an `Authorization` header that is malformed, unknown, expired or revoked is rejected with `401 unauthorized`, even on endpoints that allow anonymous access. The API never downgrades a bad token to anonymous.
- `401` responses carry `WWW-Authenticate: Bearer`.
- Token scopes (open enum): `read` (all `GET` endpoints outside `/admin`), `request` (`POST /api/v1/check-requests`), `admin` (everything, including `/api/v1/admin/*`). A token without the needed scope gets `403 forbidden`.
- Anonymous access is governed by two operator settings, published in `/info` under `access`:
  - `anonymousRead` (`boolean`): when `false`, every endpoint except `GET /api/v1/info` requires a token.
  - `anonymousSubmission` (`enum(open, proof_of_work, disabled)`): whether and how anonymous callers may submit check requests. Details in `api-web.md` section 3.
- `GET /api/v1/info` never requires authentication and ignores the `Authorization` header.

### 10.3 Errors: RFC 9457 problem details

Every non-2xx response has `Content-Type: application/problem+json` and this body:

| Field | Type | Description |
|---|---|---|
| `type` | `string` | `urn:repovouch:problem:{code}`. |
| `title` | `string` | Short, fixed summary of the problem type. |
| `status` | `integer` | The HTTP status code. |
| `detail` | `string` | Human-readable explanation of this occurrence. |
| `instance` | `string` | Path of the request, e.g. `/api/v1/lookup`. |
| `code` | `string` (open enum) | Stable machine-readable code (table below). Clients branch on this, not on `title` or `detail`. |
| `traceId` | `string` | Same value as the `X-Request-Id` header. |
| `errors` | `map<string,string[]> \| null` | Only for `invalid_request`: validation messages per request field or query parameter. `null` for all other codes. |

`rate_limited` and `queue_full` add the members described in 10.4.

| `code` | Status | `title` | When |
|---|---|---|---|
| `invalid_request` | 400 | Invalid request | Malformed JSON, missing or mistyped field, bad pagination cursor, body too large. Framework-level 405 and 415 errors also use this code with their own status. |
| `invalid_repository` | 400 | Invalid repository | `repository` cannot be normalized (2.3). |
| `invalid_ref` | 400 | Invalid ref | `ref`/`refType` cannot be normalized (3.3). |
| `unknown_model` | 400 | Unknown model | A check request names a model ID that this server does not have configured (6.7). The `detail` names it; `GET /api/v1/models` lists the configured models. |
| `unauthorized` | 401 | Unauthorized | Missing token where one is required, or invalid/expired/revoked token. |
| `forbidden` | 403 | Forbidden | Token lacks the required scope. |
| `anonymous_submission_disabled` | 403 | Anonymous submission disabled | Anonymous `POST /check-requests` while `anonymousSubmission = disabled`. |
| `challenge_required` | 403 | Proof of work required | Anonymous submission without `proof` while `anonymousSubmission = proof_of_work`. |
| `challenge_invalid` | 403 | Proof of work invalid | `proof` is wrong, expired or already used. |
| `not_found` | 404 | Not found | Unknown ID or route. |
| `conflict` | 409 | Conflict | The resource is in a state that does not allow the operation (admin operations only). |
| `unsupported_host` | 422 | Unsupported host | `repository` names a host that this server does not support. |
| `rate_limited` | 429 | Rate limit exceeded | A rate limit or quota is exhausted (10.4). |
| `internal_error` | 500 | Internal error | Unexpected server error. |
| `queue_full` | 503 | Queue full | The check queue is at capacity; includes `Retry-After`. |
| `checks_unavailable` | 503 | Checks unavailable | The server cannot run reviews (no LLM key configured for a requested model, or the worker is disabled) and the submission would create a new check. Lookups and existing reports are unaffected. |
| `service_unavailable` | 503 | Service unavailable | The API cannot serve requests (for example database down). |

Example:

```http
HTTP/1.1 400 Bad Request
Content-Type: application/problem+json
X-Request-Id: 7f3c2a9e41d84b0c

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

Note that problems of the *checked repository* (it does not exist, the ref is missing) are not HTTP errors. Submission does not contact the source host; such problems surface later as a `failed` check request (8.4).

### 10.4 Rate limits and quotas

Two buckets exist per caller. A token caller is identified by its token; an anonymous caller by its client IP address (IPv4 address, or IPv6 `/64` prefix, taken after trusted-proxy processing).

| Bucket | Consumed by | Window | Token default | Anonymous default |
|---|---|---|---|---|
| `read` | Every request to `/api/v1/*` (including `POST`), 1 unit each. Exempt: `GET /api/v1/info` and CORS preflight (`OPTIONS`) requests, which are never rate limited. | Fixed 60 seconds. | 120 per minute (per-token setting `readsPerMinute`). | 60 per minute per IP. |
| `checks` | Only `POST /api/v1/check-requests` with disposition `created`: one unit per model review the submission asks for (8.5), because every model review is a paid LLM request. A submission for the default model is 1 unit. | Fixed UTC calendar day (resets at 00:00:00Z). | 50 per day (per-token setting `checksPerDay`). | 3 per day per IP, plus a global cap of 50 per day shared by all anonymous callers. |

Response headers, on every `/api/v1` response (success or error) except the exempt requests above:

| Header | Value |
|---|---|
| `RateLimit-Limit` | The bucket's limit. |
| `RateLimit-Remaining` | Units left in the current window after this request. |
| `RateLimit-Reset` | Seconds until the window resets (integer). |

Which bucket the headers describe: `POST /api/v1/check-requests` reports the `checks` bucket; every other endpoint reports the `read` bucket. On a `429` the headers always describe the bucket that was exhausted (named in the body).

`429` behavior:

- Status `429`, code `rate_limited`, header `Retry-After: {seconds}`.
- Additional problem members: `bucket` (`enum(read, checks)`), `limit` (`integer`), `retryAfterSeconds` (`integer`), `resetAt` (`timestamp`).
- Clients MUST NOT retry before `Retry-After` has elapsed.
- A request rejected with `429` does not consume a unit. A submission that needs more units than remain is rejected as a whole.

```http
HTTP/1.1 429 Too Many Requests
Content-Type: application/problem+json
Retry-After: 50388
RateLimit-Limit: 50
RateLimit-Remaining: 0
RateLimit-Reset: 50388
X-Request-Id: 1b9d6f0a5c3e4721

{
  "type": "urn:repovouch:problem:rate_limited",
  "title": "Rate limit exceeded",
  "status": 429,
  "detail": "Check quota of 50 per day is exhausted. It resets at 2026-12-14T00:00:00Z.",
  "instance": "/api/v1/check-requests",
  "code": "rate_limited",
  "traceId": "1b9d6f0a5c3e4721",
  "errors": null,
  "bucket": "checks",
  "limit": 50,
  "retryAfterSeconds": 50388,
  "resetAt": "2026-12-14T00:00:00Z"
}
```

Queue capacity is a separate, global protection: when the number of `queued` requests reaches the operator's maximum, a submission that would be `created` is rejected with `503 queue_full`, a `Retry-After` header and the extra member `retryAfterSeconds`. A check request is one queue entry however many models it names.

### 10.5 Pagination

List endpoints use opaque cursors.

Query parameters:

| Parameter | Type | Default | Description |
|---|---|---|---|
| `limit` | integer, 1 to `maxPageSize` | `20` | Page size. Out-of-range values fail with `invalid_request`. |
| `cursor` | string | none | `nextCursor` of the previous page. Omit for the first page. Cursors are opaque and may expire; an unusable cursor fails with `invalid_request`. |

Response envelope `Page<T>`:

| Field | Type | Description |
|---|---|---|
| `items` | `T[]` | The page, in the endpoint's documented order. |
| `nextCursor` | `string \| null` | Pass as `cursor` to get the next page. `null` on the last page. |

There is no total count. Filters MUST be repeated unchanged on every page request.

### 10.6 Caching

| Response | `Cache-Control` |
|---|---|
| `GET /api/v1/info` | `public, max-age=300` |
| `GET /api/v1/reports/{reportId}` | `public, max-age=60` |
| Everything else | `no-store` |

---

## 11. Known limitations and future work

Limits of an LLM review, which every client should keep in mind:

- **It is a judgement, not a proof.** The reviewer can miss things and can be wrong in both directions. Two reviews of the same commit can differ, and so can two models; a majority of models can still be wrong.
- **Only the commit's own text files are reviewed.** Binaries, vendored and generated files, the dependencies the project downloads, git history and submodules are not (6.1, 6.2). Malicious code can hide there; the reviewer is asked to report code that uses files it could not see.
- **Very large repositories get a partial review** (6.3), and the report says so.

Out of scope for v1, listed so that all components make the same assumptions:

- **Reviewing over-budget repositories in batches.**
- **Additional hosts** (`gitlab`, `gitea` kinds) and self-hosted instances.
- **Running code in a sandbox**, dependency or vulnerability scanning, and typosquatting detection.
- **Live ref resolution during lookup.** Lookup answers from stored pointers only; staleness is handled by `refFreshnessSeconds`.
- **Abbreviated commit SHAs** and **refs embedded in URLs** (`/tree/{branch}`) are rejected or treated as names (2.3, 3.3).
- **Repository rename aliases.** Lookups by a repository's former name may not find its reports.
- **Fork-network commits.** GitHub can serve a commit that exists only in a fork through the parent repository's URL. v1 accepts any commit the host serves for the repository.
- **Private repositories**, per-user visibility and user accounts.
- **Feedback on reasons** ("this is wrong"), and suppressions.
- **Report expiry or deletion**, and webhooks or push notifications for completed checks.
