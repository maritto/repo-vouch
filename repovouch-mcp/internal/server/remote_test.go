package server_test

import (
	"context"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/modelcontextprotocol/go-sdk/mcp"

	"github.com/repovouch/repovouch-mcp/internal/api"
	"github.com/repovouch/repovouch-mcp/internal/apitest"
	"github.com/repovouch/repovouch-mcp/internal/config"
	"github.com/repovouch/repovouch-mcp/internal/server"
	"github.com/repovouch/repovouch-mcp/internal/tools"
)

const (
	tokenA = apitest.Token
	tokenB = "rvk_BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB"
)

const initializeBody = `{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"raw","version":"0"}}}`

// newMCP starts the streamable HTTP handler of cfg in front of apiURL, the
// way main wires it.
func newMCP(t *testing.T, apiURL string, cfg config.Config, envToken string) *httptest.Server {
	t.Helper()
	passthrough := cfg.Auth == config.AuthPassthrough
	client, err := api.New(api.Options{ServerURL: apiURL, Token: envToken, RequireContextToken: passthrough, UserAgent: "t", RetryDelays: []time.Duration{}})
	if err != nil {
		t.Fatal(err)
	}
	svc := tools.NewService(client, nil)
	svc.Passthrough = passthrough
	hs := httptest.NewServer(server.HTTPHandler(server.New(svc, nil), cfg, nil))
	t.Cleanup(hs.Close)
	return hs
}

// bearer adds an Authorization header to every request of an MCP client.
type bearer struct {
	token string
	base  http.RoundTripper
}

func (b bearer) RoundTrip(r *http.Request) (*http.Response, error) {
	r = r.Clone(r.Context())
	r.Header.Set("Authorization", "Bearer "+b.token)
	return b.base.RoundTrip(r)
}

func connectHTTP(t *testing.T, endpoint, token string) *mcp.ClientSession {
	t.Helper()
	hc := &http.Client{Transport: http.DefaultTransport}
	if token != "" {
		hc.Transport = bearer{token: token, base: http.DefaultTransport}
	}
	c := mcp.NewClient(&mcp.Implementation{Name: "remote-client", Version: "0"}, nil)
	cs, err := c.Connect(context.Background(), &mcp.StreamableClientTransport{Endpoint: endpoint, HTTPClient: hc, MaxRetries: -1}, nil)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = cs.Close() })
	return cs
}

func rawPost(t *testing.T, target, body string, headers map[string]string) *http.Response {
	t.Helper()
	req, _ := http.NewRequest(http.MethodPost, target, strings.NewReader(body))
	req.Header.Set("Content-Type", "application/json")
	req.Header.Set("Accept", "application/json, text/event-stream")
	for k, v := range headers {
		if k == "Host" {
			req.Host = v
			continue
		}
		req.Header.Set(k, v)
	}
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { resp.Body.Close() })
	return resp
}

func passthroughCfg() config.Config {
	return config.Config{Transport: config.TransportHTTP, Auth: config.AuthPassthrough, HTTPTimeout: 5 * time.Second}
}

func TestPassthroughRejectsMissingOrMalformedToken(t *testing.T) {
	fake := apitest.NewServer(t)
	hs := newMCP(t, fake.URL, passthroughCfg(), "")

	cases := []struct {
		name, auth, wantChallenge string
	}{
		{"missing", "", `Bearer realm="repovouch"`},
		{"wrong scheme", "Basic " + tokenA, `error="invalid_token"`},
		{"not an rvk token", "Bearer abc.def.ghi", `error="invalid_token"`},
		{"too many fields", "Bearer " + tokenA + " extra", `error="invalid_token"`},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			h := map[string]string{}
			if tc.auth != "" {
				h["Authorization"] = tc.auth
			}
			resp := rawPost(t, hs.URL+server.MCPPath, initializeBody, h)
			body, _ := io.ReadAll(resp.Body)
			if resp.StatusCode != http.StatusUnauthorized {
				t.Fatalf("status = %d, body %s", resp.StatusCode, body)
			}
			ch := resp.Header.Get("WWW-Authenticate")
			if !strings.HasPrefix(ch, "Bearer ") || !strings.Contains(ch, tc.wantChallenge) {
				t.Errorf("WWW-Authenticate = %q", ch)
			}
			if strings.Contains(string(body), "abc.def") || strings.Contains(string(body), tokenA) {
				t.Errorf("response echoes the credential: %s", body)
			}
			if resp.Header.Get("Mcp-Session-Id") != "" {
				t.Errorf("no MCP processing expected before authentication")
			}
		})
	}
	// GET (standalone SSE) without token is rejected the same way.
	req, _ := http.NewRequest(http.MethodGet, hs.URL+server.MCPPath, nil)
	req.Header.Set("Accept", "text/event-stream")
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	resp.Body.Close()
	if resp.StatusCode != http.StatusUnauthorized || resp.Header.Get("WWW-Authenticate") == "" {
		t.Errorf("GET without token: %d %q", resp.StatusCode, resp.Header.Get("WWW-Authenticate"))
	}
	if n := len(fake.Requests()); n != 0 {
		t.Errorf("the API must not be called for unauthenticated requests, got %d calls", n)
	}
}

