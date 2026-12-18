package api

// Typed views of the shared-model objects (shared-model.md). They are used to
// render text for the language model. The structuredContent of tool results is
// built from the raw JSON instead, so that unknown fields added by newer
// servers pass through unmodified (mcp-api.md section 8.2). Unknown JSON fields
// are ignored when decoding into these types (shared-model.md section 1.1).

// Verdict values (closed enum, shared-model.md section 4).
const (
	VerdictSafe   = "safe"
	VerdictScary  = "scary"
	VerdictUnsafe = "unsafe"
)

// Lookup match values (closed enum, shared-model.md section 9.1).
const (
	MatchConfirmed           = "confirmed"
	MatchRefUnconfirmed      = "ref_unconfirmed"
	MatchRepositoryUnchecked = "repository_unchecked"
)

// Lookup reason values (open enum, shared-model.md section 9.2).
const (
	ReasonCommitNotChecked     = "commit_not_checked"
	ReasonRefNotSeen           = "ref_not_seen"
	ReasonRefStale             = "ref_stale"
	ReasonRepositoryNotChecked = "repository_not_checked"
)

// Ref types (closed enum, shared-model.md section 3.2).
const (
	RefDefaultBranch = "default_branch"
	RefBranch        = "branch"
	RefTag           = "tag"
	RefCommit        = "commit"
)

// Check request statuses (closed enum, shared-model.md section 8.1).
const (
	StatusQueued    = "queued"
	StatusRunning   = "running"
	StatusCompleted = "completed"
	StatusFailed    = "failed"
)

// Dispositions (closed enum, shared-model.md section 8.5).
const (
	DispositionCreated        = "created"
	DispositionJoined         = "joined"
	DispositionAlreadyCurrent = "already_current"
)

// Coverage status values (closed enum, shared-model.md section 7.3).
const (
	CoverageFull    = "full"
	CoveragePartial = "partial"
)

// Repository is shared-model.md section 2.4.
type Repository struct {
	ID            *string `json:"id"`
	Host          string  `json:"host"`
	Owner         string  `json:"owner"`
	Name          string  `json:"name"`
	Slug          string  `json:"slug"`
	URL           string  `json:"url"`
	DefaultBranch *string `json:"defaultBranch"`
}

// Ref is shared-model.md section 3.4.
type Ref struct {
	Type string  `json:"type"`
	Name *string `json:"name"`
}

// ObservedRef is shared-model.md section 7.4.
type ObservedRef struct {
	Type       string `json:"type"`
	Name       string `json:"name"`
	ObservedAt string `json:"observedAt"`
}

// Coverage is shared-model.md section 7.3.
type Coverage struct {
	Status        string `json:"status"`
	FilesReviewed int64  `json:"filesReviewed"`
	FilesSkipped  int64  `json:"filesSkipped"`
}

// ReportSummary is shared-model.md section 7.4.
type ReportSummary struct {
	ID            string           `json:"id"`
	Repository    Repository       `json:"repository"`
	CommitSha     string           `json:"commitSha"`
	CommitDate    *string          `json:"commitDate"`
	Refs          []ObservedRef    `json:"refs"`
	Verdict       string           `json:"verdict"`
	Summary       string           `json:"summary"`
	Coverage      Coverage         `json:"coverage"`
	Model         string           `json:"model"`
	EngineVersion string           `json:"engineVersion"`
	IsLatest      bool             `json:"isLatest"`
	CompletedAt   string           `json:"completedAt"`
	Votes         VoteTally        `json:"votes"`
	Reviewers     []ReviewerResult `json:"reviewers"`
}

// VoteTally is shared-model.md section 7.4: completed member reviews per
// verdict (section 6.8).
type VoteTally struct {
	Safe   int64 `json:"safe"`
	Scary  int64 `json:"scary"`
	Unsafe int64 `json:"unsafe"`
}

// Model review statuses (closed enum, shared-model.md section 7.6).
const (
	ReviewCompleted = "completed"
	ReviewFailed    = "failed"
)

