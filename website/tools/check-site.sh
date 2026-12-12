#!/usr/bin/env bash
# Finds where a 404 for the Whales site comes from. Run it on the CasaOS machine (SSH or the CasaOS terminal):
#   bash check-site.sh                     # checks the container, config, files and port 9113
#   bash check-site.sh whales.example.com  # also checks the public hostname through cloudflared
# Overrides: NGINX_CONTAINER=name, PORT=9113, SITE_ROOT=/config/www/whales

PORT="${PORT:-9113}"
SITE_ROOT="${SITE_ROOT:-/config/www/whales}"
PUBLIC_HOST="${1:-}"
PUBLIC_HOST="${PUBLIC_HOST#https://}"; PUBLIC_HOST="${PUBLIC_HOST#http://}"; PUBLIC_HOST="${PUBLIC_HOST%%/*}"

ok()   { printf '  [ok]   %s\n' "$*"; }
bad()  { printf '  [FAIL] %s\n' "$*"; }
info() { printf '  %s\n' "$*"; }

echo "1. nginx container"
C="${NGINX_CONTAINER:-$(docker ps --format '{{.Names}} {{.Image}}' | awk '$2 ~ /linuxserver\/nginx/ {print $1; exit}')}"
if [ -z "$C" ]; then
  bad "no running linuxserver nginx container found. Running containers:"
  docker ps --format '         {{.Names}}  ({{.Image}})'
  info "Run again with NGINX_CONTAINER=<name> bash check-site.sh"
  exit 1
fi
ok "container: $C"

echo "2. port $PORT published"
NETMODE="$(docker inspect -f '{{.HostConfig.NetworkMode}}' "$C" 2>/dev/null)"
if [ "$NETMODE" = "host" ]; then
  ok "container uses host networking, so every listen port is on the host"
elif docker port "$C" | grep -q "^$PORT/tcp"; then
  ok "$(docker port "$C" | grep "^$PORT/tcp" | head -1)"
else
  bad "port $PORT is not published. CasaOS: nginx app -> Settings -> Ports, add host $PORT -> container $PORT (TCP)."
  info "published now: $(docker port "$C" | tr '\n' ' ')"
fi

echo "3. server block loaded"
CONF_ARG=""
docker exec "$C" test -f /config/nginx/nginx.conf && CONF_ARG="-c /config/nginx/nginx.conf"
if docker exec "$C" sh -c "nginx -t $CONF_ARG" >/dev/null 2>&1; then
  ok "nginx -t: config is valid"
else
  bad "nginx -t failed:"
  docker exec "$C" sh -c "nginx -t $CONF_ARG" 2>&1 | sed 's/^/         /'
fi
DUMP="$(docker exec "$C" sh -c "nginx -T $CONF_ARG 2>/dev/null")"
if printf '%s\n' "$DUMP" | grep -Eq "^[[:space:]]*listen[[:space:]]+$PORT;" && printf '%s\n' "$DUMP" | grep -q "root $SITE_ROOT;"; then
  ok "a server block with 'listen $PORT' and 'root $SITE_ROOT' is in the loaded config"
else
  bad "the loaded config has no server block with 'listen $PORT' and 'root $SITE_ROOT'."
  info "Paste website/nginx/whales-site.conf into /config/nginx/site-confs/default.conf, then restart the container."
fi

echo "4. site files"
if docker exec "$C" test -f "$SITE_ROOT/index.html"; then
  ok "$SITE_ROOT/index.html exists"
  docker exec "$C" test -f "$SITE_ROOT/assets/js/site.js" && ok "$SITE_ROOT/assets/ is there too" \
    || bad "$SITE_ROOT/assets/ is missing: copy the whole contents of website/site/"
else
  bad "$SITE_ROOT/index.html does not exist"
  FOUND="$(docker exec "$C" sh -c "find /config/www -maxdepth 5 -name index.html 2>/dev/null | grep -i whales")"
  [ -n "$FOUND" ] && info "found instead: $(printf '%s ' $FOUND) (move the files up so index.html sits directly in $SITE_ROOT)"
  info "contents of $SITE_ROOT: $(docker exec "$C" ls -A "$SITE_ROOT" 2>&1 | tr '\n' ' ')"
fi

# The Whales server block sends a Content-Security-Policy header on every answer, 404s included.
# A 404 without it came from somewhere else: another server block, or cloudflared's catch-all rule.
check_url() {
  local label="$1" url="$2" headers code
  headers="$(curl -s -m 10 -o /dev/null -D - "$url" 2>/dev/null | tr -d '\r')"
  code="$(printf '%s\n' "$headers" | awk 'toupper($1) ~ /^HTTP/ {c=$2} END {print c}')"
  if [ -z "$code" ]; then
    bad "$label: no answer from $url"
    return
  fi
  local ours="no"
  printf '%s\n' "$headers" | grep -qi '^content-security-policy:.*api\.github\.com' && ours="yes"
  case "$code:$ours" in
    200:yes) ok "$label: 200 from the Whales server block" ;;
    404:yes) bad "$label: 404 from the Whales server block, so the files are not where its root points (see step 4)" ;;
    404:no)  bad "$label: 404 that did NOT come from the Whales server block" ;;
    *)       info "$label: HTTP $code (Whales headers: $ours)" ;;
  esac
  [ "$ours" = "no" ] && printf '%s\n' "$headers" | grep -i '^server:' | sed "s/^/         /"
}

echo "5. request on the CasaOS machine"
check_url "http://127.0.0.1:$PORT/" "http://127.0.0.1:$PORT/"

if [ -n "$PUBLIC_HOST" ]; then
  echo "6. request through cloudflared"
  check_url "https://$PUBLIC_HOST/" "https://$PUBLIC_HOST/"
  info "If step 5 is ok but this 404 isn't from the Whales block, the tunnel isn't routing this hostname to port $PORT."
  info "Zero Trust -> Networks -> Tunnels -> your tunnel -> Public Hostname: $PUBLIC_HOST, type HTTP, URL <casaos-lan-ip>:$PORT."
  info "With a config.yml instead of the dashboard, the hostname needs an ingress rule above the final 'http_status:404' rule."
else
  echo "6. skipped: pass your public hostname to also check the tunnel, e.g. bash check-site.sh whales.example.com"
fi
