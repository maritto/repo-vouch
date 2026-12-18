#!/bin/sh
# Generates config.json and the nginx proxy configuration from environment variables
# (docs/interfaces/api-web.md section 9). Run by the nginx image's entrypoint before nginx starts.
#
#   REPOVOUCH_API_BASE_URL         default /api/v1. Written to config.json as apiBaseUrl.
#   REPOVOUCH_API_UPSTREAM         e.g. http://api:8080. If set, /api/, /healthz and /readyz are
#                                  proxied there (same-origin deployment).
#   REPOVOUCH_WEB_API_TOKEN        proxied token mode: added as "Authorization: Bearer <token>" to
#                                  forwarded /api/ requests that carry no Authorization header.
#                                  Never exposed to the browser. Requires REPOVOUCH_API_UPSTREAM.
#   REPOVOUCH_WEB_TRUSTED_PROXIES  (extension, optional) comma-separated IPs/CIDRs of proxies in
#                                  front of this container (TLS terminator). Their X-Forwarded-For
#                                  is used to find the real client address.
#   REPOVOUCH_MCP_UPSTREAM         (optional) e.g. http://mcp:8765. If set, /mcp is proxied there
#                                  (remote MCP, mcp-api.md section 10): streaming-friendly, and the
#                                  client's own Authorization header is forwarded as-is. The
#                                  website token is NEVER added on /mcp.
set -eu

HTML_DIR="${REPOVOUCH_HTML_DIR:-/usr/share/nginx/html}"
CONF_DIR="${REPOVOUCH_NGINX_CONF_DIR:-/etc/nginx/repovouch}"

API_BASE_URL="${REPOVOUCH_API_BASE_URL:-/api/v1}"
UPSTREAM="${REPOVOUCH_API_UPSTREAM:-}"
TOKEN="${REPOVOUCH_WEB_API_TOKEN:-}"
TRUSTED="${REPOVOUCH_WEB_TRUSTED_PROXIES:-}"
MCP_UPSTREAM="${REPOVOUCH_MCP_UPSTREAM:-}"

log() { echo "40-repovouch-web: $*"; }
fail() { echo "40-repovouch-web: ERROR: $*" >&2; exit 1; }

mkdir -p "$CONF_DIR"

# --- config.json ---------------------------------------------------------------------------

# Strip trailing slashes; the contract says "without trailing slash".
API_BASE_URL=$(printf '%s' "$API_BASE_URL" | sed 's:/*$::')
[ -n "$API_BASE_URL" ] || fail "REPOVOUCH_API_BASE_URL is empty"
# Conservative character set: the value is written into JSON and into an nginx header.
printf '%s' "$API_BASE_URL" | grep -Eq '^[A-Za-z0-9._~:/%@+-]+$' \
  || fail "REPOVOUCH_API_BASE_URL must be a plain URL or path (letters, digits and . _ ~ : / % @ + -)"
# JSON-escape (backslash and double quote cannot occur after the check above, but stay safe).
json_value=$(printf '%s' "$API_BASE_URL" | sed 's/\\/\\\\/g; s/"/\\"/g')
printf '{\n  "apiBaseUrl": "%s"\n}\n' "$json_value" > "$HTML_DIR/config.json"
log "config.json: apiBaseUrl=$API_BASE_URL"

# connect-src for the Content-Security-Policy: own origin, plus the API origin if absolute.
CONNECT_SRC="'self'"
case "$API_BASE_URL" in
  http://*|https://*)
    api_origin=$(printf '%s' "$API_BASE_URL" | sed -E 's#^(https?://[^/]+).*#\1#')
    CONNECT_SRC="'self' $api_origin"
    ;;
esac

cat > "$CONF_DIR/headers.conf" <<EOF
add_header Content-Security-Policy "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src $CONNECT_SRC; worker-src 'self' blob:; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'" always;
add_header X-Content-Type-Options "nosniff" always;
add_header X-Frame-Options "DENY" always;
add_header Referrer-Policy "strict-origin-when-cross-origin" always;
add_header Permissions-Policy "camera=(), microphone=(), geolocation=(), interest-cohort=()" always;
EOF

# --- trusted proxies (real client IP) ---------------------------------------------------------

