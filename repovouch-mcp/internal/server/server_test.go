package server_test

import (
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"

	"github.com/modelcontextprotocol/go-sdk/mcp"

	"github.com/repovouch/repovouch-mcp/internal/api"
	"github.com/repovouch/repovouch-mcp/internal/apitest"
	"github.com/repovouch/repovouch-mcp/internal/server"
	"github.com/repovouch/repovouch-mcp/internal/tools"
)

func connect(t *testing.T, fake *apitest.Server) *mcp.ClientSession {
	t.Helper()
	client, err := api.New(api.Options{ServerURL: fake.URL, Token: apitest.Token, UserAgent: "t", RetryDelays: []time.Duration{}})
	if err != nil {
		t.Fatal(err)
	}
	s := server.New(tools.NewService(client, nil), nil)

	ctx := context.Background()
	st, ct := mcp.NewInMemoryTransports()
	if _, err := s.Connect(ctx, st, nil); err != nil {
		t.Fatal(err)
	}
	c := mcp.NewClient(&mcp.Implementation{Name: "test-client", Version: "0"}, nil)
	cs, err := c.Connect(ctx, ct, nil)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = cs.Close() })
	return cs
}

func TestInitializeAndListTools(t *testing.T) {
	cs := connect(t, apitest.NewServer(t))

	init := cs.InitializeResult()
	if init.ServerInfo.Name != "repovouch" || init.ServerInfo.Title != "RepoVouch" {
		t.Errorf("serverInfo = %+v", init.ServerInfo)
	}
	if init.Instructions != tools.Instructions {
		t.Errorf("instructions differ from mcp-api.md 8.6")
	}
	if init.Capabilities.Tools == nil {
		t.Errorf("tools capability missing")
	}
	if init.Capabilities.Resources != nil || init.Capabilities.Prompts != nil || init.Capabilities.Logging != nil {
		t.Errorf("only the tools capability is expected: %+v", init.Capabilities)
	}

	res, err := cs.ListTools(context.Background(), &mcp.ListToolsParams{})
	if err != nil {
		t.Fatal(err)
	}
	want := map[string]struct {
		title    string
		readOnly bool
	}{
		"check_repository": {"Check repository safety", true},
		"request_check":    {"Request a repository check", false},
		"get_check_status": {"Get check status", true},
		"get_report":       {"Get full report", true},
		"list_models":      {"List review models", true},
	}
	if len(res.Tools) != len(want) {
		t.Fatalf("got %d tools", len(res.Tools))
	}
	for _, tool := range res.Tools {
		w, ok := want[tool.Name]
		if !ok {
			t.Errorf("unexpected tool %s", tool.Name)
			continue
		}
		a := tool.Annotations
		if a == nil || a.Title != w.title || a.ReadOnlyHint != w.readOnly || !a.IdempotentHint || a.OpenWorldHint == nil || !*a.OpenWorldHint {
			t.Errorf("%s: annotations = %+v", tool.Name, a)
		}
		if tool.Name == "request_check" && (a.DestructiveHint == nil || *a.DestructiveHint) {
			t.Errorf("request_check: destructiveHint must be false")
		}
		if tool.OutputSchema == nil || tool.InputSchema == nil || tool.Description == "" {
			t.Errorf("%s: missing schema or description", tool.Name)
		}
	}
}

func TestCallToolEndToEnd(t *testing.T) {
	fake := apitest.NewServer(t)
	fake.On("GET /api/v1/lookup", apitest.JSON(apitest.LookupRefUnconfirmedJSON))
	fake.On("GET /api/v1/info", apitest.JSON(apitest.InfoJSON))
	cs := connect(t, fake)

	res, err := cs.CallTool(context.Background(), &mcp.CallToolParams{
		Name:      "check_repository",
		Arguments: map[string]any{"repository": "github.com/acme-labs/fast-json", "ref": apitest.UncheckedSHA},
	})
	if err != nil {
		t.Fatal(err)
	}
	if res.IsError || len(res.Content) != 1 {
		t.Fatalf("unexpected result: %+v", res)
	}
	text, ok := res.Content[0].(*mcp.TextContent)
	if !ok || !strings.HasPrefix(text.Text, "RepoVouch CANNOT CONFIRM github.com/acme-labs/fast-json") {
		t.Fatalf("content = %+v", res.Content[0])
	}
	b, _ := json.Marshal(res.StructuredContent)
	var sc struct {
		Lookup     map[string]any `json:"lookup"`
		NextAction struct {
			Tool string `json:"tool"`
		} `json:"nextAction"`
	}
	if err := json.Unmarshal(b, &sc); err != nil || sc.Lookup["match"] != "ref_unconfirmed" || sc.NextAction.Tool != "request_check" {
		t.Fatalf("structuredContent = %s", b)
	}
}

func TestCallToolErrorHasNoStructuredContent(t *testing.T) {
	fake := apitest.NewServer(t)
	fake.On("GET /api/v1/reports/"+apitest.ReportID, apitest.ProblemReply(401, apitest.Problem("unauthorized", 401, "Token revoked.", nil), nil))
	cs := connect(t, fake)

	res, err := cs.CallTool(context.Background(), &mcp.CallToolParams{Name: "get_report", Arguments: map[string]any{"reportId": apitest.ReportID}})
	if err != nil {
		t.Fatal(err)
	}
	if !res.IsError || res.StructuredContent != nil || len(res.Content) != 1 {
		t.Fatalf("unexpected result: %+v", res)
	}
	if txt := res.Content[0].(*mcp.TextContent).Text; !strings.HasPrefix(txt, "RepoVouch error (unauthorized, HTTP 401): Token revoked.") {
		t.Fatalf("text = %s", txt)
	}
}

func TestStreamableHTTPHandlerServesMCP(t *testing.T) {
	fake := apitest.NewServer(t)
	client, _ := api.New(api.Options{ServerURL: fake.URL, Token: apitest.Token, UserAgent: "t"})
	s := server.New(tools.NewService(client, nil), nil)
	h := mcp.NewStreamableHTTPHandler(func(*http.Request) *mcp.Server { return s }, nil)
	mux := http.NewServeMux()
	mux.Handle(server.MCPPath, h)
	hs := httptest.NewServer(mux)
	defer hs.Close()

	c := mcp.NewClient(&mcp.Implementation{Name: "http-client", Version: "0"}, nil)
	cs, err := c.Connect(context.Background(), &mcp.StreamableClientTransport{Endpoint: hs.URL + server.MCPPath}, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer cs.Close()
	res, err := cs.ListTools(context.Background(), &mcp.ListToolsParams{})
	if err != nil || len(res.Tools) != 5 {
		t.Fatalf("ListTools over HTTP: %v, %+v", err, res)
	}
}
