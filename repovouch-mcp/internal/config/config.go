// Package config loads the repovouch-mcp configuration (mcp-api.md section 2).
//
// The contract configures the MCP through environment variables only. As a
// convenience, every non-secret setting can also be given as a command-line
// flag, which takes precedence over the environment. The API token is
// deliberately environment-only: command-line arguments are visible to other
// local users through the process list, and the token must never leak.
package config

import (
	"errors"
	"flag"
	"fmt"
	"io"
	"log/slog"
	"net"
	"net/url"
	"regexp"
	"slices"
	"strconv"
	"strings"
	"time"
)

// Environment variable names (mcp-api.md section 2).
const (
	EnvServerURL          = "REPOVOUCH_SERVER_URL"
	EnvAPIToken           = "REPOVOUCH_API_TOKEN"
	EnvTransport          = "REPOVOUCH_TRANSPORT"
	EnvHTTPAddr           = "REPOVOUCH_HTTP_ADDR"
	EnvHTTPTimeoutSeconds = "REPOVOUCH_HTTP_TIMEOUT_SECONDS"
	EnvLogLevel           = "REPOVOUCH_LOG_LEVEL"

	// Remote (hosted) MCP settings (mcp-api.md section 10).
	EnvMCPAuth                = "REPOVOUCH_MCP_AUTH"
	EnvMCPPublicURL           = "REPOVOUCH_MCP_PUBLIC_URL"
	EnvMCPAllowedHosts        = "REPOVOUCH_MCP_ALLOWED_HOSTS"
	EnvAllowInsecureServerURL = "REPOVOUCH_ALLOW_INSECURE_SERVER_URL"
)

// Defaults (mcp-api.md section 2).
const (
	DefaultTransport          = "stdio"
	DefaultHTTPAddr           = "127.0.0.1:8765"
	DefaultHTTPTimeoutSeconds = 30
	DefaultLogLevel           = "info"
	DefaultMCPAuth            = AuthFixed
)

// Transport values.
const (
	TransportStdio = "stdio"
	TransportHTTP  = "http"
)

// Authentication modes of the streamable HTTP transport (mcp-api.md 10.2).
const (
	// AuthFixed: every MCP client uses REPOVOUCH_API_TOKEN (single tenant).
	AuthFixed = "fixed"
	// AuthPassthrough: every MCP HTTP request carries the client's own
	// "Authorization: Bearer rvk_..." header, which is forwarded to the API.
	AuthPassthrough = "passthrough"
)

// tokenPattern is the API token secret format (shared-model.md section 1.4).
var tokenPattern = regexp.MustCompile(`^rvk_[A-Za-z0-9_-]{43}$`)

// IsTokenFormat reports whether s has the API token secret format
// (shared-model.md section 1.4). It says nothing about validity: only the API
// decides whether a token exists, is active and has the needed scopes.
func IsTokenFormat(s string) bool { return tokenPattern.MatchString(s) }

// hostPattern matches one REPOVOUCH_MCP_ALLOWED_HOSTS entry: a DNS name, an
// IPv4 address or a bracketed IPv6 address, with an optional port.
var hostPattern = regexp.MustCompile(`^(\[[0-9a-f:.]+\]|[a-z0-9]([a-z0-9.-]*[a-z0-9])?)(:[0-9]{1,5})?$`)

// Config is the validated runtime configuration.
type Config struct {
	// ServerURL is the base URL of the RepoVouch server without /api/v1 and
	// without a trailing slash.
	ServerURL string
	// APIToken is the token secret. Never log or print it. Empty in
	// passthrough mode, where each MCP HTTP request brings its own token.
	APIToken string
	// APITokenIgnored is set when REPOVOUCH_API_TOKEN is set but unused
	// because Auth is passthrough.
	APITokenIgnored bool
	// Transport is "stdio" or "http".
	Transport string
	// HTTPAddr is the listen address for the streamable HTTP transport.
	HTTPAddr string
	// Auth is AuthFixed or AuthPassthrough (http transport only).
	Auth string
	// PublicURL is the URL MCP clients use to reach /mcp through a reverse
	// proxy, e.g. https://repovouch.example.org/mcp. Empty if not set.
	PublicURL string
	// AllowedHosts lists the accepted HTTP Host header values (lowercase,
	// optionally with port), including the host of PublicURL. Empty means
	// the SDK's default DNS-rebinding protection only.
	AllowedHosts []string
	// AllowInsecureServerURL permits http:// for a non-loopback
	// REPOVOUCH_SERVER_URL (private container networks only).
	AllowInsecureServerURL bool
	// HTTPTimeout is the timeout of each HTTP call to the API.
	HTTPTimeout time.Duration
	// LogLevel is the slog level parsed from REPOVOUCH_LOG_LEVEL.
	LogLevel slog.Level
	// ShowVersion is set by the -version flag.
	ShowVersion bool
	// Command is the optional subcommand ("" to serve, "doctor" for diagnostics).
	Command string
}

