package api_test

import (
	"context"
	"errors"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/repovouch/repovouch-mcp/internal/api"
	"github.com/repovouch/repovouch-mcp/internal/apitest"
)

type sleepRecorder struct {
	mu     sync.Mutex
	sleeps []time.Duration
}

func (s *sleepRecorder) sleep(_ context.Context, d time.Duration) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.sleeps = append(s.sleeps, d)
	return nil
}

func (s *sleepRecorder) got() []time.Duration {
	s.mu.Lock()
	defer s.mu.Unlock()
	return append([]time.Duration(nil), s.sleeps...)
}

func newClient(t *testing.T, serverURL string) (*api.Client, *sleepRecorder) {
	t.Helper()
	rec := &sleepRecorder{}
	c, err := api.New(api.Options{
		ServerURL: serverURL,
		Token:     apitest.Token,
		UserAgent: "repovouch-mcp/test",
		Timeout:   5 * time.Second,
		Sleep:     rec.sleep,
	})
	if err != nil {
		t.Fatal(err)
	}
	return c, rec
}

func assertNoToken(t *testing.T, err error) {
	t.Helper()
	if err != nil && strings.Contains(err.Error(), apitest.Token) {
		t.Fatalf("error message leaks the token: %v", err)
	}
}

func TestLookupConfirmedSendsContractHeadersAndQuery(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("GET /api/v1/lookup", apitest.JSON(apitest.LookupConfirmedJSON))
	c, _ := newClient(t, srv.URL)

	resp, err := c.Lookup(context.Background(), api.LookupParams{
		Repository: "github.com/acme-labs/fast-json", Ref: apitest.CheckedSHA, RefType: "commit",
	})
	if err != nil {
		t.Fatal(err)
	}
	l := resp.Value
	if l.Match != api.MatchConfirmed || l.Report == nil || l.Report.ID != apitest.ReportID || l.Report.Verdict != api.VerdictScary {
		t.Fatalf("unexpected lookup: %+v", l)
	}
	// With match = confirmed the lookup carries the full report.
	if rep := l.Report; rep.Coverage.FilesReviewed != 212 || rep.Model != "claude-opus-5-5" || len(rep.Reasons) != 2 || len(rep.Skipped) != 3 {
		t.Fatalf("unexpected report: %+v", rep)
	}
	if loc := l.Report.Reasons[0].Locations[1]; loc.Path != "package.json" || *loc.StartLine != 9 || *loc.EndLine != 9 || loc.URL == nil {
		t.Fatalf("location not decoded: %+v", loc)
	}

	reqs := srv.Requests()
	if len(reqs) != 1 {
		t.Fatalf("want 1 request, got %d", len(reqs))
	}
	r := reqs[0]
	if got := r.Header.Get("Authorization"); got != "Bearer "+apitest.Token {
		t.Errorf("Authorization = %q", got)
	}
	if got := r.Header.Get("Accept"); got != "application/json" {
		t.Errorf("Accept = %q", got)
	}
	if got := r.Header.Get("User-Agent"); got != "repovouch-mcp/test" {
		t.Errorf("User-Agent = %q", got)
	}
	if r.Header.Get("Content-Type") != "" {
		t.Errorf("GET must not send Content-Type")
	}
	if !strings.Contains(r.Query, "repository=github.com%2Facme-labs%2Ffast-json") {
		t.Errorf("repository not URL-encoded: %q", r.Query)
	}
	q, _ := url.ParseQuery(r.Query)
	if q.Get("ref") != apitest.CheckedSHA || q.Get("refType") != "commit" {
		t.Errorf("query = %q", r.Query)
	}
}

