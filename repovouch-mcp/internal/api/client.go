// Package api is the HTTP client for the RepoVouch REST API (mcp-api.md
// sections 3 and 6). It knows the wire format and the retry rules; it makes no
// decisions about safety and does not parse repository input.
package api

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"mime"
	"net"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"sync"
	"time"
)

const (
	// infoTTL is how long GET /api/v1/info is cached (mcp-api.md section 3).
	infoTTL = 10 * time.Minute
	// infoFailureTTL avoids hammering /info when it fails; links are simply
	// left out meanwhile.
	infoFailureTTL = 30 * time.Second
	// maxBodyBytes bounds response bodies. A report holds at most 20 reasons
	// and 100 skipped paths, which is far below this.
	maxBodyBytes = 32 << 20
	// maxReadRetryAfter is the largest Retry-After (seconds) of a read-bucket
	// 429 that is retried once automatically (mcp-api.md section 3).
	maxReadRetryAfter = 5
)

// DefaultRetryDelays are the delays before the first and second retry of
// network errors and 502/503/504 responses (mcp-api.md section 3).
var DefaultRetryDelays = []time.Duration{1 * time.Second, 3 * time.Second}

// Options configures a Client.
type Options struct {
	// ServerURL is the server base URL without /api/v1 and trailing slash.
	ServerURL string
	// Token is the API token secret. A token attached to the request context
	// with WithToken takes precedence.
	Token string
	// RequireContextToken makes every call fail unless its context carries a
	// token (WithToken). Set in passthrough mode, so that a call can never
	// reach the API anonymously or with another client's token.
	RequireContextToken bool
	// UserAgent is sent with every request.
	UserAgent string
	// Timeout bounds each HTTP call (one attempt). Zero means 30 seconds.
	Timeout time.Duration
	// Logger receives debug logs. Nil discards them.
	Logger *slog.Logger

	// The fields below exist for tests.

	// HTTPClient overrides the underlying client. Its CheckRedirect is
	// replaced by the same-origin policy.
	HTTPClient *http.Client
	// RetryDelays overrides DefaultRetryDelays.
	RetryDelays []time.Duration
	// Sleep overrides the context-aware sleep used between retries.
	Sleep func(ctx context.Context, d time.Duration) error
	// Now overrides time.Now for the /info cache.
	Now func() time.Time
}

// Client talks to one RepoVouch server. It is safe for concurrent use.
type Client struct {
	serverURL string
	apiBase   string
	origin    string
	token     string
	needCtx   bool
	userAgent string
	http      *http.Client
	logger    *slog.Logger
	delays    []time.Duration
	sleep     func(ctx context.Context, d time.Duration) error
	now       func() time.Time

	infoMu      sync.Mutex
	info        *ServerInfo
	infoErr     error
	infoFetched time.Time
}

// New creates a Client. It performs no network calls.
func New(o Options) (*Client, error) {
	u, err := url.Parse(o.ServerURL)
	if err != nil || u.Scheme == "" || u.Host == "" {
		return nil, fmt.Errorf("invalid server URL %q", o.ServerURL)
	}
	c := &Client{
		serverURL: strings.TrimRight(o.ServerURL, "/"),
		origin:    originOf(u),
		token:     o.Token,
		needCtx:   o.RequireContextToken,
		userAgent: o.UserAgent,
		logger:    o.Logger,
		delays:    o.RetryDelays,
		sleep:     o.Sleep,
		now:       o.Now,
	}
	c.apiBase = c.serverURL + "/api/v1"
	if c.logger == nil {
		c.logger = slog.New(slog.NewTextHandler(io.Discard, nil))
	}
	if c.delays == nil {
		c.delays = DefaultRetryDelays
	}
	if c.sleep == nil {
		c.sleep = sleepCtx
	}
	if c.now == nil {
		c.now = time.Now
	}
	timeout := o.Timeout
	if timeout <= 0 {
		timeout = 30 * time.Second
	}
	if o.HTTPClient != nil {
		hc := *o.HTTPClient
		c.http = &hc
	} else {
		c.http = &http.Client{Timeout: timeout}
	}
	c.http.CheckRedirect = c.checkRedirect
	return c, nil
}