// String renders the configuration for diagnostics without the token.
func (c Config) String() string {
	return fmt.Sprintf("server=%s transport=%s httpAddr=%s auth=%s publicUrl=%s allowedHosts=%s timeout=%s logLevel=%s token=%s",
		c.ServerURL, c.Transport, c.HTTPAddr, c.Auth, orUnset(c.PublicURL), orUnset(strings.Join(c.AllowedHosts, ",")),
		c.HTTPTimeout, c.LogLevel, redact(c.APIToken))
}

func orUnset(s string) string {
	if s == "" {
		return "(unset)"
	}
	return s
}

func redact(token string) string {
	if token == "" {
		return "(unset)"
	}
	return "(set)"
}

// Load parses flags from args (without the program name) and reads the
// environment through getenv. Flags override environment variables. The
// returned error is a one-line explanation suitable for stderr.
//
// When the -version flag is given, Load returns early with ShowVersion set and
// skips validation of the remaining settings.
func Load(args []string, getenv func(string) string, usageOut io.Writer) (Config, error) {
	fs := flag.NewFlagSet("repovouch-mcp", flag.ContinueOnError)
	fs.SetOutput(usageOut)
	serverURL := fs.String("server-url", "", "RepoVouch server base URL (overrides "+EnvServerURL+")")
	transport := fs.String("transport", "", "stdio or http (overrides "+EnvTransport+", default stdio)")
	httpAddr := fs.String("http-addr", "", "listen address for -transport=http (overrides "+EnvHTTPAddr+", default "+DefaultHTTPAddr+")")
	timeout := fs.String("http-timeout", "", "timeout in seconds for each API call (overrides "+EnvHTTPTimeoutSeconds+", default 30)")
	logLevel := fs.String("log-level", "", "debug, info, warn or error (overrides "+EnvLogLevel+", default info)")
	auth := fs.String("mcp-auth", "", "fixed or passthrough, for -transport=http (overrides "+EnvMCPAuth+", default fixed)")
	publicURL := fs.String("mcp-public-url", "", "public URL of the MCP endpoint behind a reverse proxy (overrides "+EnvMCPPublicURL+")")
	allowedHosts := fs.String("mcp-allowed-hosts", "", "comma-separated accepted Host headers (overrides "+EnvMCPAllowedHosts+")")
	showVersion := fs.Bool("version", false, "print the version and exit")
	fs.Usage = func() {
		fmt.Fprintf(fs.Output(), "Usage: repovouch-mcp [flags] [doctor]\n\n")
		fmt.Fprintf(fs.Output(), "Runs the RepoVouch MCP server. The API token is read only from %s\n", EnvAPIToken)
		fmt.Fprintf(fs.Output(), "(or, with -mcp-auth=passthrough, from each MCP client's Authorization header).\n")
		fmt.Fprintf(fs.Output(), "The 'doctor' command checks the configuration against the server and exits.\n\nFlags:\n")
		fs.PrintDefaults()
	}
	if err := fs.Parse(args); err != nil {
		return Config{}, err
	}

	cfg := Config{ShowVersion: *showVersion}
	if cfg.ShowVersion {
		return cfg, nil
	}

	switch rest := fs.Args(); len(rest) {
	case 0:
	case 1:
		if rest[0] != "doctor" {
			return Config{}, fmt.Errorf("unknown command %q (the only command is \"doctor\")", rest[0])
		}
		cfg.Command = rest[0]
	default:
		return Config{}, fmt.Errorf("unexpected arguments: %s", strings.Join(rest, " "))
	}

	pick := func(flagValue, env, def string) string {
		if v := strings.TrimSpace(flagValue); v != "" {
			return v
		}
		if v := strings.TrimSpace(getenv(env)); v != "" {
			return v
		}
		return def
	}

	var err error
	switch v := strings.ToLower(strings.TrimSpace(getenv(EnvAllowInsecureServerURL))); v {
	case "", "false", "0", "no":
	case "true", "1", "yes":
		cfg.AllowInsecureServerURL = true
	default:
		return Config{}, fmt.Errorf("%s must be true or false, got %q", EnvAllowInsecureServerURL, v)
	}
	if cfg.ServerURL, err = normalizeServerURL(pick(*serverURL, EnvServerURL, ""), cfg.AllowInsecureServerURL); err != nil {
		return Config{}, err
	}

	cfg.Transport = strings.ToLower(pick(*transport, EnvTransport, DefaultTransport))
	if cfg.Transport != TransportStdio && cfg.Transport != TransportHTTP {
		return Config{}, fmt.Errorf("%s must be \"stdio\" or \"http\", got %q", EnvTransport, cfg.Transport)
	}

	cfg.Auth = strings.ToLower(pick(*auth, EnvMCPAuth, DefaultMCPAuth))
	if cfg.Auth != AuthFixed && cfg.Auth != AuthPassthrough {
		return Config{}, fmt.Errorf("%s must be \"fixed\" or \"passthrough\", got %q", EnvMCPAuth, cfg.Auth)
	}
	// The doctor command talks to the API itself and always needs the env
	// token. Serving in passthrough mode needs none: each MCP HTTP request
	// brings its own.
	passthroughServe := cfg.Auth == AuthPassthrough && cfg.Command == ""
	if passthroughServe && cfg.Transport != TransportHTTP {
		return Config{}, fmt.Errorf("%s=passthrough requires %s=http (stdio always uses %s)", EnvMCPAuth, EnvTransport, EnvAPIToken)
	}

	token := strings.TrimSpace(getenv(EnvAPIToken))
	switch {
	case passthroughServe:
		// Never used, so never kept in memory.
		cfg.APITokenIgnored = token != ""
	case token == "":
		return Config{}, fmt.Errorf("%s is not set; ask the server operator for an API token (rvk_...)", EnvAPIToken)
	case !tokenPattern.MatchString(token):
		// Never echo the token itself.
		return Config{}, fmt.Errorf("%s is malformed: expected \"rvk_\" followed by 43 base64url characters", EnvAPIToken)
	default:
		cfg.APIToken = token
	}

	cfg.HTTPAddr = pick(*httpAddr, EnvHTTPAddr, DefaultHTTPAddr)
	if _, _, err := net.SplitHostPort(cfg.HTTPAddr); err != nil {
		return Config{}, fmt.Errorf("%s must be host:port, got %q", EnvHTTPAddr, cfg.HTTPAddr)
	}

	if raw := pick(*publicURL, EnvMCPPublicURL, ""); raw != "" {
		u, err := url.Parse(raw)
		if err != nil || u.Host == "" || (u.Scheme != "https" && u.Scheme != "http") || u.User != nil || u.RawQuery != "" || u.Fragment != "" {
			return Config{}, fmt.Errorf("%s must be an absolute http(s) URL without credentials, query or fragment, e.g. https://repovouch.example.org/mcp", EnvMCPPublicURL)
		}
		cfg.PublicURL = strings.TrimRight(u.String(), "/")
		// Host name only: reverse proxies often change or drop the port.
		h := strings.ToLower(u.Hostname())
		if strings.Contains(h, ":") {
			h = "[" + h + "]"
		}
		cfg.AllowedHosts = append(cfg.AllowedHosts, h)
	}
	if raw := pick(*allowedHosts, EnvMCPAllowedHosts, ""); raw != "" {
		for _, h := range strings.Split(raw, ",") {
			h = strings.ToLower(strings.TrimSpace(h))
			if h == "" {
				continue
			}
			if !hostPattern.MatchString(h) {
				return Config{}, fmt.Errorf("%s: %q is not a host name or address with optional :port", EnvMCPAllowedHosts, h)
			}
			if !slices.Contains(cfg.AllowedHosts, h) {
				cfg.AllowedHosts = append(cfg.AllowedHosts, h)
			}
		}
	}

	ts := pick(*timeout, EnvHTTPTimeoutSeconds, strconv.Itoa(DefaultHTTPTimeoutSeconds))
	secs, err := strconv.Atoi(ts)
	if err != nil || secs <= 0 || secs > 3600 {
		return Config{}, fmt.Errorf("%s must be a whole number of seconds between 1 and 3600, got %q", EnvHTTPTimeoutSeconds, ts)
	}
	cfg.HTTPTimeout = time.Duration(secs) * time.Second

	if cfg.LogLevel, err = ParseLogLevel(pick(*logLevel, EnvLogLevel, DefaultLogLevel)); err != nil {
		return Config{}, err
	}
	return cfg, nil
}

