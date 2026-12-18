# repovouch-api: REST API + check worker (one process). Listens on 8080.
#
#   docker build -t repovouch/api:1 .
#   docker run --rm -p 8080:8080 -e REPOVOUCH_DB_CONNECTION="Host=...;Database=repovouch;Username=...;Password=..." repovouch/api:1
#
# The same image is the operator CLI:  docker compose exec api repovouch-api token create --name ops-admin --scope admin

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/RepoVouch.Core/RepoVouch.Core.csproj src/RepoVouch.Core/
COPY src/RepoVouch.Infrastructure/RepoVouch.Infrastructure.csproj src/RepoVouch.Infrastructure/
COPY src/RepoVouch.Api/RepoVouch.Api.csproj src/RepoVouch.Api/
RUN dotnet restore src/RepoVouch.Api/RepoVouch.Api.csproj
COPY src/ src/
RUN dotnet publish src/RepoVouch.Api/RepoVouch.Api.csproj -c Release -o /app --no-restore -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
# curl is used by the container health check only.
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app ./
RUN printf '#!/bin/sh\nexec dotnet /app/repovouch-api.dll "$@"\n' > /usr/local/bin/repovouch-api \
    && chmod 0755 /usr/local/bin/repovouch-api

ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_NOLOGO=1 \
    TMPDIR=/tmp
EXPOSE 8080

# Snapshots are extracted under /tmp as an unprivileged user; nothing from a reviewed repository is ever executed.
USER $APP_UID

HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD curl -fsS http://localhost:8080/readyz || exit 1

ENTRYPOINT ["repovouch-api"]
