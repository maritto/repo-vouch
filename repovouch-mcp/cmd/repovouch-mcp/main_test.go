package main

import (
	"bytes"
	"strings"
	"testing"

	"github.com/repovouch/repovouch-mcp/internal/apitest"
)

func TestStartupFailsWithOneLineOnStderr(t *testing.T) {
	var stdout, stderr bytes.Buffer
	code := run(nil, func(string) string { return "" }, &stdout, &stderr)
	if code == 0 {
		t.Fatal("want non-zero exit code")
	}
	if stdout.Len() != 0 {
		t.Errorf("stdout must stay clean (stdio transport): %q", stdout.String())
	}
	if lines := strings.Count(strings.TrimRight(stderr.String(), "\n"), "\n"); lines != 0 || !strings.Contains(stderr.String(), "REPOVOUCH_SERVER_URL") {
		t.Errorf("stderr = %q", stderr.String())
	}
}

func TestDoctor(t *testing.T) {
	fake := apitest.NewServer(t)
	fake.On("GET /api/v1/info", apitest.JSON(apitest.InfoJSON))
	fake.On("GET /api/v1/token", apitest.JSON(`{"token":{"id":"tok_01JEX9R7A2M5KD8ZQ3VW6TNHB4","name":"laptop-claude","prefix":"rvk_3fJ8mQ2x",
	  "scopes":["read","request"],"limits":{"readsPerMinute":120,"checksPerDay":50},"note":null,"createdAt":"2026-12-01T08:00:00Z",
	  "expiresAt":null,"revokedAt":null,"lastUsedAt":null},
	  "usage":{"read":{"limit":120,"remaining":110,"resetAt":"2026-12-13T10:01:00Z"},"checks":{"limit":50,"remaining":49,"resetAt":"2026-12-14T00:00:00Z"}}}`))
	env := map[string]string{"REPOVOUCH_SERVER_URL": fake.URL, "REPOVOUCH_API_TOKEN": apitest.Token}

	var stdout, stderr bytes.Buffer
	code := run([]string{"doctor"}, func(k string) string { return env[k] }, &stdout, &stderr)
	if code != 0 {
		t.Fatalf("exit %d, stderr: %s", code, stderr.String())
	}
	out := stdout.String()
	for _, want := range []string{`instance "RepoVouch at example.org"`, "supported hosts: github.com", "reviewer: claude-opus-5-5", `token "laptop-claude"`, "checks: 49 of 50 left"} {
		if !strings.Contains(out, want) {
			t.Errorf("doctor output lacks %q:\n%s", want, out)
		}
	}
	if strings.Contains(out+stderr.String(), apitest.Token) {
		t.Errorf("doctor leaked the token")
	}
}