SERVER_CONF="$CONF_DIR/server.conf"
: > "$SERVER_CONF"
FORWARDED_PROTO='$scheme'
if [ -n "$TRUSTED" ]; then
  for cidr in $(printf '%s' "$TRUSTED" | tr ',' ' '); do
    case "$cidr" in
      *[!0-9A-Fa-f.:/]*|'') fail "REPOVOUCH_WEB_TRUSTED_PROXIES: invalid entry '$cidr'" ;;
    esac
    echo "set_real_ip_from $cidr;" >> "$SERVER_CONF"
  done
  echo "real_ip_header X-Forwarded-For;" >> "$SERVER_CONF"
  echo "real_ip_recursive on;" >> "$SERVER_CONF"
  FORWARDED_PROTO='$rv_forwarded_proto'
  log "trusting X-Forwarded-For from: $TRUSTED"
fi

# --- http-level maps --------------------------------------------------------------------------

HTTP_CONF="$CONF_DIR/http.conf"
cat > "$HTTP_CONF" <<'EOF'
# Scheme seen by the client, as reported by a trusted TLS terminator.
map $http_x_forwarded_proto $rv_forwarded_proto {
    default $scheme;
    https   https;
    http    http;
}
EOF

# --- upstream helpers -------------------------------------------------------------------------

# Upstreams must be scheme://host[:port] without a path (the request URI is passed unchanged).
check_upstream() {
  # $1 = variable name, $2 = value
  printf '%s' "$2" | grep -Eq '^https?://(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9.-]+)(:[0-9]{1,5})?$' \
    || fail "$1 must look like http://host:port (no path), got '$2'"
}
upstream_is_ip() {
  printf '%s' "$1" | sed -E 's#^https?://(\[[^]]+\]|[^:/]+).*#\1#' | grep -Eq '^([0-9.]+|\[.*\])$'
}

# Resolve upstream names at request time (Docker DNS), so a container restart with a new IP
# address does not break the proxy and nginx starts even if an upstream is not up yet.
RESOLVER=$(awk '/^nameserver/ { print $2; exit }' /etc/resolv.conf 2>/dev/null || true)
case "$RESOLVER" in *:*) RESOLVER="[$RESOLVER]" ;; esac
RESOLVER_SET=no
# Prints the proxy_pass target for upstream $1, using nginx variable $2 when resolving at runtime.
pass_target() {
  if ! upstream_is_ip "$1" && [ -n "$RESOLVER" ]; then
    if [ "$RESOLVER_SET" = no ]; then
      {
        echo "resolver $RESOLVER valid=10s ipv6=off;"
        echo "resolver_timeout 5s;"
      } >> "$SERVER_CONF"
      RESOLVER_SET=yes
    fi
    echo "set \$$2 \"$1\";" >> "$SERVER_CONF"
    PASS_TARGET="\$$2"
  else
    PASS_TARGET="$1"
  fi
}

# --- API proxy --------------------------------------------------------------------------------

if [ -z "$UPSTREAM" ]; then
  [ -z "$TOKEN" ] || fail "REPOVOUCH_WEB_API_TOKEN requires REPOVOUCH_API_UPSTREAM"
  log "no REPOVOUCH_API_UPSTREAM: /api/ is not proxied (the website calls $API_BASE_URL directly)"
  cat >> "$SERVER_CONF" <<'EOF'
location ^~ /api/ {
    default_type application/problem+json;
    return 503 '{"type":"urn:repovouch:problem:service_unavailable","title":"Service unavailable","status":503,"detail":"This web server has no API upstream configured (REPOVOUCH_API_UPSTREAM).","instance":"$uri","code":"service_unavailable","traceId":"$request_id","errors":null}';
}
EOF
else
  UPSTREAM=$(printf '%s' "$UPSTREAM" | sed 's:/*$::')
  check_upstream REPOVOUCH_API_UPSTREAM "$UPSTREAM"

  if [ -n "$TOKEN" ]; then
    case "$TOKEN" in
      *[!A-Za-z0-9._~+/=-]*) fail "REPOVOUCH_WEB_API_TOKEN contains unexpected characters" ;;
    esac
    # Anonymous browser requests get the website token; callers with their own token keep it.
    cat >> "$HTTP_CONF" <<EOF