// ReviewerResult is one member of a report (shared-model.md section 7.4).
type ReviewerResult struct {
	ReviewID    string  `json:"reviewId"`
	ModelID     string  `json:"modelId"`
	Provider    string  `json:"provider"`
	Model       *string `json:"model"`
	Status      string  `json:"status"`
	Verdict     *string `json:"verdict"`
	FailureCode *string `json:"failureCode"`
}

// ModelReview is shared-model.md section 7.6. Summary and Reasons are LLM
// output derived from untrusted repository content (section 5.4).
type ModelReview struct {
	ID            string    `json:"id"`
	CommitSha     string    `json:"commitSha"`
	ModelID       string    `json:"modelId"`
	Provider      string    `json:"provider"`
	Model         *string   `json:"model"`
	Status        string    `json:"status"`
	Verdict       *string   `json:"verdict"`
	Summary       *string   `json:"summary"`
	Reasons       []Reason  `json:"reasons"`
	Coverage      *Coverage `json:"coverage"`
	Failure       *Failure  `json:"failure"`
	EngineVersion string    `json:"engineVersion"`
	StartedAt     string    `json:"startedAt"`
	FinishedAt    string    `json:"finishedAt"`
}

// ModelInfo is shared-model.md section 7.7.
type ModelInfo struct {
	ID        string `json:"id"`
	Provider  string `json:"provider"`
	Model     string `json:"model"`
	IsDefault bool   `json:"isDefault"`
}

// ModelList is the body of GET /api/v1/models (mcp-api.md 6.7).
type ModelList struct {
	Models []ModelInfo `json:"models"`
}

// Location is shared-model.md section 5.1.
type Location struct {
	Path      string  `json:"path"`
	StartLine *int64  `json:"startLine"`
	EndLine   *int64  `json:"endLine"`
	URL       *string `json:"url"`
}

// Reason is shared-model.md section 5.1. Title and Explanation are LLM output
// derived from untrusted repository content (section 5.4).
type Reason struct {
	Level       string     `json:"level"`
	Category    string     `json:"category"`
	Title       string     `json:"title"`
	Explanation string     `json:"explanation"`
	Locations   []Location `json:"locations"`
}

// SkippedPath is shared-model.md section 7.5.
type SkippedPath struct {
	Path   string `json:"path"`
	Reason string `json:"reason"`
	Files  int64  `json:"files"`
}

// Report is shared-model.md section 7.5.
type Report struct {
	ReportSummary
	StartedAt string        `json:"startedAt"`
	Reasons   []Reason      `json:"reasons"`
	Skipped   []SkippedPath `json:"skipped"`
	Reviews   []ModelReview `json:"reviews"`
}

// Failure is shared-model.md section 8.3.
type Failure struct {
	Code      string `json:"code"`
	Message   string `json:"message"`
	Retryable bool   `json:"retryable"`
}

// CheckRequest is shared-model.md section 8.2.
type CheckRequest struct {
	ID                string         `json:"id"`
	Status            string         `json:"status"`
	Repository        Repository     `json:"repository"`
	Ref               Ref            `json:"ref"`
	Models            []string       `json:"models"`
	ResolvedCommitSha *string        `json:"resolvedCommitSha"`
	Report            *ReportSummary `json:"report"`
	Failure           *Failure       `json:"failure"`
	QueuePosition     *int64         `json:"queuePosition"`
	PollAfterSeconds  *int64         `json:"pollAfterSeconds"`
	CreatedAt         string         `json:"createdAt"`
	StartedAt         *string        `json:"startedAt"`
	FinishedAt        *string        `json:"finishedAt"`
}

// Terminal reports whether the request reached completed or failed.
func (r CheckRequest) Terminal() bool {
	return r.Status == StatusCompleted || r.Status == StatusFailed
}

// Related is shared-model.md section 9.4.
type Related struct {
	RefLastReport       *ReportSummary `json:"refLastReport"`
	DefaultBranchReport *ReportSummary `json:"defaultBranchReport"`
	LatestReport        *ReportSummary `json:"latestReport"`
	ReportedCommitCount int64          `json:"reportedCommitCount"`
}

