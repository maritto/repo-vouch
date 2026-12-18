package tools

import (
	"bytes"
	"encoding/json"
	"fmt"
	"math"
	"regexp"
	"sort"
	"strings"
	"unicode/utf8"

	"github.com/repovouch/repovouch-mcp/internal/api"
)

// Input validation mirrors the normative input schemas of mcp-api.md
// section 9. The MCP does not parse repository strings or guess ref types: it
// only trims whitespace, omits empty strings and enforces the schema
// (mcp-api.md sections 1 and 9).

var (
	requestIDPattern = regexp.MustCompile(`^req_[0-9A-HJKMNP-TV-Z]{26}$`)
	reportIDPattern  = regexp.MustCompile(`^rpt_[0-9A-HJKMNP-TV-Z]{26}$`)
	modelIDPattern   = regexp.MustCompile(`^[a-z0-9][a-z0-9._-]{0,63}$`)
)

// maxModels is maxItems of the models argument of request_check (9.2).
const maxModels = 20

// argError is an invalid tool argument.
type argError struct{ msg string }

func (e *argError) Error() string { return e.msg }

func argErrorf(format string, a ...any) error { return &argError{msg: fmt.Sprintf(format, a...)} }

// argReader decodes a JSON object of tool arguments and tracks unknown keys.
type argReader struct {
	fields map[string]json.RawMessage
	used   map[string]bool
}

func newArgReader(raw json.RawMessage) (*argReader, error) {
	r := &argReader{fields: map[string]json.RawMessage{}, used: map[string]bool{}}
	trimmed := bytes.TrimSpace(raw)
	if len(trimmed) == 0 || bytes.Equal(trimmed, []byte("null")) {
		return r, nil
	}
	if err := json.Unmarshal(trimmed, &r.fields); err != nil {
		return nil, argErrorf("arguments must be a JSON object")
	}
	return r, nil
}

// finish rejects properties that are not in the schema
// ("additionalProperties": false).
func (r *argReader) finish() error {
	var unknown []string
	for k := range r.fields {
		if !r.used[k] {
			unknown = append(unknown, k)
		}
	}
	if len(unknown) > 0 {
		sort.Strings(unknown)
		return argErrorf("unknown argument(s): %s", strings.Join(unknown, ", "))
	}
	return nil
}

func (r *argReader) present(name string) (json.RawMessage, bool) {
	r.used[name] = true
	v, ok := r.fields[name]
	if !ok || bytes.Equal(bytes.TrimSpace(v), []byte("null")) {
		return nil, false
	}
	return v, true
}

// str reads an optional string, trimmed. Absent, null and empty all yield "".
func (r *argReader) str(name string, maxLen int) (string, error) {
	v, ok := r.present(name)
	if !ok {
		return "", nil
	}
	var s string
	if err := json.Unmarshal(v, &s); err != nil {
		return "", argErrorf("%s must be a string", name)
	}
	s = strings.TrimSpace(s)
	if maxLen > 0 && utf8.RuneCountInString(s) > maxLen {
		return "", argErrorf("%s must be at most %d characters", name, maxLen)
	}
	return s, nil
}

func (r *argReader) requiredStr(name string, maxLen int) (string, error) {
	s, err := r.str(name, maxLen)
	if err != nil {
		return "", err
	}
	if s == "" {
		return "", argErrorf("%s is required", name)
	}
	return s, nil
}

// enum reads an optional string that must be one of allowed; absent, null
// and empty yield "".
func (r *argReader) enum(name string, allowed ...string) (string, error) {
	s, err := r.str(name, 0)
	if err != nil || s == "" {
		return "", err
	}
	for _, a := range allowed {
		if s == a {
			return s, nil
		}
	}
	return "", argErrorf("%s must be one of %s", name, strings.Join(allowed, ", "))
}

func (r *argReader) integer(name string, def, minV, maxV int) (int, error) {
	v, ok := r.present(name)
	if !ok {
		return def, nil
	}
	var f float64
	if err := json.Unmarshal(v, &f); err != nil || f != math.Trunc(f) {
		return 0, argErrorf("%s must be an integer", name)
	}
	if f < float64(minV) || f > float64(maxV) {
		return 0, argErrorf("%s must be between %d and %d", name, minV, maxV)
	}
	return int(f), nil
}

