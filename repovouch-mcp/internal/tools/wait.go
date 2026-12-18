package tools

import (
	"context"
	"encoding/json"
	"errors"
	"time"

	"github.com/repovouch/repovouch-mcp/internal/api"
)

// defaultPollAfter is used when a non-terminal request carries neither
// pollAfterSeconds nor Retry-After (contract violation; be conservative).
const defaultPollAfter = 5 * time.Second

// polled is one fetched state of a check request.
type polled struct {
	req api.CheckRequest
	raw json.RawMessage
	// retryAfter is the Retry-After header of the response in seconds, -1 if
	// absent.
	retryAfter int64
}

func polledFrom(r *api.Response[api.CheckRequest]) polled {
	return polled{req: r.Value, raw: r.Raw, retryAfter: api.ParseRetryAfter(r.Header.Get("Retry-After"))}
}

type waitResult struct {
	state    polled
	timedOut bool
	// polls counts successful fetches after the initial state.
	polls int
	// rateLimitedFor is the retry delay of a 429 that stopped polling, or -1.
	rateLimitedFor int64
	// pollError describes a non-429 error that stopped polling.
	pollError string
}

// pollAfter returns how long to wait before the next poll: pollAfterSeconds
// (never less), falling back to Retry-After, clamped to the documented 1..60.
func pollAfter(p polled) time.Duration {
	secs := int64(-1)
	if p.req.PollAfterSeconds != nil {
		secs = *p.req.PollAfterSeconds
	} else if p.retryAfter >= 0 {
		secs = p.retryAfter
	}
	if secs < 0 {
		return defaultPollAfter
	}
	if secs < 1 {
		secs = 1
	}
	if secs > 60 {
		secs = 60
	}
	return time.Duration(secs) * time.Second
}

// wait implements the waiting algorithm of mcp-api.md 9.3. initial is the
// state from the first fetch (or the POST response); start is when the tool
// call began, so the deadline is start + waitSeconds.
//
// Interpretation: when the next poll would land after the deadline, the
// contract says to sleep "not past the deadline" and then return the last
// state. Sleeping until the deadline cannot produce new information, so this
// implementation returns immediately with timedOut = true instead. The agent
// gets the same answer sooner.
func (s *Service) wait(ctx context.Context, initial polled, waitSeconds int, start time.Time) waitResult {
	res := waitResult{state: initial, rateLimitedFor: -1}
	if waitSeconds <= 0 {
		return res
	}
	deadline := start.Add(time.Duration(waitSeconds) * time.Second)
	for {
		if res.state.req.Terminal() {
			return res
		}
		delay := pollAfter(res.state)
		if s.Clock.Now().Add(delay).After(deadline) {
			res.timedOut = true
			return res
		}
		if err := s.Clock.Sleep(ctx, delay); err != nil {
			res.timedOut = true
			res.pollError = "the tool call was cancelled"
			return res
		}
		next, err := s.API.GetCheckRequest(ctx, res.state.req.ID)
		if err != nil {
			res.timedOut = true
			if pe, ok := api.AsProblem(err); ok && pe.Problem.Code == api.CodeRateLimited {
				res.rateLimitedFor = retryAfterOr(pe, 60)
			} else {
				res.pollError = shortCause(err)
			}
			s.Logger.Info("polling stopped", "requestId", res.state.req.ID, "error", err.Error())
			return res
		}
		res.state = polledFrom(next)
		res.polls++
	}
}

func shortCause(err error) string {
	if pe, ok := api.AsProblem(err); ok {
		return clean(pe.Problem.Code)
	}
	var te *api.TransportError
	if errors.As(err, &te) {
		return "server unreachable: " + clean(te.Cause)
	}
	var ue *api.UnexpectedResponseError
	if errors.As(err, &ue) {
		return "unexpected server response"
	}
	return clean(err.Error())
}
