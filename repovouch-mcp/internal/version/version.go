// Package version holds the build version of repovouch-mcp.
package version

// Version is the MCP build version. It is reported as the MCP server version
// and in the User-Agent header (mcp-api.md sections 3 and 8.1).
//
// Override at build time:
//
//	go build -ldflags "-X github.com/repovouch/repovouch-mcp/internal/version.Version=1.2.3"
var Version = "1.0.0-dev"

// UserAgent returns the User-Agent value sent to the RepoVouch API.
func UserAgent() string {
	return "repovouch-mcp/" + Version
}