// models reads the optional models argument of request_check (9.2): an array
// of 1 to 20 unique model IDs. Each entry is trimmed; absent and null yield
// nil. The IDs are otherwise forwarded unchanged; whether the server has them
// is for the API to say (unknown_model).
func (r *argReader) models(name string) ([]string, error) {
	v, ok := r.present(name)
	if !ok {
		return nil, nil
	}
	var raw []json.RawMessage
	if err := json.Unmarshal(v, &raw); err != nil {
		return nil, argErrorf("%s must be an array of model IDs", name)
	}
	if len(raw) < 1 || len(raw) > maxModels {
		return nil, argErrorf("%s must have between 1 and %d entries; omit it to use the default model", name, maxModels)
	}
	out := make([]string, 0, len(raw))
	seen := map[string]bool{}
	for _, item := range raw {
		var s string
		if err := json.Unmarshal(item, &s); err != nil {
			return nil, argErrorf("%s must be an array of model IDs", name)
		}
		s = strings.TrimSpace(s)
		if !modelIDPattern.MatchString(s) {
			return nil, argErrorf("%s entries must be model IDs from list_models (lowercase letters, digits, '.', '_' and '-', at most 64 characters)", name)
		}
		if seen[s] {
			return nil, argErrorf("%s must not contain duplicates (%s)", name, s)
		}
		seen[s] = true
		out = append(out, s)
	}
	return out, nil
}

// repoArgs are the shared repository/ref inputs (shared-model.md 2.3, 3.3).
type repoArgs struct {
	Repository string
	Ref        string
	RefType    string
}

func (r *argReader) repoArgs() (repoArgs, error) {
	var a repoArgs
	var err error
	if a.Repository, err = r.requiredStr("repository", 512); err != nil {
		return a, err
	}
	if a.Ref, err = r.str("ref", 255); err != nil {
		return a, err
	}
	if a.RefType, err = r.enum("refType", api.RefBranch, api.RefTag, api.RefCommit); err != nil {
		return a, err
	}
	return a, nil
}

// nextActionArgs returns the arguments the agent passed, in a stable order,
// with empty values omitted (mcp-api.md 9.1, nextAction for request_check).
func (a repoArgs) nextActionArgs() Args {
	args := Args{{"repository", a.Repository}}
	if a.Ref != "" {
		args = append(args, KV{"ref", a.Ref})
	}
	if a.RefType != "" {
		args = append(args, KV{"refType", a.RefType})
	}
	return args
}

type checkRepositoryArgs struct{ repoArgs }

func parseCheckRepository(raw json.RawMessage) (checkRepositoryArgs, error) {
	r, err := newArgReader(raw)
	if err != nil {
		return checkRepositoryArgs{}, err
	}
	ra, err := r.repoArgs()
	if err != nil {
		return checkRepositoryArgs{}, err
	}
	return checkRepositoryArgs{ra}, r.finish()
}

type requestCheckArgs struct {
	repoArgs
	Models      []string
	WaitSeconds int
}

func parseRequestCheck(raw json.RawMessage) (requestCheckArgs, error) {
	r, err := newArgReader(raw)
	if err != nil {
		return requestCheckArgs{}, err
	}
	ra, err := r.repoArgs()
	if err != nil {
		return requestCheckArgs{}, err
	}
	models, err := r.models("models")
	if err != nil {
		return requestCheckArgs{}, err
	}
	wait, err := r.integer("waitSeconds", 0, 0, 60)
	if err != nil {
		return requestCheckArgs{}, err
	}
	return requestCheckArgs{ra, models, wait}, r.finish()
}

// parseListModels accepts only an empty argument object (9.5).
func parseListModels(raw json.RawMessage) error {
	r, err := newArgReader(raw)
	if err != nil {
		return err
	}
	return r.finish()
}

type getCheckStatusArgs struct {
	RequestID   string
	WaitSeconds int
}

func parseGetCheckStatus(raw json.RawMessage) (getCheckStatusArgs, error) {
	r, err := newArgReader(raw)
	if err != nil {
		return getCheckStatusArgs{}, err
	}
	id, err := r.requiredStr("requestId", 0)
	if err != nil {
		return getCheckStatusArgs{}, err
	}
	if !requestIDPattern.MatchString(id) {
		return getCheckStatusArgs{}, argErrorf("requestId must look like req_ followed by 26 characters (a ULID), as returned by request_check")
	}
	wait, err := r.integer("waitSeconds", 0, 0, 60)
	if err != nil {
		return getCheckStatusArgs{}, err
	}
	return getCheckStatusArgs{id, wait}, r.finish()
}

type getReportArgs struct {
	ReportID string
}

func parseGetReport(raw json.RawMessage) (getReportArgs, error) {
	r, err := newArgReader(raw)
	if err != nil {
		return getReportArgs{}, err
	}
	id, err := r.requiredStr("reportId", 0)
	if err != nil {
		return getReportArgs{}, err
	}
	if !reportIDPattern.MatchString(id) {
		return getReportArgs{}, argErrorf("reportId must look like rpt_ followed by 26 characters (a ULID), as returned by check_repository or get_check_status")
	}
	return getReportArgs{id}, r.finish()
}
