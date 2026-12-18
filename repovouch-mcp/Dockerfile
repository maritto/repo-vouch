# syntax=docker/dockerfile:1
#
# repovouch-mcp container image.
#
# stdio (default): docker run -i --rm -e REPOVOUCH_SERVER_URL -e REPOVOUCH_API_TOKEN repovouch/mcp
# streamable HTTP: docker run --rm -p 127.0.0.1:8765:8765 \
#                    -e REPOVOUCH_TRANSPORT=http -e REPOVOUCH_HTTP_ADDR=0.0.0.0:8765 \
#                    -e REPOVOUCH_SERVER_URL -e REPOVOUCH_API_TOKEN repovouch/mcp
# remote (hosted, each client sends its own token; see docker-compose.yml at the repository root):
#                  docker run --rm -e REPOVOUCH_TRANSPORT=http -e REPOVOUCH_HTTP_ADDR=0.0.0.0:8765 \
#                    -e REPOVOUCH_MCP_AUTH=passthrough -e REPOVOUCH_MCP_PUBLIC_URL=https://repovouch.example.org/mcp \
#                    -e REPOVOUCH_SERVER_URL repovouch/mcp

FROM golang:1.27-alpine AS build
WORKDIR /src
COPY go.mod go.sum ./
RUN go mod download
COPY . .
ARG VERSION=1.0.0
RUN CGO_ENABLED=0 go build -trimpath \
      -ldflags "-s -w -X github.com/repovouch/repovouch-mcp/internal/version.Version=${VERSION}" \
      -o /out/repovouch-mcp ./cmd/repovouch-mcp

FROM gcr.io/distroless/static-debian12:nonroot
COPY --from=build /out/repovouch-mcp /usr/local/bin/repovouch-mcp
USER nonroot:nonroot
EXPOSE 8765
ENTRYPOINT ["/usr/local/bin/repovouch-mcp"]
