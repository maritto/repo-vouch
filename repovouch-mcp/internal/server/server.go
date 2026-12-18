// Package server wires the RepoVouch tools into an MCP server using the
// official Go SDK (github.com/modelcontextprotocol/go-sdk) and runs it over
// stdio or streamable HTTP (mcp-api.md sections 2, 8.1 and 10).
package server

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"net"
	"net/http"
	"strings"
	"time"

	"github.com/modelcontextprotocol/go-sdk/auth"
	"github.com/modelcontextprotocol/go-sdk/mcp"

	"github.com/repovouch/repovouch-mcp/internal/api"
	"github.com/repovouch/repovouch-mcp/internal/config"
	"github.com/repovouch/repovouch-mcp/internal/tools"
	"github.com/repovouch/repovouch-mcp/internal/version"
)

// MCPPath is the streamable HTTP endpoint path (mcp-api.md section 2).
const MCPPath = "/mcp"

// HealthPath answers 200 without authentication, for container and reverse
// proxy health checks. It makes no API call.
const HealthPath = "/healthz"

const (
	// MaxRequestBodyBytes bounds MCP request bodies. Tool arguments are a few
	// hundred bytes; 1 MiB leaves ample room for batches.
	MaxRequestBodyBytes = 1 << 20
	// bodyReadTimeout bounds reading one request body (slow-client defense).
	bodyReadTimeout = 30 * time.Second
	// maxWaitSeconds is the largest waitSeconds a tool accepts (mcp-api.md 9.2).
	maxWaitSeconds = 60
	// bearerRealm is sent in WWW-Authenticate challenges.
	bearerRealm = "repovouch"
	// tokenExtraKey carries the client's token in auth.TokenInfo.Extra for
	// the duration of one HTTP request.
	tokenExtraKey = "repovouch.token"
)

// New returns an MCP server exposing the five RepoVouch tools, with the
// tools capability only (mcp-api.md 8.1). logger receives the SDK's own
// logs; nil discards them.
func New(svc *tools.Service, logger *slog.Logger) *mcp.Server {
	s := mcp.NewServer(
		&mcp.Implementation{Name: "repovouch", Title: "RepoVouch", Version: version.Version},
		&mcp.ServerOptions{
			Instructions: tools.Instructions,
			Logger:       logger,
			// Explicit capabilities: without them the SDK also advertises
			// "logging". The tool list never changes, so no listChanged.
			Capabilities: &mcp.ServerCapabilities{Tools: &mcp.ToolCapabilities{}},
		},
	)
	for _, d := range svc.Definitions() {
		s.AddTool(toSDKTool(d), toSDKHandler(d))
	}
	return s
}

func toSDKTool(d tools.Definition) *mcp.Tool {
	open := d.Annotations.OpenWorldHint
	return &mcp.Tool{
		Name:         d.Name,
		Description:  d.Description,
		InputSchema:  d.InputSchema,
		OutputSchema: d.OutputSchema,
		Annotations: &mcp.ToolAnnotations{
			Title:           d.Annotations.Title,
			ReadOnlyHint:    d.Annotations.ReadOnlyHint,
			DestructiveHint: d.Annotations.DestructiveHint,
			IdempotentHint:  d.Annotations.IdempotentHint,
			OpenWorldHint:   &open,
		},
	}
}

// toSDKHandler adapts a tool to the SDK's raw handler. Tool failures are
// reported in the result (isError, one text block, no structuredContent;
// mcp-api.md 8.5), never as protocol errors.
//
// In passthrough mode the HTTP request that carries the tool call also
// carries the client's token (put into TokenInfo by requireClientToken); it
// is attached to the context so that every API call of this tool call uses
// exactly that token.
func toSDKHandler(d tools.Definition) mcp.ToolHandler {
	return func(ctx context.Context, req *mcp.CallToolRequest) (*mcp.CallToolResult, error) {
		var args []byte
		if req != nil && req.Params != nil {
			args = req.Params.Arguments
		}
		if tok := requestToken(req); tok != "" {
			ctx = api.WithToken(ctx, tok)
		}
		r := d.Handler(ctx, args)
		res := &mcp.CallToolResult{
			Content: []mcp.Content{&mcp.TextContent{Text: r.Text}},
			IsError: r.IsError,
		}
		if !r.IsError {
			res.StructuredContent = r.Structured
		}
		return res, nil
	}
}

func requestToken(req *mcp.CallToolRequest) string {
	if req == nil || req.Extra == nil || req.Extra.TokenInfo == nil {
		return ""
	}
	tok, _ := req.Extra.TokenInfo.Extra[tokenExtraKey].(string)
	return tok
}

// RunStdio serves MCP over stdin/stdout until the client disconnects or ctx
// is cancelled.
func RunStdio(ctx context.Context, s *mcp.Server) error {
	return s.Run(ctx, &mcp.StdioTransport{})
}

