# repovouch-web

The public website of [RepoVouch](../docs/interfaces/README.md): look up whether a source repository is safe to use, optionally pinned to a branch, tag or commit; see the AI review (`safe`, `scary` or `unsafe`, with a summary and reasons); request a check when a ref has not been confirmed; follow the check until it completes.

It is a static Angular single-page application. It has no backend of its own and calls `repovouch-api` anonymously (no token, no cookies). The container serves the site with nginx and, optionally, reverse-proxies `/api/` to the API so that website and API share one origin.

The contract this app implements is [`docs/interfaces/api-web.md`](../docs/interfaces/api-web.md) (with [`shared-model.md`](../docs/interfaces/shared-model.md) and [`mcp-api.md`](../docs/interfaces/mcp-api.md)).

## Pages and routes

| Route | Page |
|---|---|
| `/` | Search (repository URL or `owner/name`, optional branch/tag/commit and ref type) and the feed of recent checks, filterable by verdict |
| `/repo/{host}/{owner}/{name}?ref=&refType=` | Lookup result (`confirmed` shows the full report; `ref_unconfirmed`, `repository_unchecked`), "Request check", live status of a pending request, history of checks |
| `/reports/{reportId}` | Report: verdict and summary, reasons (category, explanation, links to the files), coverage and skipped files, reviewer model and engine version |
| `/requests/{requestId}` | Check request status, polled until completed or failed (shareable) |
| `/about` | Instance information from `GET /api/v1/info`: how repositories are reviewed, reviewer model, limits, versions, operator contact |

All routes work as deep links (the web server falls back to `index.html`).

## Development

Requirements: Node.js 24, npm 11.

```bash
npm ci
npm start            # ng serve on http://localhost:4200
```

`ng serve` uses [`proxy.conf.json`](proxy.conf.json), which forwards `/api`, `/healthz` and `/readyz` to a local `repovouch-api` on `http://localhost:8080`. Change the target there if your API runs elsewhere. In development `public/config.json` is served as is (`"apiBaseUrl": "/api/v1"`).

### Tests

Unit tests use Vitest through the Angular CLI.

```bash
npm run test:ci        # headless, Node + jsdom
npm run test:browser   # headless Chromium via Playwright (real Web Worker test included)
```

`test:browser` needs a Chromium-based browser. Playwright's own browsers are not downloaded by `npm ci`; either run `npx playwright install chromium` once, or point `CHROME_BIN` at an installed Chrome:

```bash
# Windows (Git Bash)
CHROME_BIN="C:/Program Files/Google/Chrome/Application/chrome.exe" npm run test:browser
```

### Build

```bash
npm run build          # production build into dist/repovouch-web/browser
```

## Configuration

The same build works for every deployment and every fork. At start the app fetches `config.json` from its own origin:

```json
{ "apiBaseUrl": "/api/v1" }
```

`apiBaseUrl` is the API base including `/api/v1`, relative (same origin, recommended) or absolute (`https://api.example.org/api/v1`, which requires CORS on the API, see `api-web.md` section 6.2). If the file is missing or invalid, the app falls back to `/api/v1`. Everything else (instance name, supported hosts, limits, submission mode, reviewer model, whether new checks are available) comes from `GET /api/v1/info`.

The container writes `config.json` and its nginx configuration at start from these environment variables:

| Variable | Default | Description |
|---|---|---|
| `REPOVOUCH_API_BASE_URL` | `/api/v1` | Written to `config.json` as `apiBaseUrl`. An absolute URL's origin is also added to the CSP `connect-src`. |
| `REPOVOUCH_API_UPSTREAM` | unset | e.g. `http://api:8080` (scheme, host, port; no path). Proxies `/api/`, `/healthz` and `/readyz` there. The client address is sent in `X-Forwarded-For`. The name is resolved at request time through Docker's DNS, so the web container starts even before the API, and survives API restarts. When unset, `/api/` answers `503 service_unavailable`. |
| `REPOVOUCH_WEB_API_TOKEN` | unset | Proxied token mode for private instances (`api-web.md` 2.1): the proxy adds `Authorization: Bearer <token>` to forwarded `/api/` requests that carry no `Authorization` header of their own. The token never reaches the browser and is never attached to `/api/v1/admin/*`. Requires `REPOVOUCH_API_UPSTREAM`. Use a token with scopes `read` and `request` only. |
| `REPOVOUCH_WEB_TRUSTED_PROXIES` | unset | Extension (not in the contract): comma-separated IPs/CIDRs of a TLS terminator or load balancer in front of this container. Their `X-Forwarded-For` is used to find the real client address, which is then forwarded to the API. Without it, the direct peer address is forwarded and any client-supplied `X-Forwarded-For` is discarded. |
| `REPOVOUCH_MCP_UPSTREAM` | unset | Remote MCP (`mcp-api.md` section 10), e.g. `http://mcp:8765`: proxies `/mcp` to a `repovouch-mcp` running in passthrough mode. The client's own `Authorization` header is forwarded as-is; `REPOVOUCH_WEB_API_TOKEN` is **never** added on `/mcp`. Streaming-friendly: no response buffering or gzip (server-sent events), 300 s read timeout, 1 MiB bodies, all MCP headers (`Accept`, `Mcp-Session-Id`, `Mcp-Protocol-Version`, `Last-Event-ID`) passed through, and the client's `Host` forwarded for the MCP's host check. When unset, `/mcp` answers `404`. |

