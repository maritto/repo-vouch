package tools

import (
	"context"
	"errors"
	"fmt"
	"sort"
	"strings"
	"time"

	"github.com/repovouch/repovouch-mcp/internal/api"
)

// Error rendering per mcp-api.md section 8.5:
//
//	RepoVouch error ({code}, HTTP {status}): {detail}
//	{advice}
//
// Tool errors carry isError: true, a single text block and no
// structuredContent.

const (
	adviceArguments    = "Fix the arguments and call the tool again. Pass the repository as host/owner/name and the branch, tag or commit separately in ref."
	adviceUnknownModel = "Call list_models for the model IDs this server offers, or omit models to use the default model."
	adviceUnauthorized = "The configured REPOVOUCH_API_TOKEN was rejected. Ask the user to check the token with the server operator. Do not retry."
	adviceForbidden    = "The configured token lacks the scope needed for this tool. Ask the user to request a token with scopes read and request."
	// Passthrough mode (mcp-api.md 10.3): the token comes from the MCP
	// client's own configuration, not from REPOVOUCH_API_TOKEN.
	adviceUnauthorizedPassthrough = "The API token sent by this MCP client (the Authorization header in its MCP server configuration) was rejected. Ask the user to check the token with the server operator. Do not retry."
	adviceForbiddenPassthrough    = "The API token sent by this MCP client lacks the scope needed for this tool. Ask the user to request a token with scopes read and request."
	adviceNotFound                = "No such request or report on this server. Check the ID."
	adviceChecksUnavailable       = "This RepoVouch server cannot run new checks at the moment. Existing results can still be read with check_repository. Do not retry; tell the user."
	// Not in the contract: the closing sentence for problem codes the table
	// does not cover (open enum, shared-model.md 1.1) and for responses that
	// are not RepoVouch API responses at all.
	noVerdict     = "There is NO VERDICT for the repository; do not assume it is safe."
	adviceGeneric = "The RepoVouch server rejected the request. " + noVerdict
)

func adviceUnreachable(host string) string {
	return fmt.Sprintf("The RepoVouch server at %s could not be reached. %s", host, noVerdict)
}

// errorText renders err as the text of a tool error.
func (s *Service) errorText(ctx context.Context, err error) string {
	var ae *argError
	if errors.As(err, &ae) {
		// Local validation of the tool input schema. There is no HTTP status;
		// the code mirrors invalid_request.
		return fmt.Sprintf("RepoVouch error (invalid_arguments): %s\n%s", ae.msg, adviceArguments)
	}

	host := s.API.ServerHost()

	if pe, ok := api.AsProblem(err); ok {
		p := pe.Problem
		head := fmt.Sprintf("RepoVouch error (%s, HTTP %d): %s", clean(p.Code), pe.HTTPStatus, clean(pe.DetailOrTitle()))
		if p.Code == api.CodeInvalidRequest && len(p.Errors) > 0 {
			head += " " + clean(formatValidationErrors(p.Errors))
		}
		return head + "\n" + s.advice(ctx, pe, host)
	}

	var ue *api.UnexpectedResponseError
	if errors.As(err, &ue) {
		// Not covered by the contract: a non-2xx response without a problem
		// document, typically a misconfigured REPOVOUCH_SERVER_URL or proxy.
		return fmt.Sprintf("RepoVouch error (unexpected_response, HTTP %d): The server did not answer with a RepoVouch API response. Check that REPOVOUCH_SERVER_URL points to a RepoVouch server.\n%s",
			ue.HTTPStatus, noVerdict)
	}

	cause := err.Error()
	var te *api.TransportError
	if errors.As(err, &te) {
		cause = te.Cause
	}
	return fmt.Sprintf("RepoVouch error (unreachable): %s\n%s", clean(cause), adviceUnreachable(host))
}

func (s *Service) advice(ctx context.Context, pe *api.ProblemError, host string) string {
	p := pe.Problem
	switch p.Code {
	case api.CodeInvalidRepository, api.CodeInvalidRef, api.CodeInvalidRequest:
		return adviceArguments
	case api.CodeUnknownModel:
		return adviceUnknownModel
	case api.CodeUnsupportedHost:
		if hosts := s.supportedHosts(ctx); hosts != "" {
			return "This RepoVouch server only supports: " + hosts + "."
		}
		// /info unavailable: the contract's advice needs supportedHosts.
		return "This RepoVouch server does not support that host."
	case api.CodeUnauthorized:
		if s.Passthrough {
			return adviceUnauthorizedPassthrough
		}
		return adviceUnauthorized
	case api.CodeForbidden:
		if s.Passthrough {
			return adviceForbiddenPassthrough
		}
		return adviceForbidden
	case api.CodeNotFound:
		return adviceNotFound
	case api.CodeRateLimited:
		if p.Bucket == api.BucketChecks {
			return fmt.Sprintf("The daily check quota of this token is used up; it resets at %s. Existing results can still be read with check_repository. Do not retry request_check before then.", s.resetAt(pe))
		}
		return fmt.Sprintf("Too many requests. Wait %d seconds before calling RepoVouch tools again.", retryAfterOr(pe, 60))
	case api.CodeQueueFull:
		return fmt.Sprintf("The server's check queue is full. Try request_check again in %d seconds.", retryAfterOr(pe, 60))
	case api.CodeChecksUnavailable:
		return adviceChecksUnavailable
	}
	if pe.HTTPStatus >= 500 {
		// internal_error, service_unavailable and any other 5xx after retries.
		return adviceUnreachable(host)
	}
	return adviceGeneric
}

func retryAfterOr(pe *api.ProblemError, def int64) int64 {
	if v := pe.RetryAfterSeconds(); v >= 0 {
		return v
	}
	return def
}

func (s *Service) resetAt(pe *api.ProblemError) string {
	if pe.Problem.ResetAt != "" {
		return clean(pe.Problem.ResetAt)
	}
	if v := pe.RetryAfterSeconds(); v >= 0 {
		return s.Clock.Now().UTC().Add(time.Duration(v) * time.Second).Format(time.RFC3339)
	}
	return "the start of the next UTC day"
}

func (s *Service) supportedHosts(ctx context.Context) string {
	info, err := s.API.Info(ctx)
	if err != nil || len(info.SupportedHosts) == 0 {
		return ""
	}
	hosts := make([]string, 0, len(info.SupportedHosts))
	for _, h := range info.SupportedHosts {
		hosts = append(hosts, clean(h.Host))
	}
	return strings.Join(hosts, ", ")
}

func formatValidationErrors(errs map[string][]string) string {
	keys := make([]string, 0, len(errs))
	for k := range errs {
		keys = append(keys, k)
	}
	sort.Strings(keys)
	parts := make([]string, 0, len(keys))
	for _, k := range keys {
		parts = append(parts, k+": "+strings.Join(errs[k], " "))
	}
	return "(" + strings.Join(parts, "; ") + ")"
}
