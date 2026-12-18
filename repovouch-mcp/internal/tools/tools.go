// Package tools implements the five RepoVouch MCP tools (mcp-api.md
// section 9) independently of the MCP SDK: each handler takes the raw JSON
// arguments and returns the text block, the structuredContent and the error
// flag of the tool result.
package tools

import (
	"context"
	"encoding/json"
	"io"
	"log/slog"
	"time"

	"github.com/repovouch/repovouch-mcp/internal/api"
)

// Tool names (mcp-api.md section 9).
const (
	ToolCheckRepository = "check_repository"
	ToolRequestCheck    = "request_check"
	ToolGetCheckStatus  = "get_check_status"
	ToolGetReport       = "get_report"
	ToolListModels      = "list_models"
)

// suggestedWaitSeconds is the waitSeconds put into get_check_status
// nextActions (mcp-api.md 9.1, 9.2).
const suggestedWaitSeconds = 30

// Result is the outcome of a tool call.
type Result struct {
	// Text is the single text content block.
	Text string
	// Structured is the structuredContent; nil for errors.
	Structured any
	// IsError marks a tool error (mcp-api.md section 8.5).
	IsError bool
}

// Clock abstracts time for the waiting algorithm.
type Clock interface {
	Now() time.Time
	Sleep(ctx context.Context, d time.Duration) error
}

type realClock struct{}

func (realClock) Now() time.Time { return time.Now() }
func (realClock) Sleep(ctx context.Context, d time.Duration) error {
	t := time.NewTimer(d)
	defer t.Stop()
	select {
	case <-ctx.Done():
		return ctx.Err()
	case <-t.C:
		return nil
	}
}

// Service implements the tools on top of an API client.
type Service struct {
	API    *api.Client
	Clock  Clock
	Logger *slog.Logger
	// Passthrough is set when each MCP client supplies its own API token
	// (mcp-api.md 10); it only changes the advice of auth errors.
	Passthrough bool
}

// NewService returns a Service using the real clock.
func NewService(client *api.Client, logger *slog.Logger) *Service {
	if logger == nil {
		logger = slog.New(slog.NewTextHandler(io.Discard, nil))
	}
	return &Service{API: client, Clock: realClock{}, Logger: logger}
}

func (s *Service) fail(ctx context.Context, tool string, err error) Result {
	s.Logger.Info("tool call failed", "tool", tool, "error", err.Error())
	return Result{Text: s.errorText(ctx, err), IsError: true}
}

// ---- check_repository ----

// CheckRepositoryOutput is the structuredContent of check_repository.
type CheckRepositoryOutput struct {
	Lookup     map[string]any `json:"lookup"`
	ReportURL  *string        `json:"reportUrl"`
	NextAction *NextAction    `json:"nextAction"`
}

// CheckRepository implements mcp-api.md 9.1.
func (s *Service) CheckRepository(ctx context.Context, raw json.RawMessage) Result {
	args, err := parseCheckRepository(raw)
	if err != nil {
		return s.fail(ctx, ToolCheckRepository, err)
	}
	resp, err := s.API.Lookup(ctx, api.LookupParams{Repository: args.Repository, Ref: args.Ref, RefType: args.RefType})
	if err != nil {
		return s.fail(ctx, ToolCheckRepository, err)
	}
	generic, err := decodeGeneric(resp.Raw)
	if err != nil {
		return s.fail(ctx, ToolCheckRepository, &api.TransportError{Cause: "invalid lookup response", Err: err})
	}
	l := resp.Value

	var reportURL *string
	if l.Report != nil {
		reportURL = joinURL(s.API.WebBaseURL(ctx), "reports", l.Report.ID)
	}
	next := lookupNextAction(&l, args.repoArgs)
	return Result{
		Text:       renderLookup(&l, reportURL, next),
		Structured: CheckRepositoryOutput{Lookup: generic, ReportURL: reportURL, NextAction: next},
	}
}

// lookupNextAction applies the first matching row of the table in
// mcp-api.md 9.1.
func lookupNextAction(l *api.LookupResult, in repoArgs) *NextAction {
	if p := l.PendingRequest; p != nil {
		return &NextAction{
			Tool:      ToolGetCheckStatus,
			Arguments: Args{{"requestId", p.ID}, {"waitSeconds", suggestedWaitSeconds}},
			Reason:    "A check of this ref is already queued or running. Wait for its result.",
		}
	}
	if l.Match != api.MatchConfirmed {
		return &NextAction{Tool: ToolRequestCheck, Arguments: in.nextActionArgs(), Reason: requestCheckReason(l)}
	}
	return nil
}