func TestLookupOmitsEmptyRefAndDecodesOtherOutcomes(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("GET /api/v1/lookup",
		apitest.JSON(apitest.LookupRefUnconfirmedJSON),
		apitest.JSON(apitest.LookupRepositoryUncheckedJSON))
	c, _ := newClient(t, srv.URL)

	resp, err := c.Lookup(context.Background(), api.LookupParams{Repository: "github.com/acme-labs/fast-json", Ref: apitest.UncheckedSHA})
	if err != nil {
		t.Fatal(err)
	}
	l := resp.Value
	if l.Match != api.MatchRefUnconfirmed || *l.Reason != api.ReasonCommitNotChecked {
		t.Fatalf("unexpected: %+v", l)
	}
	if l.Related == nil || l.Related.DefaultBranchReport == nil || l.Related.LatestReport == nil || l.Related.ReportedCommitCount != 1 {
		t.Fatalf("related not decoded: %+v", l.Related)
	}
	if !l.CanRequestCheck || l.Report != nil {
		t.Fatalf("unexpected canRequestCheck/report")
	}

	resp, err = c.Lookup(context.Background(), api.LookupParams{Repository: "https://github.com/someone/brand-new-tool"})
	if err != nil {
		t.Fatal(err)
	}
	l = resp.Value
	if l.Match != api.MatchRepositoryUnchecked || l.Repository.ID != nil || l.Ref.Type != api.RefDefaultBranch || l.Ref.Name != nil {
		t.Fatalf("unexpected: %+v", l)
	}

	reqs := srv.Requests()
	q, _ := url.ParseQuery(reqs[0].Query)
	if _, ok := q["refType"]; ok {
		t.Errorf("empty refType must be omitted: %q", reqs[0].Query)
	}
	q, _ = url.ParseQuery(reqs[1].Query)
	if _, ok := q["ref"]; ok {
		t.Errorf("empty ref must be omitted: %q", reqs[1].Query)
	}
	if q.Get("repository") != "https://github.com/someone/brand-new-tool" {
		t.Errorf("repository must be passed through unchanged: %q", reqs[1].Query)
	}
}

func TestSubmitCheck(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("POST /api/v1/check-requests",
		apitest.Reply{Status: http.StatusAccepted, Body: apitest.SubmitCreatedJSON, Headers: map[string]string{"Location": "/api/v1/check-requests/" + apitest.RequestID}},
		apitest.JSON(apitest.SubmitAlreadyCurrentJSON))
	c, _ := newClient(t, srv.URL)

	resp, err := c.SubmitCheck(context.Background(), api.SubmitParams{Repository: "github.com/acme-labs/fast-json", Ref: apitest.UncheckedSHA, RefType: "commit"})
	if err != nil {
		t.Fatal(err)
	}
	if resp.Status != http.StatusAccepted || resp.Value.Disposition != api.DispositionCreated || resp.Value.Request.ID != apitest.RequestID {
		t.Fatalf("unexpected: %d %+v", resp.Status, resp.Value)
	}
	if resp.Value.Request.Status != api.StatusQueued || *resp.Value.Request.QueuePosition != 3 || *resp.Value.Request.PollAfterSeconds != 10 {
		t.Fatalf("unexpected request: %+v", resp.Value.Request)
	}

	resp, err = c.SubmitCheck(context.Background(), api.SubmitParams{Repository: "acme-labs/fast-json"})
	if err != nil {
		t.Fatal(err)
	}
	if resp.Value.Disposition != api.DispositionAlreadyCurrent || resp.Value.Request.Report == nil {
		t.Fatalf("unexpected: %+v", resp.Value)
	}

	reqs := srv.Requests()
	if ct := reqs[0].Header.Get("Content-Type"); ct != "application/json" {
		t.Errorf("Content-Type = %q", ct)
	}
	if want := `{"ref":"` + apitest.UncheckedSHA + `","refType":"commit","repository":"github.com/acme-labs/fast-json"}`; reqs[0].Body != want {
		t.Errorf("body = %s, want %s", reqs[0].Body, want)
	}
	if want := `{"repository":"acme-labs/fast-json"}`; reqs[1].Body != want {
		t.Errorf("body = %s, want %s (no ref, refType, force or proof)", reqs[1].Body, want)
	}
}