type tokenKey struct{}

// WithToken returns a context whose API calls authenticate with token instead
// of the client's configured token. Used by the streamable HTTP transport in
// passthrough mode, where each MCP client brings its own token.
func WithToken(ctx context.Context, token string) context.Context {
	return context.WithValue(ctx, tokenKey{}, token)
}

// ErrNoToken is returned when RequireContextToken is set and a call's context
// carries no token.
var ErrNoToken = errors.New("no API token for this request")

func (c *Client) tokenFor(ctx context.Context) (string, error) {
	if t, ok := ctx.Value(tokenKey{}).(string); ok && t != "" {
		return t, nil
	}
	if c.needCtx || c.token == "" {
		return "", ErrNoToken
	}
	return c.token, nil
}

// ServerHost returns the host (with port, if any) of the configured server URL.
func (c *Client) ServerHost() string {
	u, err := url.Parse(c.serverURL)
	if err != nil {
		return c.serverURL
	}
	return u.Host
}

func originOf(u *url.URL) string {
	host := strings.ToLower(u.Hostname())
	port := u.Port()
	scheme := strings.ToLower(u.Scheme)
	if port == "" {
		switch scheme {
		case "https":
			port = "443"
		case "http":
			port = "80"
		}
	}
	return scheme + "://" + net.JoinHostPort(host, port)
}

// checkRedirect refuses redirects to a different origin, which would leak the
// token (mcp-api.md section 3). Same-origin redirects are followed.
func (c *Client) checkRedirect(req *http.Request, via []*http.Request) error {
	if originOf(req.URL) != c.origin {
		return fmt.Errorf("refused redirect to a different origin (%s)", req.URL.Host)
	}
	if len(via) >= 5 {
		return errors.New("too many redirects")
	}
	return nil
}

func sleepCtx(ctx context.Context, d time.Duration) error {
	if d <= 0 {
		return ctx.Err()
	}
	t := time.NewTimer(d)
	defer t.Stop()
	select {
	case <-ctx.Done():
		return ctx.Err()
	case <-t.C:
		return nil
	}
}

// Response carries a decoded value together with its raw JSON body and the
// response metadata.
type Response[T any] struct {
	Value  T
	Raw    json.RawMessage
	Status int
	Header http.Header
}

// LookupParams are the inputs of GET /api/v1/lookup. Empty Ref and RefType are
// omitted from the query.
type LookupParams struct {
	Repository string
	Ref        string
	RefType    string
}

// SubmitParams are the inputs of POST /api/v1/check-requests. Empty Ref,
// RefType and Models are omitted from the body. The MCP never sends force or
// proof.
type SubmitParams struct {
	Repository string
	Ref        string
	RefType    string
	Models     []string
}

// Info returns GET /api/v1/info, cached for 10 minutes (mcp-api.md section 3).
// A failed fetch is remembered briefly so that a broken /info does not add
// latency to every tool call.
func (c *Client) Info(ctx context.Context) (*ServerInfo, error) {
	c.infoMu.Lock()
	defer c.infoMu.Unlock()
	now := c.now()
	if c.info != nil && now.Sub(c.infoFetched) < infoTTL {
		return c.info, nil
	}
	if c.infoErr != nil && now.Sub(c.infoFetched) < infoFailureTTL {
		return nil, c.infoErr
	}
	resp, err := getJSON[ServerInfo](ctx, c, "/info", nil)
	if err != nil {
		// The cache is shared by every MCP client in passthrough mode. /info
		// ignores Authorization (mcp-api.md 6.1), but should a proxy reject
		// one client's token, that must not hide links from the others.
		if pe, ok := AsProblem(err); !ok || (pe.HTTPStatus != http.StatusUnauthorized && pe.HTTPStatus != http.StatusForbidden) {
			c.infoFetched = c.now()
			c.info, c.infoErr = nil, err
		}
		return nil, err
	}
	c.infoFetched = c.now()
	c.info, c.infoErr = &resp.Value, nil
	return c.info, nil
}