// HTTPHandler returns the HTTP handler of the streamable HTTP transport:
// /mcp (MCP), /healthz, and 404 for everything else.
//
// Layers on /mcp, outermost first:
//  1. Host check against cfg.AllowedHosts (DNS-rebinding protection that
//     also works behind a reverse proxy on a real domain). Without an
//     allow-list, the SDK's loopback-only protection applies instead.
//  2. Cross-origin protection (Sec-Fetch-Site/Origin): a web page cannot
//     drive the MCP. Non-browser MCP clients send neither header.
//  3. Request body: at most MaxRequestBodyBytes, read within bodyReadTimeout.
//  4. Passthrough mode only: "Authorization: Bearer rvk_..." is required
//     (401 with WWW-Authenticate otherwise) and the handler is stateless.
//     Fixed mode keeps the stateful handler and the configured token.
func HTTPHandler(s *mcp.Server, cfg config.Config, logger *slog.Logger) http.Handler {
	passthrough := cfg.Auth == config.AuthPassthrough
	var h http.Handler = mcp.NewStreamableHTTPHandler(func(*http.Request) *mcp.Server { return s }, &mcp.StreamableHTTPOptions{
		Logger: logger,
		// Passthrough is stateless: no Mcp-Session-Id, no server-side session
		// map, nothing kept per client or per token between requests. Every
		// POST is authenticated on its own, so one client can never act on
		// another's session. The five tools need no server-to-client
		// requests, so nothing is lost (GET and DELETE answer 405).
		Stateless:           passthrough,
		MaxRequestBodyBytes: MaxRequestBodyBytes,
		// An explicit allow-list (layer 1) replaces the SDK's check, which
		// would reject a reverse proxy on loopback that forwards the public
		// Host header.
		DisableLocalhostProtection: len(cfg.AllowedHosts) > 0,
	})
	if passthrough {
		h = auth.RequireBearerToken(verifyToken, &auth.RequireBearerTokenOptions{AllowMissingExpiration: true})(h)
		h = requireClientToken(h)
	}
	h = limitBody(h)
	h = http.NewCrossOriginProtection().Handler(h)
	if len(cfg.AllowedHosts) > 0 {
		h = allowHosts(cfg.AllowedHosts, h)
	}

	mux := http.NewServeMux()
	mux.Handle(MCPPath, h)
	mux.HandleFunc(HealthPath, func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "text/plain; charset=utf-8")
		_, _ = io.WriteString(w, "ok\n")
	})
	mux.HandleFunc("/", func(w http.ResponseWriter, r *http.Request) {
		http.Error(w, "repovouch-mcp: the MCP endpoint is "+MCPPath, http.StatusNotFound)
	})
	return mux
}

// requireClientToken rejects requests without a well-formed bearer token
// before any MCP processing (RFC 6750 section 3). Whether the token exists,
// is active and has the right scopes is decided by the API on each call.
func requireClientToken(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		fields := strings.Fields(r.Header.Get("Authorization"))
		switch {
		case len(fields) == 0:
			unauthorized(w, `Bearer realm="`+bearerRealm+`"`,
				"repovouch-mcp: this MCP server requires your RepoVouch API token: send \"Authorization: Bearer rvk_...\"")
		case len(fields) != 2 || !strings.EqualFold(fields[0], "Bearer") || !config.IsTokenFormat(fields[1]):
			// Never echo the header value.
			unauthorized(w, `Bearer realm="`+bearerRealm+`", error="invalid_token", error_description="expected a RepoVouch API token (rvk_...)"`,
				"repovouch-mcp: malformed Authorization header: expected \"Bearer rvk_\" followed by 43 base64url characters")
		default:
			next.ServeHTTP(w, r)
		}
	})
}

func unauthorized(w http.ResponseWriter, challenge, msg string) {
	w.Header().Set("WWW-Authenticate", challenge)
	http.Error(w, msg, http.StatusUnauthorized)
}

// verifyToken turns an already format-checked token into the SDK's
// TokenInfo. UserID is a hash of the token, never the token itself: should
// the handler ever be stateful, the SDK binds each session to it and rejects
// requests on that session with a different token (403).
func verifyToken(_ context.Context, token string, _ *http.Request) (*auth.TokenInfo, error) {
	if !config.IsTokenFormat(token) {
		return nil, auth.ErrInvalidToken
	}
	return &auth.TokenInfo{UserID: TokenFingerprint(token), Extra: map[string]any{tokenExtraKey: token}}, nil
}

// TokenFingerprint is a non-reversible identifier of a token, safe to keep
// in memory and to compare. It is not logged either.
func TokenFingerprint(token string) string {
	sum := sha256.Sum256([]byte(token))
	return "sha256:" + hex.EncodeToString(sum[:])
}