func TestGetCheckRequestAndReport(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("GET /api/v1/check-requests/"+apitest.FailedReqID, apitest.JSON(apitest.CheckRequestFailedJSON))
	srv.On("GET /api/v1/check-requests/"+apitest.RequestID, apitest.Reply{Status: 200, Body: apitest.CheckRequestRunningJSON, Headers: map[string]string{"Retry-After": "3"}})
	srv.On("GET /api/v1/reports/"+apitest.ReportID, apitest.JSON(apitest.ReportJSON))
	c, _ := newClient(t, srv.URL)
	ctx := context.Background()

	failed, err := c.GetCheckRequest(ctx, apitest.FailedReqID)
	if err != nil {
		t.Fatal(err)
	}
	if f := failed.Value; f.Status != api.StatusFailed || f.Failure == nil || f.Failure.Code != "ref_not_found" || f.Failure.Retryable || !f.Terminal() {
		t.Fatalf("unexpected: %+v", f)
	}

	running, err := c.GetCheckRequest(ctx, apitest.RequestID)
	if err != nil {
		t.Fatal(err)
	}
	if running.Value.Terminal() || api.ParseRetryAfter(running.Header.Get("Retry-After")) != 3 {
		t.Fatalf("unexpected running state")
	}

	rep, err := c.GetReport(ctx, apitest.ReportID)
	if err != nil {
		t.Fatal(err)
	}
	r := rep.Value
	if r.ID != apitest.ReportID || r.Verdict != api.VerdictScary || r.Summary == "" || r.Coverage.Status != api.CoverageFull || r.StartedAt == "" {
		t.Fatalf("unexpected report: %+v", r)
	}
	if len(r.Reasons) != 2 || r.Reasons[1].Category != "data_exfiltration" || len(r.Skipped) != 3 || r.Skipped[0].Files != 2 {
		t.Fatalf("reasons or skipped not decoded: %+v", r)
	}
}

func TestSubmitCheckSendsModelsOnlyWhenGiven(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("POST /api/v1/check-requests", apitest.Reply{Status: http.StatusAccepted, Body: apitest.SubmitCreatedJSON})
	c, _ := newClient(t, srv.URL)

	if _, err := c.SubmitCheck(context.Background(), api.SubmitParams{Repository: "acme-labs/fast-json", Models: []string{"claude-opus-5-5", "gpt-5"}}); err != nil {
		t.Fatal(err)
	}
	if _, err := c.SubmitCheck(context.Background(), api.SubmitParams{Repository: "acme-labs/fast-json", Models: []string{}}); err != nil {
		t.Fatal(err)
	}
	reqs := srv.Requests()
	if want := `{"models":["claude-opus-5-5","gpt-5"],"repository":"acme-labs/fast-json"}`; reqs[0].Body != want {
		t.Errorf("body = %s, want %s", reqs[0].Body, want)
	}
	if want := `{"repository":"acme-labs/fast-json"}`; reqs[1].Body != want {
		t.Errorf("body = %s, want %s (empty models omitted)", reqs[1].Body, want)
	}
}

func TestGetModelsAndMultiModelReport(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("GET /api/v1/models", apitest.JSON(apitest.ModelsJSON))
	srv.On("GET /api/v1/reports/"+apitest.MultiReportID, apitest.JSON(apitest.ReportMultiJSON))
	c, _ := newClient(t, srv.URL)
	ctx := context.Background()

	models, err := c.GetModels(ctx)
	if err != nil {
		t.Fatal(err)
	}
	if m := models.Value.Models; len(m) != 2 || m[0].ID != "claude-opus-5-5" || !m[0].IsDefault || m[1].Provider != "openai_compatible" || m[1].IsDefault {
		t.Fatalf("unexpected models: %+v", m)
	}
	if r := srv.Requests()[0]; r.Header.Get("Authorization") != "Bearer "+apitest.Token {
		t.Errorf("GET /models must authenticate like the other read calls")
	}

	rep, err := c.GetReport(ctx, apitest.MultiReportID)
	if err != nil {
		t.Fatal(err)
	}
	r := rep.Value
	if r.Votes != (api.VoteTally{Safe: 1, Scary: 1}) || len(r.Reviewers) != 3 || len(r.Reviews) != 3 {
		t.Fatalf("votes, reviewers or reviews not decoded: %+v", r)
	}
	if f := r.Reviewers[2]; f.Status != api.ReviewFailed || f.Model != nil || f.Verdict != nil || *f.FailureCode != "upstream_unavailable" {
		t.Fatalf("failed reviewer: %+v", f)
	}
	if g := r.Reviews[1]; *g.Verdict != api.VerdictSafe || *g.Model != "gpt-5-2026-08-01" || g.Coverage == nil || g.Failure != nil {
		t.Fatalf("gpt-5 review: %+v", g)
	}
	if l := r.Reviews[2]; l.Failure == nil || !l.Failure.Retryable || l.Summary != nil {
		t.Fatalf("failed review: %+v", l)
	}
}