func TestPassthroughForwardsClientToken(t *testing.T) {
	fake := apitest.NewServer(t)
	fake.On("GET /api/v1/lookup", apitest.JSON(apitest.LookupRefUnconfirmedJSON))
	fake.On("GET /api/v1/info", apitest.JSON(apitest.InfoJSON))
	hs := newMCP(t, fake.URL, passthroughCfg(), "")

	cs := connectHTTP(t, hs.URL+server.MCPPath, tokenA)
	res, err := cs.CallTool(context.Background(), &mcp.CallToolParams{
		Name:      "check_repository",
		Arguments: map[string]any{"repository": "github.com/acme-labs/fast-json", "ref": apitest.UncheckedSHA},
	})
	if err != nil {
		t.Fatal(err)
	}
	if res.IsError {
		t.Fatalf("tool error: %+v", res.Content[0])
	}
	reqs := fake.Requests()
	if len(reqs) == 0 {
		t.Fatal("API not called")
	}
	for _, r := range reqs {
		if got := r.Header.Get("Authorization"); got != "Bearer "+tokenA {
			t.Errorf("%s %s: Authorization = %q, want the client's token", r.Method, r.Path, got)
		}
	}
}

// isolationAPI accepts tokenA and rejects every other token with 401, and
// records which token asked for which repository.
type isolationAPI struct {
	mu   sync.Mutex
	seen map[string]string // repository -> Authorization
}

func (a *isolationAPI) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	if r.URL.Path == "/api/v1/info" {
		w.Header().Set("Content-Type", "application/json")
		_, _ = io.WriteString(w, apitest.InfoJSON)
		return
	}
	a.mu.Lock()
	a.seen[r.URL.Query().Get("repository")] = r.Header.Get("Authorization")
	a.mu.Unlock()
	if r.Header.Get("Authorization") != "Bearer "+tokenA {
		w.Header().Set("Content-Type", "application/problem+json")
		w.WriteHeader(http.StatusUnauthorized)
		_, _ = io.WriteString(w, apitest.Problem("unauthorized", 401, "Unknown or revoked token.", nil))
		return
	}
	w.Header().Set("Content-Type", "application/json")
	_, _ = io.WriteString(w, apitest.LookupRefUnconfirmedJSON)
}

func TestPassthroughIsolatesClients(t *testing.T) {
	fakeAPI := &isolationAPI{seen: map[string]string{}}
	apiSrv := httptest.NewServer(fakeAPI)
	defer apiSrv.Close()
	hs := newMCP(t, apiSrv.URL, passthroughCfg(), "")

	a := connectHTTP(t, hs.URL+server.MCPPath, tokenA)
	b := connectHTTP(t, hs.URL+server.MCPPath, tokenB)

	call := func(cs *mcp.ClientSession, repo string) *mcp.CallToolResult {
		res, err := cs.CallTool(context.Background(), &mcp.CallToolParams{Name: "check_repository", Arguments: map[string]any{"repository": repo}})
		if err != nil {
			t.Fatal(err)
		}
		return res
	}
	var wg sync.WaitGroup
	var resA, resB *mcp.CallToolResult
	wg.Add(2)
	go func() { defer wg.Done(); resA = call(a, "github.com/client/a") }()
	go func() { defer wg.Done(); resB = call(b, "github.com/client/b") }()
	wg.Wait()

	if resA.IsError {
		t.Errorf("client A (valid token) got an error: %+v", resA.Content[0])
	}
	if !resB.IsError {
		t.Fatalf("client B (rejected token) must get a tool error")
	}
	txt := resB.Content[0].(*mcp.TextContent).Text
	if !strings.HasPrefix(txt, "RepoVouch error (unauthorized, HTTP 401)") || !strings.Contains(txt, "sent by this MCP client") {
		t.Errorf("client B error text = %q", txt)
	}
	if strings.Contains(txt, tokenB) {
		t.Errorf("error text leaks the token")
	}
	fakeAPI.mu.Lock()
	defer fakeAPI.mu.Unlock()
	if fakeAPI.seen["github.com/client/a"] != "Bearer "+tokenA || fakeAPI.seen["github.com/client/b"] != "Bearer "+tokenB {
		t.Errorf("tokens crossed between clients: %v", fakeAPI.seen)
	}
}

