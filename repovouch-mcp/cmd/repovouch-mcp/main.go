// Command repovouch-mcp is the RepoVouch MCP server. It tells AI agents
// whether a source repository is safe to use, by calling a RepoVouch server.
//
// Configuration is read from the environment (REPOVOUCH_SERVER_URL,
// REPOVOUCH_API_TOKEN, ...); see README.md. Logs go to stderr only, because
// stdout carries the MCP stdio transport.
package main

import (
	"context"
	"errors"
	"flag"
	"fmt"
	"io"
	"log/slog"
	"os"
	"os/signal"
	"slices"
	"strings"
	"syscall"

	"github.com/repovouch/repovouch-mcp/internal/api"
	"github.com/repovouch/repovouch-mcp/internal/config"
	"github.com/repovouch/repovouch-mcp/internal/server"
	"github.com/repovouch/repovouch-mcp/internal/tools"
	"github.com/repovouch/repovouch-mcp/internal/version"
)

func main() {
	os.Exit(run(os.Args[1:], os.Getenv, os.Stdout, os.Stderr))
}

func run(args []string, getenv func(string) string, stdout, stderr io.Writer) int {
	cfg, err := config.Load(args, getenv, stderr)
	if err != nil {
		if errors.Is(err, flag.ErrHelp) {
			return 0
		}
		// One-line explanation on stderr, non-zero exit (mcp-api.md 2).
		fmt.Fprintln(stderr, "repovouch-mcp: "+err.Error())
		return 2
	}
	if cfg.ShowVersion {
		fmt.Fprintln(stdout, "repovouch-mcp "+version.Version)
		return 0
	}

	logger := slog.New(slog.NewTextHandler(stderr, &slog.HandlerOptions{Level: cfg.LogLevel}))

	// Passthrough: each MCP HTTP request brings its own token (mcp-api.md 10);
	// a call without one must fail instead of falling back to anything.
	passthrough := cfg.Auth == config.AuthPassthrough && cfg.Command == ""
	if cfg.APITokenIgnored {
		logger.Warn(config.EnvAPIToken + " is set but ignored: in passthrough mode every MCP client sends its own token")
	}
	client, err := api.New(api.Options{
		ServerURL:           cfg.ServerURL,
		Token:               cfg.APIToken,
		RequireContextToken: passthrough,
		UserAgent:           version.UserAgent(),
		Timeout:             cfg.HTTPTimeout,
		Logger:              logger,
	})
	if err != nil {
		fmt.Fprintln(stderr, "repovouch-mcp: "+err.Error())
		return 2
	}

	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	if cfg.Command == "doctor" {
		return doctor(ctx, client, cfg, stdout, stderr)
	}

	// No network calls at startup (mcp-api.md 2): reachability and token
	// validity surface on the first tool call.
	svc := tools.NewService(client, logger)
	svc.Passthrough = passthrough
	// The SDK logs session lifecycle events at info level; keep them out of
	// the user's MCP host log unless debugging.
	sdkLevel := max(cfg.LogLevel, slog.LevelWarn)
	if cfg.LogLevel <= slog.LevelDebug {
		sdkLevel = slog.LevelDebug
	}
	sdkLogger := slog.New(slog.NewTextHandler(stderr, &slog.HandlerOptions{Level: sdkLevel}))
	mcpServer := server.New(svc, sdkLogger)
	logger.Debug("starting", "version", version.Version, "config", cfg.String())

	switch cfg.Transport {
	case config.TransportHTTP:
		err = server.RunHTTP(ctx, mcpServer, cfg, logger)
	default:
		err = server.RunStdio(ctx, mcpServer)
	}
	if err != nil && !errors.Is(err, context.Canceled) {
		logger.Error("server stopped", "error", err)
		return 1
	}
	return 0
}

// doctor checks the configuration against the server (GET /info and
// GET /token) and prints a short report. It never prints the token.
func doctor(ctx context.Context, c *api.Client, cfg config.Config, stdout, stderr io.Writer) int {
	fmt.Fprintf(stdout, "repovouch-mcp %s\nServer: %s\n", version.Version, cfg.ServerURL)

	info, err := c.Info(ctx)
	if err != nil {
		fmt.Fprintf(stderr, "FAIL GET /api/v1/info: %v\n", err)
		return 1
	}
	fmt.Fprintf(stdout, "OK   instance %q, API %s, server %s, engine %s\n", info.Name, info.APIVersion, info.ServerVersion, info.EngineVersion)
	hosts := make([]string, 0, len(info.SupportedHosts))
	for _, h := range info.SupportedHosts {
		hosts = append(hosts, h.Host)
	}
	fmt.Fprintf(stdout, "     supported hosts: %s (default %s)\n", strings.Join(hosts, ", "), info.DefaultHost)
	if info.Review.Available {
		fmt.Fprintf(stdout, "     reviewer: %s\n", info.Review.Model)
	} else {
		fmt.Fprintln(stdout, "     reviewer: unavailable (new checks are refused; existing results can still be read)")
	}
	if info.WebBaseURL != nil {
		fmt.Fprintf(stdout, "     website: %s\n", *info.WebBaseURL)
	} else {
		fmt.Fprintln(stdout, "     website: none (tool results will not contain links)")
	}

	tok, err := c.Token(ctx)
	if err != nil {
		fmt.Fprintf(stderr, "FAIL GET /api/v1/token: %v\n", err)
		return 1
	}
	t := tok.Value.Token
	fmt.Fprintf(stdout, "OK   token %q (%s), scopes %s\n", t.Name, t.Prefix+"...", strings.Join(t.Scopes, ", "))
	u := tok.Value.Usage
	fmt.Fprintf(stdout, "     reads: %d of %d left (resets %s); checks: %d of %d left (resets %s)\n",
		u.Read.Remaining, u.Read.Limit, u.Read.ResetAt, u.Checks.Remaining, u.Checks.Limit, u.Checks.ResetAt)
	admin := slices.Contains(t.Scopes, "admin")
	for _, need := range []string{"read", "request"} {
		if !admin && !slices.Contains(t.Scopes, need) {
			fmt.Fprintf(stderr, "WARN the token lacks scope %q; the MCP needs read and request\n", need)
			return 1
		}
	}
	if admin {
		fmt.Fprintln(stderr, "WARN the token has the admin scope; operators should give the MCP a token with only read and request")
	}
	return 0
}