// LookupResult is shared-model.md section 9.4.
type LookupResult struct {
	Match             string        `json:"match"`
	Reason            *string       `json:"reason"`
	Repository        Repository    `json:"repository"`
	Ref               Ref           `json:"ref"`
	ResolvedCommitSha *string       `json:"resolvedCommitSha"`
	RefObservedAt     *string       `json:"refObservedAt"`
	Report            *Report       `json:"report"`
	Related           *Related      `json:"related"`
	PendingRequest    *CheckRequest `json:"pendingRequest"`
	CanRequestCheck   bool          `json:"canRequestCheck"`
	EvaluatedAt       string        `json:"evaluatedAt"`
}

// SubmitCheckResponse is the body of POST /api/v1/check-requests (mcp-api.md 6.3).
type SubmitCheckResponse struct {
	Disposition string       `json:"disposition"`
	Request     CheckRequest `json:"request"`
}

// SupportedHost is shared-model.md section 2.2.
type SupportedHost struct {
	Host        string `json:"host"`
	Kind        string `json:"kind"`
	DisplayName string `json:"displayName"`
}

// ReviewInfo is part of ServerInfo (mcp-api.md 6.1).
type ReviewInfo struct {
	Available bool   `json:"available"`
	Model     string `json:"model"`
}

// AccessInfo is part of ServerInfo (mcp-api.md 6.1).
type AccessInfo struct {
	AnonymousRead       bool   `json:"anonymousRead"`
	AnonymousSubmission string `json:"anonymousSubmission"`
}

// LimitsInfo is part of ServerInfo (mcp-api.md 6.1).
type LimitsInfo struct {
	AnonymousReadsPerMinute int64 `json:"anonymousReadsPerMinute"`
	AnonymousChecksPerDay   int64 `json:"anonymousChecksPerDay"`
	RefFreshnessSeconds     int64 `json:"refFreshnessSeconds"`
	MaxRepositorySizeMb     int64 `json:"maxRepositorySizeMb"`
	MaxPageSize             int64 `json:"maxPageSize"`
}

// ServerInfo is the body of GET /api/v1/info (mcp-api.md 6.1).
type ServerInfo struct {
	Name            string          `json:"name"`
	Description     *string         `json:"description"`
	APIVersion      string          `json:"apiVersion"`
	ServerVersion   string          `json:"serverVersion"`
	EngineVersion   string          `json:"engineVersion"`
	WebBaseURL      *string         `json:"webBaseUrl"`
	OperatorContact *string         `json:"operatorContact"`
	SupportedHosts  []SupportedHost `json:"supportedHosts"`
	DefaultHost     string          `json:"defaultHost"`
	Review          ReviewInfo      `json:"review"`
	Access          AccessInfo      `json:"access"`
	Limits          LimitsInfo      `json:"limits"`
}

// BucketUsage is part of TokenInfo (mcp-api.md 6.6).
type BucketUsage struct {
	Limit     int64  `json:"limit"`
	Remaining int64  `json:"remaining"`
	ResetAt   string `json:"resetAt"`
}

// TokenLimits is admin.md section 2.1.
type TokenLimits struct {
	ReadsPerMinute int64 `json:"readsPerMinute"`
	ChecksPerDay   int64 `json:"checksPerDay"`
}

// Token is the public token metadata (admin.md section 2.1).
type Token struct {
	ID         string      `json:"id"`
	Name       string      `json:"name"`
	Prefix     string      `json:"prefix"`
	Scopes     []string    `json:"scopes"`
	Limits     TokenLimits `json:"limits"`
	Note       *string     `json:"note"`
	CreatedAt  string      `json:"createdAt"`
	ExpiresAt  *string     `json:"expiresAt"`
	RevokedAt  *string     `json:"revokedAt"`
	LastUsedAt *string     `json:"lastUsedAt"`
}

// TokenInfo is the body of GET /api/v1/token (mcp-api.md 6.6).
type TokenInfo struct {
	Token Token `json:"token"`
	Usage struct {
		Read   BucketUsage `json:"read"`
		Checks BucketUsage `json:"checks"`
	} `json:"usage"`
}