func TestReadRateLimitWithShortRetryAfterIsRetriedOnce(t *testing.T) {
	srv := apitest.NewServer(t)
	limited := apitest.ProblemReply(429, apitest.Problem("rate_limited", 429, "Read limit exceeded.",
		map[string]any{"bucket": "read", "limit": 120, "retryAfterSeconds": 2, "resetAt": "2026-12-13T10:01:00Z"}),
		map[string]string{"Retry-After": "2"})
	srv.On("GET /api/v1/lookup", limited, apitest.JSON(apitest.LookupConfirmedJSON))
	c, rec := newClient(t, srv.URL)

	if _, err := c.Lookup(context.Background(), api.LookupParams{Repository: "acme-labs/fast-json"}); err != nil {
		t.Fatal(err)
	}
	if got := srv.Count("GET /api/v1/lookup"); got != 2 {
		t.Fatalf("want 2 attempts, got %d", got)
	}
	if s := rec.got(); len(s) != 1 || s[0] != 2*time.Second {
		t.Fatalf("sleeps = %v, want [2s]", s)
	}
}

func TestReadRateLimitRetriedOnlyOnce(t *testing.T) {
	srv := apitest.NewServer(t)
	limited := apitest.ProblemReply(429, apitest.Problem("rate_limited", 429, "Read limit exceeded.",
		map[string]any{"bucket": "read", "limit": 120, "retryAfterSeconds": 1, "resetAt": "2026-12-13T10:01:00Z"}),
		map[string]string{"Retry-After": "1"})
	srv.On("GET /api/v1/lookup", limited) // repeated forever
	c, _ := newClient(t, srv.URL)

	_, err := c.Lookup(context.Background(), api.LookupParams{Repository: "acme-labs/fast-json"})
	pe, ok := api.AsProblem(err)
	if !ok || pe.Problem.Code != api.CodeRateLimited || pe.Problem.Bucket != api.BucketRead {
		t.Fatalf("want rate_limited problem, got %v", err)
	}
	if got := srv.Count("GET /api/v1/lookup"); got != 2 {
		t.Fatalf("want exactly 2 attempts, got %d", got)
	}
}