// WebBaseURL returns ServerInfo.webBaseUrl without trailing slash, or "" when
// no website is deployed or /info is unavailable.
func (c *Client) WebBaseURL(ctx context.Context) string {
	info, err := c.Info(ctx)
	if err != nil {
		c.logger.Debug("info unavailable, links omitted", "error", err)
		return ""
	}
	if info.WebBaseURL == nil {
		return ""
	}
	return strings.TrimRight(strings.TrimSpace(*info.WebBaseURL), "/")
}

// Lookup calls GET /api/v1/lookup (mcp-api.md 6.2).
func (c *Client) Lookup(ctx context.Context, p LookupParams) (*Response[LookupResult], error) {
	q := url.Values{}
	q.Set("repository", p.Repository)
	if p.Ref != "" {
		q.Set("ref", p.Ref)
	}
	if p.RefType != "" {
		q.Set("refType", p.RefType)
	}
	return getJSON[LookupResult](ctx, c, "/lookup", q)
}

// SubmitCheck calls POST /api/v1/check-requests (mcp-api.md 6.3).
func (c *Client) SubmitCheck(ctx context.Context, p SubmitParams) (*Response[SubmitCheckResponse], error) {
	body := map[string]any{"repository": p.Repository}
	if p.Ref != "" {
		body["ref"] = p.Ref
	}
	if p.RefType != "" {
		body["refType"] = p.RefType
	}
	if len(p.Models) > 0 {
		body["models"] = p.Models
	}
	b, err := json.Marshal(body)
	if err != nil {
		return nil, err
	}
	status, header, raw, err := c.do(ctx, http.MethodPost, "/check-requests", nil, b)
	if err != nil {
		return nil, err
	}
	return decode[SubmitCheckResponse](status, header, raw)
}

// GetCheckRequest calls GET /api/v1/check-requests/{requestId} (mcp-api.md 6.4).
func (c *Client) GetCheckRequest(ctx context.Context, requestID string) (*Response[CheckRequest], error) {
	return getJSON[CheckRequest](ctx, c, "/check-requests/"+url.PathEscape(requestID), nil)
}

// GetReport calls GET /api/v1/reports/{reportId} (mcp-api.md 6.5).
func (c *Client) GetReport(ctx context.Context, reportID string) (*Response[Report], error) {
	return getJSON[Report](ctx, c, "/reports/"+url.PathEscape(reportID), nil)
}

// GetModels calls GET /api/v1/models (mcp-api.md 6.7).
func (c *Client) GetModels(ctx context.Context) (*Response[ModelList], error) {
	return getJSON[ModelList](ctx, c, "/models", nil)
}

// Token calls GET /api/v1/token (mcp-api.md 6.6). Used for diagnostics only.
func (c *Client) Token(ctx context.Context) (*Response[TokenInfo], error) {
	return getJSON[TokenInfo](ctx, c, "/token", nil)
}

func getJSON[T any](ctx context.Context, c *Client, path string, q url.Values) (*Response[T], error) {
	status, header, raw, err := c.do(ctx, http.MethodGet, path, q, nil)
	if err != nil {
		return nil, err
	}
	return decode[T](status, header, raw)
}

func decode[T any](status int, header http.Header, raw []byte) (*Response[T], error) {
	var v T
	if err := json.Unmarshal(raw, &v); err != nil {
		return nil, &TransportError{Cause: fmt.Sprintf("the server returned an invalid JSON body (HTTP %d)", status), HTTPStatus: status, Err: err}
	}
	return &Response[T]{Value: v, Raw: json.RawMessage(raw), Status: status, Header: header}, nil
}