// requestCheckReason is a fixed sentence per situation. It must not contain
// repository-derived text (mcp-api.md 8.4).
func requestCheckReason(l *api.LookupResult) string {
	if l.Match == api.MatchRepositoryUnchecked {
		return "RepoVouch has no result for this repository. Request a check of exactly this ref."
	}
	switch deref(l.Reason) {
	case api.ReasonCommitNotChecked:
		if l.Ref.Type == api.RefCommit {
			return "The requested commit has not been reviewed. Request a check of exactly this commit."
		}
		return "The commit this ref points to has not been reviewed. Request a check of exactly this ref."
	case api.ReasonRefNotSeen:
		return "RepoVouch has never resolved this ref. Request a check of exactly this ref."
	case api.ReasonRefStale:
		return "RepoVouch's last observation of this ref is too old to trust. Request a check to resolve and review it again."
	}
	return "The requested ref is not confirmed. Request a check of exactly this ref."
}

// ---- request_check ----

// RequestCheckOutput is the structuredContent of request_check.
type RequestCheckOutput struct {
	Disposition string         `json:"disposition"`
	Request     map[string]any `json:"request"`
	TimedOut    bool           `json:"timedOut"`
	RequestURL  *string        `json:"requestUrl"`
	ReportURL   *string        `json:"reportUrl"`
	NextAction  *NextAction    `json:"nextAction"`
}

// RequestCheck implements mcp-api.md 9.2.
func (s *Service) RequestCheck(ctx context.Context, raw json.RawMessage) Result {
	args, err := parseRequestCheck(raw)
	if err != nil {
		return s.fail(ctx, ToolRequestCheck, err)
	}
	start := s.Clock.Now()
	resp, err := s.API.SubmitCheck(ctx, api.SubmitParams{Repository: args.Repository, Ref: args.Ref, RefType: args.RefType, Models: args.Models})
	if err != nil {
		return s.fail(ctx, ToolRequestCheck, err)
	}
	reqRaw, err := requestRawFromSubmit(resp.Raw)
	if err != nil {
		return s.fail(ctx, ToolRequestCheck, &api.TransportError{Cause: "invalid check request response", Err: err})
	}
	initial := polled{req: resp.Value.Request, raw: reqRaw, retryAfter: -1}
	w := s.wait(ctx, initial, args.WaitSeconds, start)

	generic, err := decodeGeneric(w.state.raw)
	if err != nil {
		return s.fail(ctx, ToolRequestCheck, &api.TransportError{Cause: "invalid check request response", Err: err})
	}
	req := w.state.req
	requestURL, reportURL := s.requestLinks(ctx, &req)
	next := statusNextAction(&req)
	note := waitNote{timedOut: w.timedOut, waitSeconds: args.WaitSeconds, rateLimitedFor: w.rateLimitedFor, pollError: w.pollError}
	return Result{
		Text: renderSubmit(resp.Value.Disposition, &req, w.polls > 0, note, requestURL, reportURL, next),
		Structured: RequestCheckOutput{
			Disposition: resp.Value.Disposition,
			Request:     generic,
			TimedOut:    w.timedOut,
			RequestURL:  requestURL,
			ReportURL:   reportURL,
			NextAction:  next,
		},
	}
}

func requestRawFromSubmit(raw json.RawMessage) (json.RawMessage, error) {
	var env struct {
		Request json.RawMessage `json:"request"`
	}
	if err := json.Unmarshal(raw, &env); err != nil {
		return nil, err
	}
	if len(env.Request) == 0 {
		return json.RawMessage("{}"), nil
	}
	return env.Request, nil
}

// statusNextAction implements the nextAction rules of mcp-api.md 9.2/9.3.
func statusNextAction(req *api.CheckRequest) *NextAction {
	switch req.Status {
	case api.StatusCompleted:
		if req.Report != nil && (req.Report.Verdict == api.VerdictScary || req.Report.Verdict == api.VerdictUnsafe) {
			return &NextAction{
				Tool:      ToolGetReport,
				Arguments: Args{{"reportId", req.Report.ID}},
				Reason:    "The verdict comes with reasons. Fetch the report to read them and tell the user.",
			}
		}
		return nil
	case api.StatusFailed:
		return nil
	}
	return &NextAction{
		Tool:      ToolGetCheckStatus,
		Arguments: Args{{"requestId", req.ID}, {"waitSeconds", suggestedWaitSeconds}},
		Reason:    "The check has not finished yet. Poll its status again.",
	}
}