func TestLongReadRateLimitAndChecksQuotaAreNotRetried(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("GET /api/v1/lookup", apitest.ProblemReply(429, apitest.Problem("rate_limited", 429, "Read limit exceeded.",
		map[string]any{"bucket": "read", "limit": 120, "retryAfterSeconds": 30, "resetAt": "2026-12-13T10:01:00Z"}),
		map[string]string{"Retry-After": "30"}))
	// SM 10.4 example: checks quota exhausted. Even a short Retry-After is
	// not retried for the checks bucket.
	srv.On("POST /api/v1/check-requests", apitest.ProblemReply(429, apitest.Problem("rate_limited", 429,
		"Check quota of 50 per day is exhausted. It resets at 2026-12-14T00:00:00Z.",
		map[string]any{"bucket": "checks", "limit": 50, "retryAfterSeconds": 3, "resetAt": "2026-12-14T00:00:00Z"}),
		map[string]string{"Retry-After": "3", "RateLimit-Limit": "50", "RateLimit-Remaining": "0", "RateLimit-Reset": "3"}))
	c, rec := newClient(t, srv.URL)

	_, err := c.Lookup(context.Background(), api.LookupParams{Repository: "acme-labs/fast-json"})
	pe, ok := api.AsProblem(err)
	if !ok || pe.RetryAfterSeconds() != 30 || pe.HTTPStatus != 429 {
		t.Fatalf("unexpected error %v", err)
	}
	_, err = c.SubmitCheck(context.Background(), api.SubmitParams{Repository: "acme-labs/fast-json"})
	pe, ok = api.AsProblem(err)
	if !ok || pe.Problem.Bucket != api.BucketChecks || pe.Problem.ResetAt != "2026-12-14T00:00:00Z" || *pe.Problem.Limit != 50 {
		t.Fatalf("unexpected error %v", err)
	}
	if srv.Count("GET /api/v1/lookup") != 1 || srv.Count("POST /api/v1/check-requests") != 1 || len(rec.got()) != 0 {
		t.Fatalf("nothing should have been retried")
	}
}

func TestProblemErrorsAreNotRetried(t *testing.T) {
	cases := []struct {
		code   string
		status int
	}{
		{"invalid_repository", 400},
		{"invalid_ref", 400},
		{"unauthorized", 401},
		{"forbidden", 403},
		{"not_found", 404},
		{"unsupported_host", 422},
		{"internal_error", 500},
	}
	for _, tc := range cases {
		t.Run(tc.code, func(t *testing.T) {
			srv := apitest.NewServer(t)
			detail := "detail for " + tc.code
			srv.On("GET /api/v1/lookup", apitest.ProblemReply(tc.status, apitest.Problem(tc.code, tc.status, detail, nil), nil))
			c, rec := newClient(t, srv.URL)
			_, err := c.Lookup(context.Background(), api.LookupParams{Repository: "x"})
			pe, ok := api.AsProblem(err)
			if !ok {
				t.Fatalf("want ProblemError, got %T %v", err, err)
			}
			if pe.Problem.Code != tc.code || pe.HTTPStatus != tc.status || pe.DetailOrTitle() != detail || pe.Problem.TraceID == "" {
				t.Fatalf("unexpected problem %+v", pe)
			}
			if srv.Count("GET /api/v1/lookup") != 1 || len(rec.got()) != 0 {
				t.Fatalf("must not retry %s", tc.code)
			}
			assertNoToken(t, err)
		})
	}
}

func TestServerErrorsAreRetriedWithBackoff(t *testing.T) {
	srv := apitest.NewServer(t)
	unavailable := apitest.ProblemReply(503, apitest.Problem("service_unavailable", 503, "Database down.", nil), nil)
	srv.On("POST /api/v1/check-requests", unavailable, apitest.Reply{Status: 504, Body: "<html>gateway timeout</html>", Headers: map[string]string{"Content-Type": "text/html"}},
		apitest.Reply{Status: 202, Body: apitest.SubmitCreatedJSON})
	c, rec := newClient(t, srv.URL)

	resp, err := c.SubmitCheck(context.Background(), api.SubmitParams{Repository: "acme-labs/fast-json"})
	if err != nil {
		t.Fatal(err)
	}
	if resp.Value.Disposition != api.DispositionCreated {
		t.Fatalf("unexpected %+v", resp.Value)
	}
	if got := rec.got(); len(got) != 2 || got[0] != time.Second || got[1] != 3*time.Second {
		t.Fatalf("sleeps = %v, want [1s 3s]", got)
	}
	reqs := srv.Requests()
	for _, r := range reqs {
		if r.Body != `{"repository":"acme-labs/fast-json"}` {
			t.Fatalf("POST body must be resent on retry, got %q", r.Body)
		}
	}
}

