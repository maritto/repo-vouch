package api

import (
	"errors"
	"fmt"
)

// Problem codes (open enum, shared-model.md section 10.3).
const (
	CodeInvalidRequest     = "invalid_request"
	CodeInvalidRepository  = "invalid_repository"
	CodeInvalidRef         = "invalid_ref"
	CodeUnknownModel       = "unknown_model"
	CodeUnauthorized       = "unauthorized"
	CodeForbidden          = "forbidden"
	CodeNotFound           = "not_found"
	CodeConflict           = "conflict"
	CodeUnsupportedHost    = "unsupported_host"
	CodeRateLimited        = "rate_limited"
	CodeInternalError      = "internal_error"
	CodeQueueFull          = "queue_full"
	CodeChecksUnavailable  = "checks_unavailable"
	CodeServiceUnavailable = "service_unavailable"
)

// Rate-limit buckets (shared-model.md section 10.4).
const (
	BucketRead   = "read"
	BucketChecks = "checks"
)

// Problem is an RFC 9457 problem document (shared-model.md section 10.3),
// including the extra members of rate_limited and queue_full (10.4).
type Problem struct {
	Type     string              `json:"type"`
	Title    string              `json:"title"`
	Status   int                 `json:"status"`
	Detail   string              `json:"detail"`
	Instance string              `json:"instance"`
	Code     string              `json:"code"`
	TraceID  string              `json:"traceId"`
	Errors   map[string][]string `json:"errors"`

	// rate_limited members.
	Bucket            string `json:"bucket"`
	Limit             *int64 `json:"limit"`
	RetryAfterSeconds *int64 `json:"retryAfterSeconds"`
	ResetAt           string `json:"resetAt"`
}

// ProblemError is returned when the API answers with a problem document.
type ProblemError struct {
	// HTTPStatus is the HTTP status code of the response.
	HTTPStatus int
	// Problem is the decoded problem document.
	Problem Problem
	// RetryAfterHeader is the Retry-After header in seconds, or -1 if absent.
	RetryAfterHeader int64
}

func (e *ProblemError) Error() string {
	return fmt.Sprintf("RepoVouch API error %s (HTTP %d): %s", e.Problem.Code, e.HTTPStatus, e.DetailOrTitle())
}

// DetailOrTitle returns the problem detail, falling back to the title.
func (e *ProblemError) DetailOrTitle() string {
	if e.Problem.Detail != "" {
		return e.Problem.Detail
	}
	if e.Problem.Title != "" {
		return e.Problem.Title
	}
	return "no details given"
}

// RetryAfterSeconds returns the retry delay: the retryAfterSeconds problem
// member, else the Retry-After header, else -1.
func (e *ProblemError) RetryAfterSeconds() int64 {
	if e.Problem.RetryAfterSeconds != nil && *e.Problem.RetryAfterSeconds >= 0 {
		return *e.Problem.RetryAfterSeconds
	}
	return e.RetryAfterHeader
}

// TransportError is returned when the API could not be reached or did not
// answer with something this client understands: network errors, timeouts,
// refused redirects, 5xx responses without a problem document, and
// undecodable bodies.
type TransportError struct {
	// Cause is a short, token-free description of what went wrong.
	Cause string
	// HTTPStatus is the response status if a response was received, else 0.
	HTTPStatus int
	// Err is the underlying error, if any.
	Err error
}

func (e *TransportError) Error() string { return "RepoVouch server unreachable: " + e.Cause }
func (e *TransportError) Unwrap() error { return e.Err }

// UnexpectedResponseError is returned for a non-2xx, non-5xx response without
// a problem document (for example an HTML 404 page from a misconfigured
// reverse proxy). The contract does not define this case; see the tools
// package for how it is rendered.
type UnexpectedResponseError struct {
	HTTPStatus  int
	ContentType string
}

func (e *UnexpectedResponseError) Error() string {
	return fmt.Sprintf("unexpected HTTP %d response without a RepoVouch problem document (Content-Type %q)", e.HTTPStatus, e.ContentType)
}

// AsProblem unwraps err into a *ProblemError.
func AsProblem(err error) (*ProblemError, bool) {
	var pe *ProblemError
	ok := errors.As(err, &pe)
	return pe, ok
}
