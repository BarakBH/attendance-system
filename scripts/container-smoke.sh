#!/usr/bin/env bash
# Deterministic smoke test of the running Docker Compose stack (DECISIONS D17). Used by CI and runnable locally:
#   docker compose -p <project> up -d --build --wait
#   scripts/container-smoke.sh <project> [base-url]
# Never calls the external time provider (no Clock In/Out); the real provider is verified in the manual walkthrough.
set -euo pipefail

project="${1:?usage: container-smoke.sh <compose-project> [base-url]}"
base="${2:-http://localhost:8080}"
jar="$(mktemp)"
trap 'rm -f "$jar"' EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
pass() { echo "ok   $*"; }

# 1. Readiness (database reachable, migrations applied).
curl -fsS "$base/health/ready" >/dev/null || fail "/health/ready is not healthy"
pass "/health/ready"

# 2. The compiled SPA is served on the same origin, revalidated, with a Content-Security-Policy.
index_headers="$(curl -fsS -D - -o /tmp/smoke-index.html "$base/")"
grep -q '<div id="root"></div>' /tmp/smoke-index.html || fail "/ does not serve the SPA"
grep -qi '^content-security-policy: .*default-src '"'"'self'"'"'' <<<"$index_headers" || fail "/ has no CSP"
grep -qi '^cache-control: no-cache' <<<"$index_headers" || fail "index.html is not revalidated"
asset="$(grep -o '/assets/[^"]*\.js' /tmp/smoke-index.html | head -n 1)"
[ -n "$asset" ] || fail "no script asset referenced by index.html"
curl -fsS -D - -o /dev/null "$base$asset" | grep -qi '^cache-control: public, max-age=31536000, immutable' || fail "assets are not cached immutably"
pass "SPA, CSP and cache headers"

# 3. Unknown API routes are ProblemDetails, not the SPA (no fallback).
api_404="$(curl -sS -D - -o /tmp/smoke-404.json "$base/api/does-not-exist")"
grep -q '^HTTP/[0-9.]* 404' <<<"$api_404" || fail "/api/does-not-exist is not 404"
grep -qi '^content-type: application/problem+json' <<<"$api_404" || fail "/api/does-not-exist is not problem+json"
pass "unknown API route -> 404 problem+json"

# 4. Antiforgery-protected login with a seeded demo account (Development seed; public demo credentials).
token="$(curl -fsS -c "$jar" -b "$jar" "$base/api/auth/antiforgery" | sed -n 's/.*"requestToken":"\([^"]*\)".*/\1/p')"
[ -n "$token" ] || fail "no antiforgery token"
status="$(curl -sS -o /dev/null -w '%{http_code}' -c "$jar" -b "$jar" -H "X-XSRF-TOKEN: $token" \
  -H 'Content-Type: application/json' -d '{"email":"anna.meier@contoso.test","password":"Demo-Passw0rd"}' "$base/api/auth/login")"
[ "$status" = "200" ] || fail "demo login returned $status"
grep -q 'attendance.auth' "$jar" || fail "no auth cookie issued"
me="$(curl -fsS -b "$jar" "$base/api/auth/me")"
grep -q '"companyName":"Contoso Zurich AG"' <<<"$me" || fail "/api/auth/me did not return the demo profile"
current="$(curl -sS -o /dev/null -w '%{http_code}' -b "$jar" "$base/api/attendance/me/current")"
[ "$current" = "200" ] || fail "/api/attendance/me/current returned $current"
pass "antiforgery + demo login + authenticated read"

# 5. Unauthenticated access is a 401 problem, not a redirect.
anon="$(curl -sS -o /dev/null -w '%{http_code}' "$base/api/attendance/me/current")"
[ "$anon" = "401" ] || fail "anonymous request returned $anon"
pass "anonymous -> 401"

# 6. Runtime hardening: non-root process; database not published on the host.
uid="$(docker compose -p "$project" exec -T app id -u)"
[ "$uid" != "0" ] || fail "app runs as root"
pass "app runs as uid $uid"
sql_container="$(docker compose -p "$project" ps -q sqlserver)"
[ -n "$sql_container" ] || fail "sqlserver container not found"
[ -z "$(docker port "$sql_container")" ] || fail "SQL Server publishes ports: $(docker port "$sql_container")"
pass "SQL Server port not published"

echo "Container smoke test passed."