func TestServerErrorsGiveUpAfterTwoRetries(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("GET /api/v1/reports/"+apitest.ReportID, apitest.Reply{Status: 502, Body: "bad gateway", Headers: map[string]string{"Content-Type": "text/plain"}})
	c, rec := newClient(t, srv.URL)

	_, err := c.GetReport(context.Background(), apitest.ReportID)
	var te *api.TransportError
	if !errors.As(err, &te) || te.HTTPStatus != 502 {
		t.Fatalf("want TransportError 502, got %T %v", err, err)
	}
	if srv.Count("GET /api/v1/reports/"+apitest.ReportID) != 3 || len(rec.got()) != 2 {
		t.Fatalf("want 3 attempts and 2 sleeps")
	}
}

func TestQueueFullIsNotRetried(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("POST /api/v1/check-requests", apitest.ProblemReply(503, apitest.Problem("queue_full", 503, "The check queue is full.",
		map[string]any{"retryAfterSeconds": 120}), map[string]string{"Retry-After": "120"}))
	c, rec := newClient(t, srv.URL)

	_, err := c.SubmitCheck(context.Background(), api.SubmitParams{Repository: "acme-labs/fast-json"})
	pe, ok := api.AsProblem(err)
	if !ok || pe.Problem.Code != api.CodeQueueFull || pe.RetryAfterSeconds() != 120 {
		t.Fatalf("unexpected %v", err)
	}
	if srv.Count("POST /api/v1/check-requests") != 1 || len(rec.got()) != 0 {
		t.Fatalf("queue_full must not be retried")
	}
}

func TestChecksUnavailableIsNotRetried(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("POST /api/v1/check-requests", apitest.ProblemReply(503, apitest.Problem("checks_unavailable", 503, "No LLM key is configured.", nil), nil))
	c, rec := newClient(t, srv.URL)

	_, err := c.SubmitCheck(context.Background(), api.SubmitParams{Repository: "acme-labs/fast-json"})
	if pe, ok := api.AsProblem(err); !ok || pe.Problem.Code != api.CodeChecksUnavailable {
		t.Fatalf("unexpected %v", err)
	}
	if srv.Count("POST /api/v1/check-requests") != 1 || len(rec.got()) != 0 {
		t.Fatalf("checks_unavailable must not be retried")
	}
}

func TestNonProblemClientErrorIsUnexpectedResponse(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("GET /api/v1/lookup", apitest.Reply{Status: 404, Body: "<html>not found</html>", Headers: map[string]string{"Content-Type": "text/html"}})
	c, _ := newClient(t, srv.URL)
	_, err := c.Lookup(context.Background(), api.LookupParams{Repository: "x"})
	var ue *api.UnexpectedResponseError
	if !errors.As(err, &ue) || ue.HTTPStatus != 404 {
		t.Fatalf("want UnexpectedResponseError, got %T %v", err, err)
	}
}

func TestNetworkErrorIsRetriedThenReported(t *testing.T) {
	srv := httptest.NewServer(http.NotFoundHandler())
	addr := srv.URL
	srv.Close()
	c, rec := newClient(t, addr)

	_, err := c.Lookup(context.Background(), api.LookupParams{Repository: "x"})
	var te *api.TransportError
	if !errors.As(err, &te) || te.HTTPStatus != 0 {
		t.Fatalf("want TransportError, got %T %v", err, err)
	}
	if len(rec.got()) != 2 {
		t.Fatalf("want 2 retries, got %v", rec.got())
	}
	if !strings.Contains(te.Cause, "/api/v1/lookup") {
		t.Errorf("cause should name the endpoint: %q", te.Cause)
	}
	assertNoToken(t, err)
}