func (s *Service) requestLinks(ctx context.Context, req *api.CheckRequest) (requestURL, reportURL *string) {
	base := s.API.WebBaseURL(ctx)
	requestURL = joinURL(base, "requests", req.ID)
	if req.Report != nil {
		reportURL = joinURL(base, "reports", req.Report.ID)
	}
	return requestURL, reportURL
}

// ---- get_check_status ----

// GetCheckStatusOutput is the structuredContent of get_check_status.
type GetCheckStatusOutput struct {
	Request    map[string]any `json:"request"`
	TimedOut   bool           `json:"timedOut"`
	RequestURL *string        `json:"requestUrl"`
	ReportURL  *string        `json:"reportUrl"`
	NextAction *NextAction    `json:"nextAction"`
}

// GetCheckStatus implements mcp-api.md 9.3.
func (s *Service) GetCheckStatus(ctx context.Context, raw json.RawMessage) Result {
	args, err := parseGetCheckStatus(raw)
	if err != nil {
		return s.fail(ctx, ToolGetCheckStatus, err)
	}
	start := s.Clock.Now()
	resp, err := s.API.GetCheckRequest(ctx, args.RequestID)
	if err != nil {
		// Errors on the first fetch are tool errors (9.3 step 4).
		return s.fail(ctx, ToolGetCheckStatus, err)
	}
	w := s.wait(ctx, polledFrom(resp), args.WaitSeconds, start)

	generic, err := decodeGeneric(w.state.raw)
	if err != nil {
		return s.fail(ctx, ToolGetCheckStatus, &api.TransportError{Cause: "invalid check request response", Err: err})
	}
	req := w.state.req
	requestURL, reportURL := s.requestLinks(ctx, &req)
	next := statusNextAction(&req)
	note := waitNote{timedOut: w.timedOut, waitSeconds: args.WaitSeconds, rateLimitedFor: w.rateLimitedFor, pollError: w.pollError}
	return Result{
		Text: renderStatus(&req, note, requestURL, reportURL, next),
		Structured: GetCheckStatusOutput{
			Request:    generic,
			TimedOut:   w.timedOut,
			RequestURL: requestURL,
			ReportURL:  reportURL,
			NextAction: next,
		},
	}
}

// ---- get_report ----

// GetReportOutput is the structuredContent of get_report.
type GetReportOutput struct {
	Report     map[string]any `json:"report"`
	ReportURL  *string        `json:"reportUrl"`
	NextAction *NextAction    `json:"nextAction"`
}

// GetReport implements mcp-api.md 9.4.
func (s *Service) GetReport(ctx context.Context, raw json.RawMessage) Result {
	args, err := parseGetReport(raw)
	if err != nil {
		return s.fail(ctx, ToolGetReport, err)
	}
	resp, err := s.API.GetReport(ctx, args.ReportID)
	if err != nil {
		return s.fail(ctx, ToolGetReport, err)
	}
	generic, err := decodeGeneric(resp.Raw)
	if err != nil {
		return s.fail(ctx, ToolGetReport, &api.TransportError{Cause: "invalid report response", Err: err})
	}
	rep := resp.Value
	reportURL := joinURL(s.API.WebBaseURL(ctx), "reports", rep.ID)
	return Result{
		Text:       renderReport(&rep, reportURL),
		Structured: GetReportOutput{Report: generic, ReportURL: reportURL, NextAction: nil},
	}
}

// ---- list_models ----

// ListModelsOutput is the structuredContent of list_models.
type ListModelsOutput struct {
	Models     any         `json:"models"`
	NextAction *NextAction `json:"nextAction"`
}

// ListModels implements mcp-api.md 9.5.
func (s *Service) ListModels(ctx context.Context, raw json.RawMessage) Result {
	if err := parseListModels(raw); err != nil {
		return s.fail(ctx, ToolListModels, err)
	}
	resp, err := s.API.GetModels(ctx)
	if err != nil {
		return s.fail(ctx, ToolListModels, err)
	}
	generic, err := decodeGeneric(resp.Raw)
	if err != nil {
		return s.fail(ctx, ToolListModels, &api.TransportError{Cause: "invalid models response", Err: err})
	}
	models, ok := generic["models"].([]any)
	if !ok {
		models = []any{}
	}
	return Result{
		Text:       renderModels(resp.Value.Models),
		Structured: ListModelsOutput{Models: models, NextAction: nil},
	}
}