// limitBody reads the request body up front, bounded in size and time, then
// clears the read deadline so that long tool calls (waitSeconds) and SSE
// streams are not cut by it.
func limitBody(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Body == nil || r.Body == http.NoBody {
			next.ServeHTTP(w, r)
			return
		}
		rc := http.NewResponseController(w)
		_ = rc.SetReadDeadline(time.Now().Add(bodyReadTimeout))
		body, err := io.ReadAll(http.MaxBytesReader(w, r.Body, MaxRequestBodyBytes))
		_ = rc.SetReadDeadline(time.Time{})
		if err != nil {
			var mbe *http.MaxBytesError
			if errors.As(err, &mbe) {
				http.Error(w, fmt.Sprintf("request body exceeds %d bytes", mbe.Limit), http.StatusRequestEntityTooLarge)
				return
			}
			http.Error(w, "could not read the request body", http.StatusBadRequest)
			return
		}
		r.Body = io.NopCloser(bytes.NewReader(body))
		next.ServeHTTP(w, r)
	})
}

// allowHosts accepts only requests whose Host header is in allowed. An entry
// with a port must match exactly; an entry without one matches that host on
// any port (reverse proxies often change or drop the port).
func allowHosts(allowed []string, next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if !HostAllowed(allowed, r.Host) {
			http.Error(w, "Forbidden: this MCP server does not serve this host name", http.StatusForbidden)
			return
		}
		next.ServeHTTP(w, r)
	})
}

// HostAllowed reports whether the Host header value host matches allowed.
func HostAllowed(allowed []string, host string) bool {
	host = strings.TrimSuffix(strings.ToLower(strings.TrimSpace(host)), ".")
	if host == "" {
		return false
	}
	name := host
	if h, _, err := net.SplitHostPort(host); err == nil {
		name = h
	}
	name = strings.Trim(name, "[]")
	for _, a := range allowed {
		if _, _, err := net.SplitHostPort(a); err == nil {
			if a == host {
				return true
			}
			continue
		}
		if strings.Trim(a, "[]") == name {
			return true
		}
	}
	return false
}

// isLoopbackAddr reports whether a listen address binds loopback only.
func isLoopbackAddr(addr string) bool {
	host, _, _ := net.SplitHostPort(addr)
	ip := net.ParseIP(host)
	return config.IsLoopbackHost(host) || (ip != nil && ip.IsLoopback())
}

// maxCallDuration bounds one passthrough request: the longest tool wait plus
// the initial call and a final poll, each with retries (mcp-api.md 3), plus
// slack.
func maxCallDuration(apiTimeout time.Duration) time.Duration {
	return maxWaitSeconds*time.Second + 3*(apiTimeout+4*time.Second) + 30*time.Second
}

// RunHTTP serves MCP streamable HTTP on cfg.HTTPAddr at /mcp.
//
// In fixed mode the server is single-tenant: every client uses the configured
// token, so a non-loopback listen address is warned about. In passthrough
// mode every request brings its own token (mcp-api.md 10), so binding
// 0.0.0.0 inside a container behind a reverse proxy is the normal setup.
func RunHTTP(ctx context.Context, s *mcp.Server, cfg config.Config, logger *slog.Logger) error {
	passthrough := cfg.Auth == config.AuthPassthrough
	if !passthrough && !isLoopbackAddr(cfg.HTTPAddr) {
		logger.Warn("streamable HTTP transport in fixed auth mode is listening on a non-loopback address; anyone who can reach it can use the configured RepoVouch token (use "+config.EnvMCPAuth+"=passthrough for a shared server)",
			"addr", cfg.HTTPAddr)
	}

	srv := &http.Server{
		Addr:              cfg.HTTPAddr,
		Handler:           HTTPHandler(s, cfg, logger),
		ReadHeaderTimeout: 10 * time.Second,
		IdleTimeout:       120 * time.Second,
		MaxHeaderBytes:    32 << 10,
	}
	if passthrough {
		// Stateless: no long-lived streams, so every response has a bound.
		srv.WriteTimeout = maxCallDuration(cfg.HTTPTimeout)
	}
	ln, err := net.Listen("tcp", cfg.HTTPAddr)
	if err != nil {
		return fmt.Errorf("listen on %s: %w", cfg.HTTPAddr, err)
	}
	attrs := []any{"url", "http://" + ln.Addr().String() + MCPPath, "auth", cfg.Auth}
	if cfg.PublicURL != "" {
		attrs = append(attrs, "publicUrl", cfg.PublicURL)
	}
	if len(cfg.AllowedHosts) > 0 {
		attrs = append(attrs, "allowedHosts", strings.Join(cfg.AllowedHosts, ","))
	}
	logger.Info("serving MCP over streamable HTTP", attrs...)

	errCh := make(chan error, 1)
	go func() { errCh <- srv.Serve(ln) }()
	select {
	case err := <-errCh:
		if errors.Is(err, http.ErrServerClosed) {
			return nil
		}
		return err
	case <-ctx.Done():
		shutdownCtx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		_ = srv.Shutdown(shutdownCtx)
		return nil
	}
}