func TestCrossOriginRedirectIsRefused(t *testing.T) {
	other := apitest.NewServer(t)
	other.On("GET /api/v1/lookup", apitest.JSON(apitest.LookupConfirmedJSON))
	srv := apitest.NewServer(t)
	srv.On("GET /api/v1/lookup", apitest.Reply{Status: http.StatusFound, Headers: map[string]string{"Location": other.URL + "/api/v1/lookup"}})
	c, _ := newClient(t, srv.URL)

	_, err := c.Lookup(context.Background(), api.LookupParams{Repository: "x"})
	var te *api.TransportError
	if !errors.As(err, &te) || !strings.Contains(te.Cause, "different origin") {
		t.Fatalf("want refused redirect, got %T %v", err, err)
	}
	if n := len(other.Requests()); n != 0 {
		t.Fatalf("the other origin received %d requests (token leak)", n)
	}
	assertNoToken(t, err)
}

func TestSameOriginRedirectIsFollowed(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("GET /api/v1/lookup", apitest.Reply{Status: http.StatusTemporaryRedirect, Headers: map[string]string{"Location": "/api/v1/lookup2"}})
	srv.On("GET /api/v1/lookup2", apitest.JSON(apitest.LookupConfirmedJSON))
	c, _ := newClient(t, srv.URL)
	if _, err := c.Lookup(context.Background(), api.LookupParams{Repository: "x"}); err != nil {
		t.Fatal(err)
	}
	reqs := srv.Requests()
	if got := reqs[1].Header.Get("Authorization"); got != "Bearer "+apitest.Token {
		t.Fatalf("same-origin redirect lost Authorization: %q", got)
	}
}

func TestInfoIsCachedForTenMinutes(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("GET /api/v1/info", apitest.JSON(apitest.InfoJSON))
	now := time.Date(2026, 12, 13, 10, 0, 0, 0, time.UTC)
	c, err := api.New(api.Options{ServerURL: srv.URL, Token: apitest.Token, UserAgent: "t", Now: func() time.Time { return now }})
	if err != nil {
		t.Fatal(err)
	}
	ctx := context.Background()
	if got := c.WebBaseURL(ctx); got != "https://repovouch.example.org" {
		t.Fatalf("WebBaseURL = %q", got)
	}
	now = now.Add(9 * time.Minute)
	info, err := c.Info(ctx)
	if err != nil || info.DefaultHost != "github.com" || len(info.SupportedHosts) != 1 {
		t.Fatalf("info = %+v, %v", info, err)
	}
	if n := srv.Count("GET /api/v1/info"); n != 1 {
		t.Fatalf("want 1 /info call within TTL, got %d", n)
	}
	now = now.Add(2 * time.Minute)
	if _, err := c.Info(ctx); err != nil {
		t.Fatal(err)
	}
	if n := srv.Count("GET /api/v1/info"); n != 2 {
		t.Fatalf("want refetch after TTL, got %d calls", n)
	}
}

func TestWebBaseURLEmptyWhenInfoFailsOrNull(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("GET /api/v1/info", apitest.JSON(apitest.Modify(apitest.InfoJSON, func(m map[string]any) { m["webBaseUrl"] = nil })))
	c, _ := newClient(t, srv.URL)
	if got := c.WebBaseURL(context.Background()); got != "" {
		t.Fatalf("WebBaseURL = %q, want empty", got)
	}

	down := apitest.NewServer(t)
	down.On("GET /api/v1/info", apitest.ProblemReply(500, apitest.Problem("internal_error", 500, "boom", nil), nil))
	c2, _ := newClient(t, down.URL)
	if got := c2.WebBaseURL(context.Background()); got != "" {
		t.Fatalf("WebBaseURL = %q, want empty", got)
	}
}

func TestTokenIntrospection(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("GET /api/v1/token", apitest.JSON(`{
	  "token": {"id":"tok_01JEX9R7A2M5KD8ZQ3VW6TNHB4","name":"laptop-claude","prefix":"rvk_3fJ8mQ2x","scopes":["read","request"],
	            "limits":{"readsPerMinute":120,"checksPerDay":50},"note":null,"createdAt":"2026-12-01T08:00:00Z",
	            "expiresAt":null,"revokedAt":null,"lastUsedAt":"2026-12-13T10:00:12Z"},
	  "usage": {"read":{"limit":120,"remaining":110,"resetAt":"2026-12-13T10:01:00Z"},
	            "checks":{"limit":50,"remaining":49,"resetAt":"2026-12-14T00:00:00Z"}}}`))
	c, _ := newClient(t, srv.URL)
	resp, err := c.Token(context.Background())
	if err != nil {
		t.Fatal(err)
	}
	if resp.Value.Token.Name != "laptop-claude" || resp.Value.Usage.Checks.Remaining != 49 {
		t.Fatalf("unexpected %+v", resp.Value)
	}
}

