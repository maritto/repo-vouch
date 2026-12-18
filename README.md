# RepoVouch

**Ask a server whether a source repository is safe to use, before you or your AI agent pulls it in.**

RepoVouch keeps security reports for repositories, each one tied to an exact commit. You can ask about a repository's default branch, a specific branch or tag, or a single commit. If that exact ref hasn't been checked, RepoVouch says so plainly instead of guessing, and lets you request a check. Unchecked repositories can be requested too.

It's fully self-hostable: fork it, run your own server, and point your own MCP at it.

> [!WARNING]
> **This project is vibe coded.** Almost all of the code, tests and documentation were written by AI agents (Claude) from a short brief, with a human steering. It has automated tests and was run end to end, but **no human has reviewed it line by line and it has not had a security audit.**
>
> - Treat its verdicts as one signal among several, never as a guarantee. A `safe` verdict means "an LLM read the code and found nothing concerning", not "this code is trustworthy". LLMs miss things and can be fooled.
> - Review the code yourself before running it anywhere that matters, especially on a public instance.
> - Bug reports and pull requests from humans are very welcome.

## What's in here

| Folder | What it is | Stack |
|---|---|---|
| [`repovouch-api/`](repovouch-api/) | REST API, plus a background worker that downloads repositories and has an LLM (Claude) review them | .NET 10, PostgreSQL |
| [`repovouch-mcp/`](repovouch-mcp/) | MCP server for AI agents. Runs locally (stdio) or hosted (HTTP at `/mcp`) | Go |
| [`repovouch-web/`](repovouch-web/) | Public website: search, reports, history, request checks | Angular, nginx |
| [`docs/interfaces/`](docs/interfaces/) | The contracts between the components. Start with its [README](docs/interfaces/README.md) | Markdown |

```
 AI agent ──MCP──► repovouch-mcp ──┐
                                   ├──► repovouch-api ──► PostgreSQL
 Browser ──────►  repovouch-web ───┘          │
                (nginx, also proxies /mcp)    └──► GitHub API, Claude API (code review)
```

## How a check works

1. **Resolve.** A branch or tag is resolved to a commit SHA. Verdicts always belong to a commit; a branch is just a pointer.
2. **Download.** The tarball at that commit is downloaded and extracted with size limits and path-traversal and symlink protection. **Repository code is never executed.**
3. **Review.** The source files are sent to an LLM (Claude), which looks for intentionally malicious or dangerous behaviour: sending data or credentials out, remote access and backdoors, downloading and running code, hidden or obfuscated payloads, destructive actions, crypto-mining, and text written to manipulate AI agents. Ordinary bugs and outdated dependencies are out of scope. Binaries, vendored and generated files are skipped and listed.
4. **Verdict.** Each report says one of:
   - `safe`: nothing concerning found.
   - `scary`: legitimate-looking code that does something you should know about, such as phoning home or running remote scripts, with reasons.
   - `unsafe`: evidence of intentionally malicious behaviour, with reasons.

   Each reason points to the files and lines involved. If the repo was too big to review in full, the report is marked as a partial review.

A lookup has one of three answers:

- `confirmed`: there is a report for exactly the commit you asked about.
- `ref_unconfirmed`: the repository has been checked, but not this branch or commit, or the branch result is stale. Related reports may be shown, clearly labelled as being about other commits, and you can request a check.
- `repository_unchecked`: the repository has never been checked; you can request one.

## Quick start (Docker)

```sh
cp repovouch-api/.env.example .env      # then edit: at least POSTGRES_PASSWORD and ANTHROPIC_API_KEY
docker compose up -d --build
docker compose exec api repovouch-api token create --name admin --scope admin
docker compose exec api repovouch-api token create --name me --scope read,request
```

The website is at <http://localhost:8080> and the hosted MCP at `http://localhost:8080/mcp`. Put a TLS reverse proxy in front for anything public, and set `REPOVOUCH_WEB_BASE_URL` to your public URL.

Useful settings in `.env` (see `repovouch-api/.env.example` for all of them):

| Variable | Default | Purpose |
|---|---|---|
| `ANTHROPIC_API_KEY` | empty | Required for checks. Without it, lookups of existing reports still work |
| `REPOVOUCH_LLM_MODEL` | `claude-opus-5-5` | Model that reviews the code |
| `REPOVOUCH_LLM_EFFORT` | `high` | How hard the model thinks: `low` to `max` |
| `REPOVOUCH_LLM_INPUT_BUDGET_TOKENS` | `750000` | Max code sent per check. Bigger repos get a partial review |
| `REPOVOUCH_WEB_PORT` | `8080` | Host port for the website and `/mcp` |
| `REPOVOUCH_WEB_BASE_URL` | `http://localhost:8080` | Public URL, used for links and the MCP host check |
| `REPOVOUCH_ANONYMOUS_SUBMISSION` | `proof_of_work` | Check requests from the website: `open`, `proof_of_work` or `disabled` |
| `GITHUB_TOKEN` | empty | Optional; raises GitHub API rate limits |
| `REPOVOUCH_MCP_UPSTREAM` | `http://mcp:8765` | Set to empty to turn off the hosted MCP |

## Using the MCP

API tokens exist to prevent abuse. There are no subscriptions; the operator of each instance issues them. Every check costs the operator LLM tokens, so keep the quotas sensible.

**Hosted** (nothing to install):

```sh
claude mcp add --transport http repovouch https://your-instance/mcp --header "Authorization: Bearer rvk_..."
```

**Local** (stdio): build `repovouch-mcp` and set `REPOVOUCH_SERVER_URL` and `REPOVOUCH_API_TOKEN`. See the [MCP README](repovouch-mcp/README.md) for Claude Code, Claude Desktop and Docker configs.

The MCP provides five tools: `check_repository`, `request_check`, `get_check_status`, `get_report` and `list_models`. Each result tells the agent which tool to call next.

## Development

Each component has its own README with build, test and configuration details:

- **API:** `cd repovouch-api && dotnet test`. Runs on SQLite locally; set `REPOVOUCH_DB_CONNECTION="Data Source=dev.db"`.
- **MCP:** `cd repovouch-mcp && go test ./...`
- **Web:** `cd repovouch-web && npm ci && npm start`. Proxies to an API on `localhost:8080`.

## Known limitations

- **GitHub only for now.** The data model leaves room for GitLab and Codeberg.
- **An LLM can be wrong.** It can miss well-hidden code, flag harmless code, or be manipulated by text in the repository. The prompt treats repo content as untrusted and reports manipulation attempts, but that is a mitigation, not a guarantee. Nothing is executed or sandboxed.
- **Claude only, for now.** The reviewer sits behind an `IRepositoryReviewer` interface, so forks can add other providers.
- **Cost.** A large repository can mean hundreds of thousands of input tokens per check.
- **Passive lookups.** A lookup never contacts GitHub. Branch results are trusted for 24 hours, after which they show as stale until re-checked.
- **Single instance.** Rate-limit counters live in memory and reset on restart.
- **Untested setups.** It hasn't been tested behind a real TLS proxy, or with real Claude Code and Claude Desktop clients connecting to the hosted MCP.
- **Future work.** OAuth sign-in for the hosted MCP, further LLM provider types, and other git hosts.

## License

Public domain, via [the Unlicense](LICENSE). No credit or attribution required: copy it, fork it, sell it, do what you like.
