package apitest

import (
	"io"
	"net/http"
	"net/http/httptest"
	"strconv"
	"sync"
	"testing"
)

// Reply is one canned HTTP response.
type Reply struct {
	Status  int
	Body    string
	Headers map[string]string
	// Problem marks the body as application/problem+json.
	Problem bool
}

// JSON returns a 200 reply with a JSON body.
func JSON(body string) Reply { return Reply{Status: http.StatusOK, Body: body} }

// ProblemReply returns a problem+json reply.
func ProblemReply(status int, body string, headers map[string]string) Reply {
	return Reply{Status: status, Body: body, Headers: headers, Problem: true}
}

// Recorded is a request received by the fake server.
type Recorded struct {
	Method string
	Path   string
	Query  string
	Header http.Header
	Body   string
}

// Server is a fake RepoVouch API. Responses are queued per "METHOD /path"
// (path without query); the last reply of a queue is repeated when the queue
// runs out. Unknown routes answer 404 not_found.
type Server struct {
	*httptest.Server

	mu       sync.Mutex
	routes   map[string][]Reply
	requests []Recorded
}

// NewServer starts a fake API server that is closed when the test ends.
func NewServer(t testing.TB) *Server {
	s := &Server{routes: map[string][]Reply{}}
	s.Server = httptest.NewServer(http.HandlerFunc(s.handle))
	t.Cleanup(s.Close)
	return s
}

// On queues replies for a route, e.g. On("GET /api/v1/lookup", JSON(...)).
func (s *Server) On(route string, replies ...Reply) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.routes[route] = append(s.routes[route], replies...)
}

// Requests returns the requests received so far.
func (s *Server) Requests() []Recorded {
	s.mu.Lock()
	defer s.mu.Unlock()
	return append([]Recorded(nil), s.requests...)
}

// Count returns how many requests hit route.
func (s *Server) Count(route string) int {
	n := 0
	for _, r := range s.Requests() {
		if r.Method+" "+r.Path == route {
			n++
		}
	}
	return n
}

func (s *Server) handle(w http.ResponseWriter, r *http.Request) {
	body, _ := io.ReadAll(r.Body)
	route := r.Method + " " + r.URL.Path

	s.mu.Lock()
	s.requests = append(s.requests, Recorded{Method: r.Method, Path: r.URL.Path, Query: r.URL.RawQuery, Header: r.Header.Clone(), Body: string(body)})
	queue := s.routes[route]
	var reply Reply
	found := len(queue) > 0
	if found {
		reply = queue[0]
		if len(queue) > 1 {
			s.routes[route] = queue[1:]
		}
	}
	s.mu.Unlock()

	if !found {
		reply = ProblemReply(http.StatusNotFound, Problem("not_found", 404, "No route "+route, nil), nil)
	}
	if reply.Status == 0 {
		reply.Status = http.StatusOK
	}
	ct := "application/json"
	if reply.Problem {
		ct = "application/problem+json"
	}
	w.Header().Set("Content-Type", ct)
	w.Header().Set("X-Request-Id", "test-"+strconv.Itoa(len(s.Requests())))
	for k, v := range reply.Headers {
		w.Header().Set(k, v)
	}
	w.WriteHeader(reply.Status)
	_, _ = io.WriteString(w, reply.Body)
}
