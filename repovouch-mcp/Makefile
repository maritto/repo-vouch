# Build helpers for repovouch-mcp. Requires Go (see go.mod for the minimum version).

VERSION ?= 1.0.0
BINARY  ?= repovouch-mcp
PKG     := github.com/repovouch/repovouch-mcp
LDFLAGS := -s -w -X $(PKG)/internal/version.Version=$(VERSION)
GO      ?= go

.PHONY: all build test vet fmt fmt-check tidy docker clean

all: fmt-check vet test build

build:
	CGO_ENABLED=0 $(GO) build -trimpath -ldflags "$(LDFLAGS)" -o bin/$(BINARY) ./cmd/repovouch-mcp

test:
	$(GO) test ./...

vet:
	$(GO) vet ./...

fmt:
	gofmt -w .

fmt-check:
	@out="$$(gofmt -l .)"; if [ -n "$$out" ]; then echo "gofmt needed:"; echo "$$out"; exit 1; fi

tidy:
	$(GO) mod tidy

docker:
	docker build --build-arg VERSION=$(VERSION) -t repovouch/mcp:$(VERSION) .

clean:
	rm -rf bin