map \$http_authorization \$rv_authorization {
    ""      "Bearer $TOKEN";
    default \$http_authorization;
}
EOF
    chmod 600 "$HTTP_CONF"
    log "proxied token mode enabled (token not logged)"
  else
    cat >> "$HTTP_CONF" <<'EOF'
map $http_authorization $rv_authorization {
    default $http_authorization;
}
EOF
  fi

  pass_target "$UPSTREAM" rv_upstream
  PASS="$PASS_TARGET"

  SSL_LINE=''
  case "$UPSTREAM" in https://*) SSL_LINE='proxy_ssl_server_name on;' ;; esac

  proxy_block() {
    # $1 = Authorization header value expression
    cat <<EOF
    proxy_pass $PASS;
    proxy_http_version 1.1;
    proxy_set_header Connection "";
    proxy_set_header X-Forwarded-For \$remote_addr;
    proxy_set_header X-Real-IP \$remote_addr;
    proxy_set_header X-Forwarded-Proto $FORWARDED_PROTO;
    proxy_set_header X-Forwarded-Host \$host;
    proxy_set_header Authorization $1;
    proxy_connect_timeout 10s;
    proxy_read_timeout 60s;
    proxy_intercept_errors off;
    $SSL_LINE
EOF
  }

  {
    echo "location ^~ /api/ {"
    proxy_block '$rv_authorization'
    echo "}"
    # The website token is never attached to operator endpoints (admin.md): pass the caller's own.
    echo "location ^~ /api/v1/admin/ {"
    proxy_block '$http_authorization'
    echo "}"
    echo "location = /healthz {"
    proxy_block '""'
    echo "}"
    echo "location = /readyz {"
    proxy_block '""'
    echo "}"
  } >> "$SERVER_CONF"

  log "proxying /api/, /healthz and /readyz to $UPSTREAM"
fi

# --- remote MCP proxy (mcp-api.md section 10) -------------------------------------------------

if [ -z "$MCP_UPSTREAM" ]; then
  cat >> "$SERVER_CONF" <<'EOF'
location = /mcp {
    default_type text/plain;
    return 404 'This server does not offer a remote MCP endpoint (REPOVOUCH_MCP_UPSTREAM is not set).\n';
}
EOF
else
  MCP_UPSTREAM=$(printf '%s' "$MCP_UPSTREAM" | sed 's:/*$::')
  check_upstream REPOVOUCH_MCP_UPSTREAM "$MCP_UPSTREAM"
  pass_target "$MCP_UPSTREAM" rv_mcp_upstream
  MCP_SSL_LINE=''
  case "$MCP_UPSTREAM" in https://*) MCP_SSL_LINE='proxy_ssl_server_name on;' ;; esac

  # Streamable HTTP: responses may be SSE streams, so no buffering, no gzip and long timeouts.
  # All request headers (Accept, Content-Type, Mcp-Session-Id, Mcp-Protocol-Version,
  # Last-Event-ID) and response headers (Mcp-Session-Id, WWW-Authenticate) pass through unchanged.
  # Authorization is the client's own header, as-is: the website token ($rv_authorization) is
  # deliberately not used here, so a request without a token reaches the MCP without one and is
  # answered 401. Host is the public host name, so the MCP's REPOVOUCH_MCP_ALLOWED_HOSTS /
  # REPOVOUCH_MCP_PUBLIC_URL check (DNS-rebinding protection) sees what the client sent.
  cat >> "$SERVER_CONF" <<EOF
location = /mcp {
    proxy_pass $PASS_TARGET;
    proxy_http_version 1.1;
    proxy_set_header Connection "";
    proxy_set_header Host \$host;
    proxy_set_header X-Forwarded-For \$remote_addr;
    proxy_set_header X-Real-IP \$remote_addr;
    proxy_set_header X-Forwarded-Proto $FORWARDED_PROTO;
    proxy_set_header X-Forwarded-Host \$host;
    proxy_set_header Authorization \$http_authorization;
    proxy_buffering off;
    proxy_cache off;
    proxy_request_buffering on;
    gzip off;
    client_max_body_size 1m;
    proxy_connect_timeout 10s;
    proxy_send_timeout 300s;
    proxy_read_timeout 300s;
    proxy_intercept_errors off;
    $MCP_SSL_LINE
}
EOF
  log "proxying /mcp to $MCP_UPSTREAM (remote MCP; client Authorization forwarded as-is)"
fi