// Passthrough is stateless: no session is created, so there is no session a
// second client could hijack. A request that presents some other client's
// session ID is served with its own token only.
func TestPassthroughIsStatelessAndIgnoresForeignSessionIDs(t *testing.T) {
	fake := apitest.NewServer(t)
	fake.On("GET /api/v1/reports/"+apitest.ReportID, apitest.ProblemReply(404, apitest.Problem("not_found", 404, "No such report.", nil), nil))
	hs := newMCP(t, fake.URL, passthroughCfg(), "")

	resp := rawPost(t, hs.URL+server.MCPPath, initializeBody, map[string]string{"Authorization": "Bearer " + tokenA})
	if resp.StatusCode != http.StatusOK {
		t.Fatalf("initialize: %d", resp.StatusCode)
	}
	if sid := resp.Header.Get("Mcp-Session-Id"); sid != "" {
		t.Fatalf("passthrough must be stateless, got session %q", sid)
	}

	call := `{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"get_report","arguments":{"reportId":"` + apitest.ReportID + `"}}}`
	resp = rawPost(t, hs.URL+server.MCPPath, call, map[string]string{
		"Authorization":        "Bearer " + tokenB,
		"Mcp-Session-Id":       "session-of-client-a",
		"Mcp-Protocol-Version": "2025-06-18",
	})
	body, _ := io.ReadAll(resp.Body)
	if resp.StatusCode != http.StatusOK || !strings.Contains(string(body), "not_found") {
		t.Fatalf("tools/call: %d %s", resp.StatusCode, body)
	}
	reqs := fake.Requests()
	if len(reqs) != 1 || reqs[0].Header.Get("Authorization") != "Bearer "+tokenB {
		t.Fatalf("API calls = %+v", reqs)
	}

	// No standalone stream and nothing to delete.
	req, _ := http.NewRequest(http.MethodGet, hs.URL+server.MCPPath, nil)
	req.Header.Set("Accept", "text/event-stream")
	req.Header.Set("Authorization", "Bearer "+tokenA)
	gresp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	gresp.Body.Close()
	if gresp.StatusCode != http.StatusMethodNotAllowed {
		t.Errorf("GET = %d, want 405", gresp.StatusCode)
	}
}