// do performs one API call with the retry rules of mcp-api.md section 3:
//   - network errors and 502, 503 (except queue_full and checks_unavailable)
//     and 504 are retried up to len(delays) times;
//   - a 429 of the read bucket with Retry-After <= 5 seconds is retried once
//     after that delay;
//   - nothing else is retried.
//
// It returns the status, headers and body of a 2xx response, or an error.
func (c *Client) do(ctx context.Context, method, path string, q url.Values, body []byte) (int, http.Header, []byte, error) {
	target := c.apiBase + path
	if len(q) > 0 {
		target += "?" + q.Encode()
	}
	token, err := c.tokenFor(ctx)
	if err != nil {
		return 0, nil, nil, &TransportError{Cause: method + " /api/v1" + path + ": " + err.Error(), Err: err}
	}
	retries := 0
	retried429 := false
	for {
		status, header, raw, err := c.once(ctx, method, target, path, token, body)
		if err != nil {
			if ctx.Err() == nil && retries < len(c.delays) {
				c.logger.Debug("retrying after transport error", "path", path, "error", err)
				if serr := c.sleep(ctx, c.delays[retries]); serr != nil {
					return 0, nil, nil, transportFromCtx(serr, method, path)
				}
				retries++
				continue
			}
			return 0, nil, nil, err
		}
		if status >= 200 && status < 300 {
			return status, header, raw, nil
		}

		apiErr := responseError(status, header, raw)
		pe, isProblem := AsProblem(apiErr)

		switch {
		case status == http.StatusBadGateway || status == http.StatusServiceUnavailable || status == http.StatusGatewayTimeout:
			// queue_full and checks_unavailable are answers about the queue
			// and the reviewer, not transient failures of the API itself.
			if isProblem && (pe.Problem.Code == CodeQueueFull || pe.Problem.Code == CodeChecksUnavailable) {
				return 0, nil, nil, apiErr
			}
			if retries < len(c.delays) {
				c.logger.Debug("retrying after server error", "path", path, "status", status)
				if serr := c.sleep(ctx, c.delays[retries]); serr != nil {
					return 0, nil, nil, transportFromCtx(serr, method, path)
				}
				retries++
				continue
			}
		case status == http.StatusTooManyRequests && isProblem && !retried429:
			if pe.Problem.Bucket == BucketRead {
				ra := pe.RetryAfterHeader
				if ra < 0 {
					ra = pe.RetryAfterSeconds()
				}
				if ra >= 0 && ra <= maxReadRetryAfter {
					c.logger.Debug("retrying after short read rate limit", "path", path, "retryAfter", ra)
					if serr := c.sleep(ctx, time.Duration(ra)*time.Second); serr != nil {
						return 0, nil, nil, transportFromCtx(serr, method, path)
					}
					retried429 = true
					continue
				}
			}
		}
		return 0, nil, nil, apiErr
	}
}

func transportFromCtx(err error, method, path string) error {
	return &TransportError{Cause: fmt.Sprintf("%s /api/v1%s: %v", method, path, err), Err: err}
}

func (c *Client) once(ctx context.Context, method, target, path, token string, body []byte) (int, http.Header, []byte, error) {
	var rdr io.Reader
	if body != nil {
		rdr = bytes.NewReader(body)
	}
	req, err := http.NewRequestWithContext(ctx, method, target, rdr)
	if err != nil {
		return 0, nil, nil, &TransportError{Cause: "could not build request: " + err.Error(), Err: err}
	}
	req.Header.Set("Authorization", "Bearer "+token)
	req.Header.Set("Accept", "application/json")
	req.Header.Set("User-Agent", c.userAgent)
	if body != nil {
		req.Header.Set("Content-Type", "application/json")
	}

	start := time.Now()
	resp, err := c.http.Do(req)
	if err != nil {
		return 0, nil, nil, &TransportError{Cause: method + " /api/v1" + path + ": " + shortNetError(err), Err: err}
	}
	defer resp.Body.Close()
	raw, err := io.ReadAll(io.LimitReader(resp.Body, maxBodyBytes+1))
	if err != nil {
		return 0, nil, nil, &TransportError{Cause: method + " /api/v1" + path + ": reading response: " + shortNetError(err), HTTPStatus: resp.StatusCode, Err: err}
	}
	if len(raw) > maxBodyBytes {
		return 0, nil, nil, &TransportError{Cause: "response body too large", HTTPStatus: resp.StatusCode}
	}
	c.logger.Debug("api call", "method", method, "path", path, "status", resp.StatusCode,
		"requestId", resp.Header.Get("X-Request-Id"), "durationMs", time.Since(start).Milliseconds(),
		"rateLimitRemaining", resp.Header.Get("RateLimit-Remaining"))
	return resp.StatusCode, resp.Header, raw, nil
}

