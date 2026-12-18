package config

import (
	"io"
	"log/slog"
	"strings"
	"testing"
	"time"
)

const validToken = "rvk_3fJ8mQ2xT7bN5cV1zL9kR4wY6pH0sD8aG2eU5iO3tXq"

func env(m map[string]string) func(string) string {
	return func(k string) string { return m[k] }
}

func TestLoadDefaults(t *testing.T) {
	cfg, err := Load(nil, env(map[string]string{
		EnvServerURL: "https://repovouch.example.org/",
		EnvAPIToken:  "  " + validToken + "\n",
	}), io.Discard)
	if err != nil {
		t.Fatal(err)
	}
	if cfg.ServerURL != "https://repovouch.example.org" || cfg.APIToken != validToken {
		t.Errorf("cfg = %+v", cfg)
	}
	if cfg.Transport != "stdio" || cfg.HTTPAddr != "127.0.0.1:8765" || cfg.HTTPTimeout != 30*time.Second || cfg.LogLevel != slog.LevelInfo {
		t.Errorf("defaults wrong: %+v", cfg)
	}
	if strings.Contains(cfg.String(), validToken) {
		t.Errorf("String() leaks the token")
	}
}

func TestLoadAllVariablesAndFlagOverride(t *testing.T) {
	e := env(map[string]string{
		EnvServerURL:          "http://localhost:8080",
		EnvAPIToken:           validToken,
		EnvTransport:          "HTTP",
		EnvHTTPAddr:           "127.0.0.1:9000",
		EnvHTTPTimeoutSeconds: "12",
		EnvLogLevel:           "debug",
	})
	cfg, err := Load(nil, e, io.Discard)
	if err != nil {
		t.Fatal(err)
	}
	if cfg.ServerURL != "http://localhost:8080" || cfg.Transport != "http" || cfg.HTTPAddr != "127.0.0.1:9000" || cfg.HTTPTimeout != 12*time.Second || cfg.LogLevel != slog.LevelDebug {
		t.Errorf("cfg = %+v", cfg)
	}

	cfg, err = Load([]string{"-server-url", "https://other.example", "-transport", "stdio", "-log-level", "error", "doctor"}, e, io.Discard)
	if err != nil {
		t.Fatal(err)
	}
	if cfg.ServerURL != "https://other.example" || cfg.Transport != "stdio" || cfg.LogLevel != slog.LevelError || cfg.Command != "doctor" {
		t.Errorf("flags must override env: %+v", cfg)
	}
}

func TestLoadErrors(t *testing.T) {
	base := map[string]string{EnvServerURL: "https://repovouch.example.org", EnvAPIToken: validToken}
	cases := []struct {
		name string
		key  string
		val  string
		args []string
		want string
	}{
		{"missing url", EnvServerURL, "", nil, EnvServerURL + " is not set"},
		{"relative url", EnvServerURL, "repovouch.example.org", nil, "not an absolute URL"},
		{"plain http remote", EnvServerURL, "http://repovouch.example.org", nil, "must use https://"},
		{"ftp", EnvServerURL, "ftp://repovouch.example.org", nil, "must start with https://"},
		{"query", EnvServerURL, "https://repovouch.example.org/?x=1", nil, "query or fragment"},
		{"userinfo", EnvServerURL, "https://u:p@repovouch.example.org", nil, "user credentials"},
		{"missing token", EnvAPIToken, "", nil, EnvAPIToken + " is not set"},
		{"malformed token", EnvAPIToken, "rvk_short", nil, EnvAPIToken + " is malformed"},
		{"bad transport", EnvTransport, "sse", nil, "must be \"stdio\" or \"http\""},
		{"bad addr", EnvHTTPAddr, "8765", nil, "host:port"},
		{"bad timeout", EnvHTTPTimeoutSeconds, "0", nil, "between 1 and 3600"},
		{"bad level", EnvLogLevel, "loud", nil, "debug, info, warn or error"},
		{"bad command", "", "", []string{"serve"}, "unknown command"},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			m := map[string]string{}
			for k, v := range base {
				m[k] = v
			}
			if tc.key != "" {
				m[tc.key] = tc.val
			}
			_, err := Load(tc.args, env(m), io.Discard)
			if err == nil || !strings.Contains(err.Error(), tc.want) {
				t.Fatalf("err = %v, want %q", err, tc.want)
			}
			if strings.Contains(err.Error(), validToken) || strings.Contains(err.Error(), "rvk_short") {
				t.Errorf("error echoes the token: %v", err)
			}
			if strings.Contains(err.Error(), "\n") {
				t.Errorf("error must be one line: %q", err)
			}
		})
	}
}

