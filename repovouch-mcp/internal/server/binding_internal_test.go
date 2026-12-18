package server

import (
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"

	"github.com/modelcontextprotocol/go-sdk/auth"
	"github.com/modelcontextprotocol/go-sdk/mcp"
)

// Passthrough serves statelessly, but the auth chain also binds sessions to
// the token hash: should the handler ever be made stateful, a session created
// with one token cannot be used with another (defense in depth).
func TestStatefulSessionIsBoundToTokenHash(t *testing.T) {
	s := mcp.NewServer(&mcp.Implementation{Name: "t", Version: "0"}, nil)
	var h http.Handler = mcp.NewStreamableHTTPHandler(func(*http.Request) *mcp.Server { return s }, nil)
	h = auth.RequireBearerToken(verifyToken, &auth.RequireBearerTokenOptions{AllowMissingExpiration: true})(h)
	h = requireClientToken(h)
	hs := httptest.NewServer(h)
	defer hs.Close()

	const a = "rvk_3fJ8mQ2xT7bN5cV1zL9kR4wY6pH0sD8aG2eU5iO3tXq"
	const b = "rvk_BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB"
	post := func(token, sid, body string) *http.Response {
		req, _ := http.NewRequest(http.MethodPost, hs.URL, strings.NewReader(body))
		req.Header.Set("Content-Type", "application/json")
		req.Header.Set("Accept", "application/json, text/event-stream")
		req.Header.Set("Authorization", "Bearer "+token)
		if sid != "" {
			req.Header.Set("Mcp-Session-Id", sid)
			req.Header.Set("Mcp-Protocol-Version", "2025-06-18")
		}
		resp, err := http.DefaultClient.Do(req)
		if err != nil {
			t.Fatal(err)
		}
		resp.Body.Close()
		return resp
	}
	resp := post(a, "", `{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"x","version":"0"}}}`)
	sid := resp.Header.Get("Mcp-Session-Id")
	if resp.StatusCode != http.StatusOK || sid == "" {
		t.Fatalf("initialize: %d %q", resp.StatusCode, sid)
	}
	ping := `{"jsonrpc":"2.0","id":2,"method":"ping"}`
	if r := post(b, sid, ping); r.StatusCode != http.StatusForbidden {
		t.Errorf("other token on the session: %d, want 403", r.StatusCode)
	}
	if r := post(a, sid, ping); r.StatusCode != http.StatusOK {
		t.Errorf("same token on the session: %d, want 200", r.StatusCode)
	}
}