func TestPassthroughWithoutContextTokenNeverCallsAPI(t *testing.T) {
	fake := apitest.NewServer(t)
	client, _ := api.New(api.Options{ServerURL: fake.URL, RequireContextToken: true, UserAgent: "t", RetryDelays: []time.Duration{}})
	svc := tools.NewService(client, nil)
	svc.Passthrough = true
	// In-memory transport: no HTTP request, so no client token.
	st, ct := mcp.NewInMemoryTransports()
	if _, err := server.New(svc, nil).Connect(context.Background(), st, nil); err != nil {
		t.Fatal(err)
	}
	cs, err := mcp.NewClient(&mcp.Implementation{Name: "c", Version: "0"}, nil).Connect(context.Background(), ct, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer cs.Close()
	res, err := cs.CallTool(context.Background(), &mcp.CallToolParams{Name: "get_report", Arguments: map[string]any{"reportId": apitest.ReportID}})
	if err != nil || !res.IsError {
		t.Fatalf("want a tool error, got %+v, %v", res, err)
	}
	if n := len(fake.Requests()); n != 0 {
		t.Fatalf("API called %d times without a client token", n)
	}
}

func TestAllowedHosts(t *testing.T) {
	allowed := []string{"repovouch.example.org", "mcp.internal:8765", "[::1]"}
	cases := map[string]bool{
		"repovouch.example.org":      true,
		"RepoVouch.Example.org:443":  true,
		"repovouch.example.org.":     true,
		"mcp.internal:8765":          true,
		"mcp.internal:9999":          false,
		"mcp.internal":               false,
		"[::1]:8765":                 true,
		"evil.example":               false,
		"repovouch.example.org.evil": false,
		"":                           false,
	}
	for host, want := range cases {
		if got := server.HostAllowed(allowed, host); got != want {
			t.Errorf("HostAllowed(%q) = %v, want %v", host, got, want)
		}
	}

	fake := apitest.NewServer(t)
	cfg := passthroughCfg()
	cfg.AllowedHosts = []string{"repovouch.example.org"}
	hs := newMCP(t, fake.URL, cfg, "")
	auth := "Bearer " + tokenA

	resp := rawPost(t, hs.URL+server.MCPPath, initializeBody, map[string]string{"Host": "rebind.attacker.example", "Authorization": auth})
	if resp.StatusCode != http.StatusForbidden {
		t.Errorf("foreign Host: status %d, want 403", resp.StatusCode)
	}
	resp = rawPost(t, hs.URL+server.MCPPath, initializeBody, map[string]string{"Host": "repovouch.example.org", "Authorization": auth})
	if resp.StatusCode != http.StatusOK {
		t.Errorf("allowed Host: status %d, want 200", resp.StatusCode)
	}

	// Without an allow-list the SDK's own protection still rejects a
	// non-loopback Host arriving on a loopback listener.
	hs2 := newMCP(t, fake.URL, passthroughCfg(), "")
	resp = rawPost(t, hs2.URL+server.MCPPath, initializeBody, map[string]string{"Host": "rebind.attacker.example", "Authorization": auth})
	if resp.StatusCode != http.StatusForbidden {
		t.Errorf("SDK localhost protection: status %d, want 403", resp.StatusCode)
	}
}

func TestBodyLimitAndCrossOrigin(t *testing.T) {
	fake := apitest.NewServer(t)
	hs := newMCP(t, fake.URL, passthroughCfg(), "")
	auth := map[string]string{"Authorization": "Bearer " + tokenA}

	big := `{"jsonrpc":"2.0","id":1,"method":"ping","params":{"pad":"` + strings.Repeat("x", server.MaxRequestBodyBytes) + `"}}`
	if resp := rawPost(t, hs.URL+server.MCPPath, big, auth); resp.StatusCode != http.StatusRequestEntityTooLarge {
		t.Errorf("oversized body: status %d, want 413", resp.StatusCode)
	}
	cross := map[string]string{"Authorization": "Bearer " + tokenA, "Sec-Fetch-Site": "cross-site", "Origin": "https://evil.example"}
	if resp := rawPost(t, hs.URL+server.MCPPath, initializeBody, cross); resp.StatusCode != http.StatusForbidden {
		t.Errorf("cross-site browser request: status %d, want 403", resp.StatusCode)
	}
	if resp, err := http.Get(hs.URL + server.HealthPath); err != nil || resp.StatusCode != http.StatusOK {
		t.Errorf("healthz: %v %v", resp, err)
	}
}

// Fixed mode keeps the v1 behavior: no client authentication, stateful
// sessions, and the configured token for every API call, even when a client
// happens to send an Authorization header of its own.
func TestFixedModeUnchanged(t *testing.T) {
	fake := apitest.NewServer(t)
	fake.On("GET /api/v1/lookup", apitest.JSON(apitest.LookupRefUnconfirmedJSON))
	fake.On("GET /api/v1/info", apitest.JSON(apitest.InfoJSON))
	cfg := config.Config{Transport: config.TransportHTTP, Auth: config.AuthFixed, HTTPTimeout: 5 * time.Second}
	hs := newMCP(t, fake.URL, cfg, tokenA)

	resp := rawPost(t, hs.URL+server.MCPPath, initializeBody, nil)
	if resp.StatusCode != http.StatusOK || resp.Header.Get("Mcp-Session-Id") == "" {
		t.Fatalf("fixed mode initialize without token: %d, session %q", resp.StatusCode, resp.Header.Get("Mcp-Session-Id"))
	}

	for _, clientToken := range []string{"", tokenB} {
		cs := connectHTTP(t, hs.URL+server.MCPPath, clientToken)
		res, err := cs.CallTool(context.Background(), &mcp.CallToolParams{Name: "check_repository", Arguments: map[string]any{"repository": "github.com/acme-labs/fast-json"}})
		if err != nil || res.IsError {
			t.Fatalf("fixed mode call: %+v, %v", res, err)
		}
	}
	for _, r := range fake.Requests() {
		if r.Header.Get("Authorization") != "Bearer "+tokenA {
			t.Errorf("fixed mode must always use the configured token, got %q", r.Header.Get("Authorization"))
		}
	}
}

func TestTokenFingerprintIsNotTheToken(t *testing.T) {
	fp := server.TokenFingerprint(tokenA)
	if strings.Contains(fp, tokenA) || !strings.HasPrefix(fp, "sha256:") || fp == server.TokenFingerprint(tokenB) || fp != server.TokenFingerprint(tokenA) {
		t.Errorf("fingerprint = %q", fp)
	}
}