func TestLoadPassthrough(t *testing.T) {
	cfg, err := Load(nil, env(map[string]string{
		EnvServerURL:              "http://api:8080",
		EnvAllowInsecureServerURL: "true",
		EnvTransport:              "http",
		EnvHTTPAddr:               "0.0.0.0:8765",
		EnvMCPAuth:                "passthrough",
		EnvMCPPublicURL:           "https://RepoVouch.example.org:8443/mcp",
		EnvMCPAllowedHosts:        " mcp.internal:8765 , repovouch.example.org,[::1]",
	}), io.Discard)
	if err != nil {
		t.Fatal(err)
	}
	if cfg.Auth != AuthPassthrough || cfg.APIToken != "" || cfg.APITokenIgnored || cfg.ServerURL != "http://api:8080" {
		t.Errorf("cfg = %+v", cfg)
	}
	want := []string{"repovouch.example.org", "mcp.internal:8765", "[::1]"}
	if strings.Join(cfg.AllowedHosts, ",") != strings.Join(want, ",") {
		t.Errorf("allowed hosts = %v, want %v", cfg.AllowedHosts, want)
	}
	if cfg.PublicURL != "https://RepoVouch.example.org:8443/mcp" {
		t.Errorf("public URL = %q", cfg.PublicURL)
	}

	// A configured env token is ignored (and not kept) in passthrough mode.
	cfg, err = Load(nil, env(map[string]string{EnvServerURL: "https://r.example", EnvTransport: "http", EnvMCPAuth: "passthrough", EnvAPIToken: validToken}), io.Discard)
	if err != nil || cfg.APIToken != "" || !cfg.APITokenIgnored {
		t.Errorf("cfg = %+v, err = %v", cfg, err)
	}
	// doctor still needs the env token, even in passthrough mode.
	if _, err := Load([]string{"doctor"}, env(map[string]string{EnvServerURL: "https://r.example", EnvTransport: "http", EnvMCPAuth: "passthrough"}), io.Discard); err == nil || !strings.Contains(err.Error(), EnvAPIToken) {
		t.Errorf("doctor without token: %v", err)
	}
	// Fixed is the default and still requires the token.
	cfg, err = Load(nil, env(map[string]string{EnvServerURL: "https://r.example", EnvAPIToken: validToken}), io.Discard)
	if err != nil || cfg.Auth != AuthFixed || cfg.APIToken != validToken {
		t.Errorf("default auth: %+v, %v", cfg, err)
	}
}

func TestLoadPassthroughErrors(t *testing.T) {
	base := map[string]string{EnvServerURL: "https://r.example", EnvTransport: "http", EnvMCPAuth: "passthrough"}
	cases := []struct{ name, key, val, want string }{
		{"bad auth", EnvMCPAuth, "oauth", `must be "fixed" or "passthrough"`},
		{"passthrough on stdio", EnvTransport, "stdio", "requires " + EnvTransport + "=http"},
		{"public url relative", EnvMCPPublicURL, "repovouch.example.org/mcp", EnvMCPPublicURL},
		{"public url creds", EnvMCPPublicURL, "https://u:p@r.example/mcp", EnvMCPPublicURL},
		{"bad allowed host", EnvMCPAllowedHosts, "ok.example,bad host", EnvMCPAllowedHosts},
		{"wildcard host", EnvMCPAllowedHosts, "*", EnvMCPAllowedHosts},
		{"http remote without opt-in", EnvServerURL, "http://api:8080", "must use https://"},
		{"bad insecure flag", EnvAllowInsecureServerURL, "maybe", "true or false"},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			m := map[string]string{}
			for k, v := range base {
				m[k] = v
			}
			m[tc.key] = tc.val
			_, err := Load(nil, env(m), io.Discard)
			if err == nil || !strings.Contains(err.Error(), tc.want) {
				t.Fatalf("err = %v, want %q", err, tc.want)
			}
		})
	}
}

func TestNormalizeServerURL(t *testing.T) {
	cases := map[string]string{
		"https://RepoVouch.Example.org//":          "https://repovouch.example.org",
		"https://repovouch.example.org/api/v1/":    "https://repovouch.example.org",
		"https://example.org/repovouch/":           "https://example.org/repovouch",
		"http://127.0.0.1:5000":                    "http://127.0.0.1:5000",
		"http://[::1]:5000/":                       "http://[::1]:5000",
		"HTTPS://repovouch.example.org:8443/base/": "https://repovouch.example.org:8443/base",
	}
	for in, want := range cases {
		got, err := NormalizeServerURL(in)
		if err != nil || got != want {
			t.Errorf("NormalizeServerURL(%q) = %q, %v; want %q", in, got, err, want)
		}
	}
}

func TestVersionFlagSkipsValidation(t *testing.T) {
	cfg, err := Load([]string{"-version"}, env(nil), io.Discard)
	if err != nil || !cfg.ShowVersion {
		t.Fatalf("cfg = %+v, err = %v", cfg, err)
	}
}