The API must trust this container as a proxy (`REPOVOUCH_TRUSTED_PROXIES` on the API) so that per-IP rate limits apply to the real client.

### Remote MCP clients

With `REPOVOUCH_MCP_UPSTREAM` set, users connect their MCP client to the site's `/mcp` with their own API token:

```sh
claude mcp add --transport http repovouch https://repovouch.example.org/mcp --header "Authorization: Bearer rvk_..."
```

or in a project `.mcp.json`:

```json
{
  "mcpServers": {
    "repovouch": {
      "type": "http",
      "url": "https://repovouch.example.org/mcp",
      "headers": { "Authorization": "Bearer ${REPOVOUCH_API_TOKEN}" }
    }
  }
}
```

Claude Desktop and other hosts that only launch local processes can bridge with `npx -y mcp-remote https://repovouch.example.org/mcp --header "Authorization:${REPOVOUCH_AUTH_HEADER}"` (see `repovouch-mcp/README.md`). A request without a token gets `401` with `WWW-Authenticate: Bearer` from the MCP.

## Deployment

### Docker

```bash
docker build -t repovouch/web:1 .
docker run -p 8080:80 -e REPOVOUCH_API_UPSTREAM=http://api:8080 repovouch/web:1
```

The image is multi-stage: Node 24 builds the app, `nginx:1.30-alpine` serves it on port 80. It sets a strict Content-Security-Policy (no inline scripts; the proof-of-work Web Worker is same-origin), long-lived caching for content-hashed assets and `no-cache` for `index.html` and `config.json`. Put TLS termination in front of it.

With Docker Compose (sketch from `docs/interfaces/README.md`):

```yaml
services:
  web:
    build: ./repovouch-web
    depends_on: [api]
    environment:
      REPOVOUCH_API_UPSTREAM: "http://api:8080"
    ports:
      - "8080:80"
```

### Other hosting

`dist/repovouch-web/browser` is a plain static site. Any web server works if it:

1. falls back to `index.html` for unknown paths (client-side routes such as `/repo/github.com/acme/chart.js`),
2. serves `config.json` with `Cache-Control: no-cache` (edit it to point at your API),
3. either proxies `/api/` to the API with `X-Forwarded-For`, or uses an absolute `apiBaseUrl` with CORS enabled on the API.

## Behaviour notes

- The API alone parses repository and ref input; the site sends what the user typed (trimmed).
- A verdict is only shown for the exact commit it belongs to. When a ref is not confirmed, the page says so in a neutral style and shows related reports in a separate, clearly labelled block about other commits.
- Verdict badges are green "Safe", amber "Scary" and red "Unsafe", each with its own glyph and shape and always with its text label. A partial review is labelled next to the badge everywhere, also in lists.
- The review text (`summary`, reason `title` and `explanation`) is written by an LLM that read a possibly hostile repository. It, and every path or name from a repository, is rendered as plain text only: no HTML, no Markdown, no auto-linked URLs. Only a reason location's `url` (and the repository URL) becomes a link, and only if it is `http(s)`, with `rel="noopener noreferrer nofollow"`.
- A report is marked outdated when it is superseded (`isLatest = false`) or was made with another `engineVersion` than the server's, with a link to a fresh lookup of its commit. A different reviewer model is named in the provenance line but does not make a report outdated, because the API decides currency by `engineVersion` only.
- When `/info` says `review.available = false`, or a submission returns `503 checks_unavailable`, "Request check" is replaced by "This instance cannot run new checks at the moment." A failed check with `review_declined` says that the AI reviewer declined and that this is not a verdict.
- Proof of work (`anonymousSubmission = proof_of_work`) is solved in a Web Worker (synchronous SHA-256 with a precomputed midstate; difficulty 18 typically takes well under a second). If the worker cannot start, the solver runs in small slices on the main thread.
- Request status polling honours `pollAfterSeconds`, pauses while the tab is hidden, and waits `Retry-After` on `429`.
- Light and dark themes follow the system setting; the header button switches between auto, light and dark (stored in `localStorage` when available).

## License

Public domain (Unlicense), see [LICENSE](LICENSE). No attribution required.