// ParseLogLevel parses debug, info, warn or error.
func ParseLogLevel(s string) (slog.Level, error) {
	switch strings.ToLower(strings.TrimSpace(s)) {
	case "debug":
		return slog.LevelDebug, nil
	case "info", "":
		return slog.LevelInfo, nil
	case "warn", "warning":
		return slog.LevelWarn, nil
	case "error":
		return slog.LevelError, nil
	}
	return 0, fmt.Errorf("%s must be debug, info, warn or error, got %q", EnvLogLevel, s)
}

// NormalizeServerURL validates REPOVOUCH_SERVER_URL and strips trailing
// slashes. It must be https://, except that http:// is allowed for localhost,
// 127.0.0.1 and [::1] (mcp-api.md section 2).
func NormalizeServerURL(raw string) (string, error) { return normalizeServerURL(raw, false) }

// normalizeServerURL is NormalizeServerURL; allowHTTP additionally permits
// http:// for any host (REPOVOUCH_ALLOW_INSECURE_SERVER_URL, for an API that
// is reachable only on a private container network, e.g. http://api:8080).
func normalizeServerURL(raw string, allowHTTP bool) (string, error) {
	if raw == "" {
		return "", fmt.Errorf("%s is not set; set it to the base URL of your RepoVouch server, e.g. https://repovouch.example.org", EnvServerURL)
	}
	u, err := url.Parse(raw)
	if err != nil || u.Host == "" || u.Opaque != "" {
		return "", fmt.Errorf("%s is malformed: %q is not an absolute URL", EnvServerURL, raw)
	}
	if u.User != nil {
		return "", errors.New(EnvServerURL + " must not contain user credentials; put the token in " + EnvAPIToken)
	}
	if u.RawQuery != "" || u.Fragment != "" {
		return "", fmt.Errorf("%s must not contain a query or fragment", EnvServerURL)
	}
	scheme := strings.ToLower(u.Scheme)
	switch scheme {
	case "https":
	case "http":
		if !allowHTTP && !IsLoopbackHost(u.Hostname()) {
			return "", fmt.Errorf("%s must use https:// (http:// is only allowed for localhost, 127.0.0.1 and [::1], or with %s=true)", EnvServerURL, EnvAllowInsecureServerURL)
		}
	default:
		return "", fmt.Errorf("%s must start with https://", EnvServerURL)
	}
	u.Scheme = scheme
	u.Host = strings.ToLower(u.Host)
	path := strings.TrimRight(u.Path, "/")
	// The contract says the URL is given without /api/v1. Be forgiving and
	// strip it if a user pasted the API base path.
	path = strings.TrimSuffix(path, "/api/v1")
	u.Path = path
	u.RawPath = ""
	return strings.TrimRight(u.String(), "/"), nil
}

// IsLoopbackHost reports whether host (without port or brackets) is one of the
// loopback names the contract allows plain HTTP for.
func IsLoopbackHost(host string) bool {
	switch strings.ToLower(host) {
	case "localhost", "127.0.0.1", "::1":
		return true
	}
	return false
}
