package tools

import (
	"bytes"
	"encoding/json"
	"net/url"
	"strings"
)

// KV is one argument of a NextAction.
type KV struct {
	Key   string
	Value any
}

// Args is an ordered JSON object, so that "Next step" lines read naturally
// (repository before ref) and are stable across calls.
type Args []KV

// MarshalJSON encodes the arguments as a JSON object in order.
func (a Args) MarshalJSON() ([]byte, error) {
	var buf bytes.Buffer
	buf.WriteByte('{')
	for i, kv := range a {
		if i > 0 {
			buf.WriteByte(',')
		}
		k, err := marshalNoEscape(kv.Key)
		if err != nil {
			return nil, err
		}
		v, err := marshalNoEscape(kv.Value)
		if err != nil {
			return nil, err
		}
		buf.Write(k)
		buf.WriteByte(':')
		buf.Write(v)
	}
	buf.WriteByte('}')
	return buf.Bytes(), nil
}

// NextAction tells the agent what to call next (mcp-api.md section 8.3).
// Only fixed text and the argument values repository, ref, refType,
// requestId and reportId may appear in it (mcp-api.md section 8.4).
type NextAction struct {
	Tool      string `json:"tool"`
	Arguments Args   `json:"arguments"`
	Reason    string `json:"reason"`
}

// marshalNoEscape encodes v as compact JSON without HTML escaping.
func marshalNoEscape(v any) ([]byte, error) {
	var buf bytes.Buffer
	enc := json.NewEncoder(&buf)
	enc.SetEscapeHTML(false)
	if err := enc.Encode(v); err != nil {
		return nil, err
	}
	return bytes.TrimRight(buf.Bytes(), "\n"), nil
}

func compactJSON(v any) string {
	b, err := marshalNoEscape(v)
	if err != nil {
		return "{}"
	}
	return string(b)
}

// decodeGeneric decodes raw API JSON into generic values, keeping numbers
// exact (json.Number) so that objects are passed through unmodified
// (mcp-api.md section 8.2), including fields this client does not know.
func decodeGeneric(raw json.RawMessage) (map[string]any, error) {
	dec := json.NewDecoder(bytes.NewReader(raw))
	dec.UseNumber()
	var m map[string]any
	if err := dec.Decode(&m); err != nil {
		return nil, err
	}
	if m == nil {
		m = map[string]any{}
	}
	return m, nil
}

// joinURL builds {webBaseUrl}/{kind}/{id} (mcp-api.md 8.2, api-web.md 7).
func joinURL(base, kind, id string) *string {
	if base == "" || id == "" {
		return nil
	}
	u := strings.TrimRight(base, "/") + "/" + kind + "/" + url.PathEscape(id)
	return &u
}