// shortNetError strips the request URL from *url.Error messages; the URL is
// already known to the caller and only adds noise.
func shortNetError(err error) string {
	var ue *url.Error
	if errors.As(err, &ue) {
		if ue.Timeout() {
			return "the request timed out"
		}
		return ue.Err.Error()
	}
	return err.Error()
}

// responseError converts a non-2xx response into an error value.
func responseError(status int, header http.Header, raw []byte) error {
	ct := header.Get("Content-Type")
	retryAfter := parseRetryAfter(header.Get("Retry-After"))
	if isJSONContentType(ct) || len(bytes.TrimSpace(raw)) > 0 && bytes.TrimSpace(raw)[0] == '{' {
		var p Problem
		if err := json.Unmarshal(raw, &p); err == nil && p.Code != "" {
			if p.Status == 0 {
				p.Status = status
			}
			return &ProblemError{HTTPStatus: status, Problem: p, RetryAfterHeader: retryAfter}
		}
	}
	if status >= 500 {
		return &TransportError{Cause: fmt.Sprintf("HTTP %d %s", status, http.StatusText(status)), HTTPStatus: status}
	}
	if status == http.StatusUnauthorized || status == http.StatusForbidden {
		// A bare 401/403 (e.g. from a reverse proxy in front of the API) still
		// means the token was rejected or lacks access; report it as such.
		p := Problem{Code: CodeUnauthorized, Status: status, Title: "Unauthorized", Detail: "The server rejected the API token."}
		if status == http.StatusForbidden {
			p = Problem{Code: CodeForbidden, Status: status, Title: "Forbidden", Detail: "The API token is not allowed to perform this request."}
		}
		return &ProblemError{HTTPStatus: status, Problem: p, RetryAfterHeader: retryAfter}
	}
	if status == http.StatusTooManyRequests {
		// A 429 without a problem document (e.g. from a reverse proxy) is still
		// a rate limit; synthesize a problem so it is rendered as one.
		p := Problem{Code: CodeRateLimited, Status: status, Title: "Rate limit exceeded", Detail: "Too many requests."}
		if retryAfter >= 0 {
			p.RetryAfterSeconds = &retryAfter
		}
		return &ProblemError{HTTPStatus: status, Problem: p, RetryAfterHeader: retryAfter}
	}
	return &UnexpectedResponseError{HTTPStatus: status, ContentType: ct}
}

func isJSONContentType(ct string) bool {
	mt, _, err := mime.ParseMediaType(ct)
	if err != nil {
		return false
	}
	return mt == "application/json" || mt == "application/problem+json" || strings.HasSuffix(mt, "+json")
}

// parseRetryAfter parses a Retry-After header as delta-seconds or HTTP date.
// It returns -1 when absent or unparseable.
func parseRetryAfter(v string) int64 {
	v = strings.TrimSpace(v)
	if v == "" {
		return -1
	}
	if n, err := strconv.ParseInt(v, 10, 64); err == nil && n >= 0 {
		return n
	}
	if t, err := http.ParseTime(v); err == nil {
		d := time.Until(t)
		if d < 0 {
			return 0
		}
		return int64(d.Round(time.Second) / time.Second)
	}
	return -1
}

// ParseRetryAfter is exported for callers that read Retry-After from a
// successful response (GET check-requests sends it while not terminal).
func ParseRetryAfter(v string) int64 { return parseRetryAfter(v) }