func TestServerURLWithPathPrefix(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("GET /repovouch/api/v1/reports/"+apitest.ReportID, apitest.JSON(apitest.ReportJSON))
	c, _ := newClient(t, srv.URL+"/repovouch")
	if _, err := c.GetReport(context.Background(), apitest.ReportID); err != nil {
		t.Fatal(err)
	}
}

func TestContextTokenOverridesConfiguredToken(t *testing.T) {
	const other = "rvk_BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB"
	srv := apitest.NewServer(t)
	srv.On("GET /api/v1/lookup", apitest.JSON(apitest.LookupConfirmedJSON))
	c, _ := newClient(t, srv.URL)
	if _, err := c.Lookup(api.WithToken(context.Background(), other), api.LookupParams{Repository: "x"}); err != nil {
		t.Fatal(err)
	}
	if _, err := c.Lookup(context.Background(), api.LookupParams{Repository: "x"}); err != nil {
		t.Fatal(err)
	}
	reqs := srv.Requests()
	if reqs[0].Header.Get("Authorization") != "Bearer "+other || reqs[1].Header.Get("Authorization") != "Bearer "+apitest.Token {
		t.Fatalf("Authorization headers = %q, %q", reqs[0].Header.Get("Authorization"), reqs[1].Header.Get("Authorization"))
	}
}

func TestRequireContextTokenRefusesCallsWithoutOne(t *testing.T) {
	srv := apitest.NewServer(t)
	rec := &sleepRecorder{}
	c, err := api.New(api.Options{ServerURL: srv.URL, RequireContextToken: true, UserAgent: "t", Sleep: rec.sleep})
	if err != nil {
		t.Fatal(err)
	}
	_, err = c.Lookup(context.Background(), api.LookupParams{Repository: "x"})
	if !errors.Is(err, api.ErrNoToken) {
		t.Fatalf("want ErrNoToken, got %v", err)
	}
	if len(srv.Requests()) != 0 || len(rec.got()) != 0 {
		t.Fatalf("no request and no retry expected: %d requests, sleeps %v", len(srv.Requests()), rec.got())
	}
}

func TestBareUnauthorizedAndForbiddenAreProblems(t *testing.T) {
	for status, code := range map[int]string{401: api.CodeUnauthorized, 403: api.CodeForbidden} {
		srv := apitest.NewServer(t)
		srv.On("GET /api/v1/lookup", apitest.Reply{Status: status, Body: "<html>denied</html>", Headers: map[string]string{"Content-Type": "text/html"}})
		c, _ := newClient(t, srv.URL)
		_, err := c.Lookup(context.Background(), api.LookupParams{Repository: "x"})
		pe, ok := api.AsProblem(err)
		if !ok || pe.HTTPStatus != status || pe.Problem.Code != code {
			t.Errorf("HTTP %d: got %T %v", status, err, err)
		}
	}
}

func TestInfoAuthFailureIsNotCached(t *testing.T) {
	srv := apitest.NewServer(t)
	srv.On("GET /api/v1/info", apitest.ProblemReply(401, apitest.Problem("unauthorized", 401, "Bad token.", nil), nil), apitest.JSON(apitest.InfoJSON))
	c, _ := newClient(t, srv.URL)
	if _, err := c.Info(context.Background()); err == nil {
		t.Fatal("want the 401")
	}
	if got := c.WebBaseURL(context.Background()); got != "https://repovouch.example.org" {
		t.Fatalf("another client's 401 must not be cached for everyone: WebBaseURL = %q", got)
	}
}
