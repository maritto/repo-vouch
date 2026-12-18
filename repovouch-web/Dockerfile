# syntax=docker/dockerfile:1
#
# repovouch-web: Angular static site served by nginx, which also reverse-proxies /api/ to
# repovouch-api (api-web.md sections 6.1 and 9). One image works for every deployment and fork;
# configure it with environment variables at run time:
#
#   REPOVOUCH_API_BASE_URL         default /api/v1 (written to /config.json as apiBaseUrl)
#   REPOVOUCH_API_UPSTREAM         e.g. http://api:8080 (enables the same-origin proxy)
#   REPOVOUCH_WEB_API_TOKEN        optional, proxied token mode for private instances
#   REPOVOUCH_WEB_TRUSTED_PROXIES  optional, IPs/CIDRs of a TLS terminator in front of this container
#   REPOVOUCH_MCP_UPSTREAM         optional, e.g. http://mcp:8765 (proxies /mcp to a remote repovouch-mcp)

# ---- build ---------------------------------------------------------------------------------
FROM node:24-alpine AS build
WORKDIR /src
ENV PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD=1 \
    NG_CLI_ANALYTICS=false \
    CI=true
COPY package.json package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY . .
RUN npx ng build --configuration production

# ---- runtime -------------------------------------------------------------------------------
FROM nginx:1.30-alpine
LABEL org.opencontainers.image.title="repovouch-web" \
      org.opencontainers.image.description="RepoVouch public website (Angular) with API reverse proxy" \
      org.opencontainers.image.licenses="Unlicense"

RUN rm -f /etc/nginx/conf.d/default.conf /usr/share/nginx/html/*
COPY docker/nginx/default.conf /etc/nginx/conf.d/default.conf
COPY docker/40-repovouch-web.sh /docker-entrypoint.d/40-repovouch-web.sh
# Normalise line endings (the repository may be checked out on Windows) and make it executable.
RUN sed -i 's/\r$//' /docker-entrypoint.d/40-repovouch-web.sh /etc/nginx/conf.d/default.conf \
 && chmod 755 /docker-entrypoint.d/40-repovouch-web.sh \
 && mkdir -p /etc/nginx/repovouch

COPY --from=build /src/dist/repovouch-web/browser /usr/share/nginx/html

ENV REPOVOUCH_API_BASE_URL=/api/v1
EXPOSE 80
HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
  CMD wget -q --spider http://127.0.0.1/index.html || exit 1
