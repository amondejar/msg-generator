#!/usr/bin/env bash
# End to end: generates a small system with Stratum, runs it for real (Aspire: Postgres and Kafka in Docker) and calls
# it through its gateway: create and read, validation, an event that reaches the other service, the initial load of a
# replica, Scalar through the gateway, and the backoffice in a real browser (signing in with Keycloak). It needs Docker
# (or Podman) running, nuget.org, Node.js 22+ (the backoffice) and Edge, Chrome or Chromium (E2E_BROWSER=<executable>
# for another one); it takes a few minutes (the first time, pulling the images).
#   scripts/e2e-test.sh                                   builds and packs Stratum first
#   scripts/e2e-test.sh --stratum <stratum.dll> --packages <folder>   (what smoke-test.sh passes)
# E2E_TIMEOUT: seconds to wait for the system to be ready (default 600).
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
STRATUM=""
PKGS=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --stratum) STRATUM="$2"; shift 2 ;;
    --packages) PKGS="$2"; shift 2 ;;
    *) echo "Unexpected argument: $1"; exit 2 ;;
  esac
done

WORK="$(mktemp -d)"
APPHOST_PID=""
RUNTIME="${DOTNET_ASPIRE_CONTAINER_RUNTIME:-docker}"

# The AppHost's databases and broker are persistent containers with data volumes (they outlive "aspire run"): the
# ones of this test (their volumes carry "E2e.AppHost") are removed before and after, so every run starts empty.
remove_e2e_containers() {
  local id
  for id in $("$RUNTIME" ps -aq 2>/dev/null); do
    if "$RUNTIME" inspect --format '{{range .Mounts}}{{.Name}} {{.Source}} {{end}}' "$id" 2>/dev/null | grep -qi 'e2e\.apphost'; then
      "$RUNTIME" rm -f "$id" >/dev/null 2>&1 || true
    fi
  done
  # (with pipefail, a grep that finds nothing would stop the script: hence the "|| true")
  { "$RUNTIME" volume ls -q 2>/dev/null | grep -i 'e2e\.apphost' || true; } | while read -r volume; do
    "$RUNTIME" volume rm -f "$volume" >/dev/null 2>&1 || true
  done
}

# What the system started and is still running after the AppHost: Aspire's orchestrator (dcp) stops its projects and
# the backoffice (npm install, Vite) a moment after the AppHost ends; meanwhile npm may still be writing node_modules.
# Any process running from the test's folder (its command line or its working folder) is stopped.
stop_leftovers() {
  local pid pids=() round
  for round in 1 2 3; do
    pids=()
    for pid in $(ls /proc 2>/dev/null | grep -E '^[0-9]+$'); do
      [[ "$pid" == "$$" || "$pid" == "$BASHPID" ]] && continue
      local cwd; cwd="$(readlink "/proc/$pid/cwd" 2>/dev/null || true)"   # another user's process: unreadable
      if [[ "$cwd" == "$WORK" || "$cwd" == "$WORK/"* ]] \
         || { tr '\0' ' ' <"/proc/$pid/cmdline"; } 2>/dev/null | grep -qF "$WORK/"; then
        pids+=("$pid")
      fi
    done
    [[ ${#pids[@]} -eq 0 ]] && return 0
    if [[ $round == 1 ]]; then kill "${pids[@]}" 2>/dev/null || true; sleep 3; else kill -9 "${pids[@]}" 2>/dev/null || true; sleep 1; fi
  done
  return 0
}

cleanup() {
  local status=$?
  set +e   # cleaning up never changes the result of the test
  trap - ERR
  if [[ -n "$APPHOST_PID" ]] && kill -0 "$APPHOST_PID" 2>/dev/null; then
    kill "$APPHOST_PID" 2>/dev/null   # SIGTERM: Aspire stops its resources
    for _ in $(seq 1 60); do kill -0 "$APPHOST_PID" 2>/dev/null || break; sleep 1; done
    kill -9 "$APPHOST_PID" 2>/dev/null
  fi
  stop_leftovers
  [[ -n "$APPHOST_PID" ]] && remove_e2e_containers
  for _ in 1 2 3; do rm -rf "$WORK" 2>/dev/null && break; sleep 2; stop_leftovers; done
  [[ -d "$WORK" ]] && echo "  (couldn't remove $WORK: delete it by hand)"
  exit "$status"
}
trap cleanup EXIT
# A command that fails where no check expected it: say which, instead of ending without a word.
trap 'echo "  ✘ unexpected failure at line $LINENO: $BASH_COMMAND"' ERR

pass() { echo "  ✔ $1"; }
fail() {
  echo "  ✘ $1"
  if [[ -f "$WORK/apphost.log" ]]; then echo "  --- AppHost (last lines) ---"; tail -40 "$WORK/apphost.log" | sed 's/^/  /'; fi
  exit 1
}

echo "▶ End to end (a system running for real)"
if ! "$RUNTIME" info >/dev/null 2>&1; then
  echo "  – $RUNTIME isn't running: skipped (start Docker Desktop or Podman and run scripts/e2e-test.sh)"
  exit 0
fi
if [[ "$RUNTIME" == docker && "$(docker info --format '{{.OSType}}' 2>/dev/null)" != linux ]]; then
  echo "  – Docker runs Windows containers: skipped (Postgres and Kafka need Linux containers)"
  exit 0
fi

if [[ -z "$STRATUM" || -z "$PKGS" ]]; then
  PKGS="$WORK/packages"
  dotnet build "$ROOT/Stratum.slnx" -c Release -v q -nologo >/dev/null
  dotnet pack "$ROOT/Stratum.slnx" -c Release --no-build -o "$PKGS" -v q -nologo >/dev/null
  GLOBAL="$(dotnet nuget locals global-packages --list | sed 's/^global-packages: //')"
  STRATUM="$ROOT/src/Stratum.Cli/bin/Release/net10.0/stratum.dll"
  rm -rf "$GLOBAL"/stratumkit.*/"$(dotnet "$STRATUM" --version)"   # only this version: other services may use the others
fi
MSG=(dotnet "$STRATUM")

# The system: Catalog (vertical slice) publishes Product; Orders (clean-ddd) keeps a replica of it; a gateway in front.
SYS="$WORK/e2e"
mkdir -p "$SYS"
(
  cd "$SYS"
  "${MSG[@]}" new Catalog -o catalog --package-source "$PKGS" --no-tests
  "${MSG[@]}" add entity Product --props "Name:string, Price:decimal" --path catalog
  "${MSG[@]}" rule set Product.Name --min-length 2 --path catalog
  "${MSG[@]}" messaging on --broker kafka --path catalog
  "${MSG[@]}" events on Product --path catalog
  "${MSG[@]}" cache on --path catalog
  "${MSG[@]}" entity audit Product --path catalog
  "${MSG[@]}" new Orders -o orders --architecture clean-ddd --package-source "$PKGS" --no-tests
  "${MSG[@]}" enum add OrderStatus --values "Draft, Confirmed, Cancelled" --path orders
  "${MSG[@]}" add entity Order --props "ProductId:guid, Quantity:int, Status:OrderStatus" --path orders
  "${MSG[@]}" entity operation add Order Confirm --path orders
  "${MSG[@]}" entity operation add Order Cancel --params "Reason:string" --path orders
  "${MSG[@]}" entity lifecycle Order --state Status --transition "Confirm: Draft -> Confirmed" --transition "Cancel: Draft, Confirmed -> Cancelled" --path orders
  "${MSG[@]}" entity audit Order --path orders
  "${MSG[@]}" messaging on --broker kafka --path orders
  "${MSG[@]}" replica add catalog Product --fields "Name, Price" --path orders
  "${MSG[@]}" new Mailer -o mailer --worker --package-source "$PKGS" --no-tests
  "${MSG[@]}" messaging on --broker kafka --path mailer
  "${MSG[@]}" subscribe catalog Product.Created --path mailer
  "${MSG[@]}" job add Digest --every 1h --path mailer
  "${MSG[@]}" aspire --name E2e --path .
  "${MSG[@]}" gateway on --path .
  # The backoffice signs in through the gateway (BFF) with the system's Keycloak (user demo / demo).
  "${MSG[@]}" identity keycloak --path .
  "${MSG[@]}" gateway on bff --path .
  "${MSG[@]}" backoffice on --path .
  # And on its own server ("aspire deploy" there): Caddy with HTTPS, Keycloak at /auth, Grafana (checked with "aspire publish").
  "${MSG[@]}" deploy add docker --public-url https://127-0-0-1.sslip.io --path .
  "${MSG[@]}" deploy monitoring on --path .
) >"$WORK/generate.log" 2>&1 || { cat "$WORK/generate.log"; fail "generate the system"; }
pass "generated: Catalog (publishes Product, caches its reads), Orders (replica of Product), Mailer (worker), gateway, Keycloak, backoffice and AppHost"

dotnet build "$SYS/E2e.AppHost" -c Debug -v q -nologo >"$WORK/build.log" 2>&1 || { grep -E " error " "$WORK/build.log" | sort -u | head -20; fail "the AppHost builds (services and gateway)"; }
pass "the AppHost builds (services and gateway)"

# The system on its server (stratum deploy add docker --public-url): what "aspire publish" writes for it, without Docker.
PUBLISH="$WORK/publish"
(cd "$SYS/E2e.AppHost" && dotnet bin/Debug/net10.0/E2e.AppHost.dll --operation publish --step publish --output-path "$PUBLISH") >"$WORK/publish.log" 2>&1 \
  || { tail -40 "$WORK/publish.log"; fail "aspire publish for the server (the AppHost in publish mode; the backoffice's npm build)"; }
node "$ROOT/scripts/e2e-publish-check.mjs" "$PUBLISH" https://127-0-0-1.sslip.io "$SYS/E2e.AppHost" "$SYS/E2e.Gateway" e2e monitoring >"$WORK/publish-check.log" 2>&1 \
  && pass "on its server (aspire publish): only Caddy public (HTTPS), Keycloak at /auth with the server's realm and passwords, the backoffice built into the gateway, Grafana with every service's telemetry" \
  || { cat "$WORK/publish-check.log"; fail "the system on its server"; }

# Deployed, the gateway serves the backoffice's build (wwwroot/backoffice, made just now by "aspire publish"): its pages
# load index.html, its files are themselves (JavaScript, not index.html again). The gateway alone, as in Production.
GW_PORT=5395
(cd "$SYS/E2e.Gateway" && ASPNETCORE_URLS="http://127.0.0.1:$GW_PORT" ASPNETCORE_ENVIRONMENT=Production \
  exec dotnet bin/Debug/net10.0/E2e.Gateway.dll) >"$WORK/gateway-alone.log" 2>&1 &
GW_PID=$!
for _ in $(seq 1 60); do curl -fs -o /dev/null "http://127.0.0.1:$GW_PORT/backoffice/" && break; sleep 1; done
GW_INDEX="$(curl -s "http://127.0.0.1:$GW_PORT/backoffice/" || true)"
GW_JS="$(grep -oE '/backoffice/assets/[^"]+\.js' <<<"$GW_INDEX" | head -1 || true)"
GW_JS_TYPE="$(curl -s -o /dev/null -w '%{content_type}' "http://127.0.0.1:$GW_PORT$GW_JS" || true)"
GW_ROUTE="$(curl -s "http://127.0.0.1:$GW_PORT/backoffice/orders/42" || true)"
kill "$GW_PID" 2>/dev/null || true; wait "$GW_PID" 2>/dev/null || true
[[ -n "$GW_JS" && "$GW_JS_TYPE" == *javascript* && "$GW_ROUTE" == *"$GW_JS"* ]] \
  && pass "deployed, the gateway serves the backoffice's build: its files as themselves ($GW_JS_TYPE), its routes with its index.html" \
  || { echo "index: ${GW_INDEX:0:300}"; echo "$GW_JS -> $GW_JS_TYPE"; tail -20 "$WORK/gateway-alone.log"; fail "the gateway serves the backoffice's build"; }

# Run the AppHost as its launch profile says (dashboard without login), from its folder; the projects with their
# "http" profile (the gateway also has "https": no development certificate needed).
read -r APP_URLS APP_ENV < <(python3 - "$SYS/E2e.AppHost/Properties/launchSettings.json" <<'PY'
import json, shlex, sys
profile = json.load(open(sys.argv[1]))["profiles"]["http"]
env = dict(profile.get("environmentVariables", {}), DOTNET_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS="true", DOTNET_LAUNCH_PROFILE="http")
print(profile["applicationUrl"], " ".join(f"{k}={shlex.quote(v)}" for k, v in env.items()))
PY
)
# The ports of the test's projects (launchSettings) have to be free: a service of yours with the same name (Catalog,
# Orders...) gets the same development port, and if your system is running the test would talk to it instead.
BUSY="$(python3 - "$SYS" <<'PY'
import json, pathlib, socket, sys, urllib.parse
busy = []
for settings in pathlib.Path(sys.argv[1]).rglob("launchSettings.json"):
    if {"bin", "obj"} & set(settings.parts):
        continue
    profile = json.loads(settings.read_text()).get("profiles", {}).get("http") or {}
    for url in filter(None, (profile.get("applicationUrl") or "").split(";")):
        port = urllib.parse.urlparse(url).port
        with socket.socket() as probe:
            try:
                probe.bind(("127.0.0.1", port))
            except OSError:
                busy.append(f"{port} ({settings.parent.parent.name})")
with socket.socket() as probe:   # the system's Keycloak (a fixed port: its realm's addresses use it)
    try:
        probe.bind(("127.0.0.1", 8180))
    except OSError:
        busy.append("8180 (Keycloak)")
print(", ".join(busy))
PY
)"
[[ -z "$BUSY" ]] || fail "these ports are in use by another program, probably your own system running (Aspire, the Studio): $BUSY. Stop it and run the test again"
GATEWAY="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["profiles"]["http"]["applicationUrl"].split(";")[0])' "$SYS/E2e.Gateway/Properties/launchSettings.json")"
WORKER="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["profiles"]["http"]["applicationUrl"].split(";")[0])' "$SYS/mailer/src/Mailer.Api/Properties/launchSettings.json")"   # not behind the gateway
remove_e2e_containers   # leftovers of an earlier run (its data would be here)
start_apphost() {
  cd "$SYS/E2e.AppHost"
  eval "exec env ASPNETCORE_URLS=$APP_URLS $APP_ENV dotnet bin/Debug/net10.0/E2e.AppHost.dll" >"$WORK/apphost.log" 2>&1 &
  APPHOST_PID=$!
  cd "$ROOT"
}
stop_apphost() {
  kill "$APPHOST_PID" 2>/dev/null || true   # SIGTERM: Aspire stops the projects (the containers are persistent: they stay)
  for _ in $(seq 1 60); do kill -0 "$APPHOST_PID" 2>/dev/null || break; sleep 1; done
  kill -9 "$APPHOST_PID" 2>/dev/null || true
  stop_leftovers   # the backoffice's Vite would keep its port for the next start
}
start_apphost

code() { curl -s -o "$WORK/body" -w '%{http_code}' "$@" || echo 000; }
TIMEOUT="${E2E_TIMEOUT:-600}"
echo "  … waiting for the system on $GATEWAY (the first time Docker pulls Postgres and Kafka)"
for ((i = 0; i < TIMEOUT; i += 5)); do
  kill -0 "$APPHOST_PID" 2>/dev/null || fail "the AppHost stopped"
  if [[ "$(code "$GATEWAY/health/ready")" == 200 && "$(code "$GATEWAY/services/catalog/health/ready")" == 200 \
        && "$(code "$GATEWAY/services/orders/health/ready")" == 200 && "$(code "$WORKER/health/ready")" == 200 \
        && "$(code "$GATEWAY/backoffice/")" == 200 ]]; then
    break
  fi
  (( i > 0 && i % 60 == 0 )) && echo "  … ${i}s"
  sleep 5
done
[[ "$(code "$GATEWAY/services/orders/health/ready")" == 200 && "$(code "$WORKER/health/ready")" == 200 ]] || fail "the system isn't ready after ${TIMEOUT}s"
[[ "$(code "$GATEWAY/backoffice/")" == 200 ]] || fail "the backoffice isn't served by the gateway after ${TIMEOUT}s (Vite: npm install, Node.js 22+)"
pass "running: gateway, Catalog, Orders, the Mailer worker and the backoffice ready (Postgres, Kafka and Keycloak in containers)"

json() { python3 -c "import json,sys; d=json.load(open('$WORK/body')); print($1)"; }

# Create and read through the gateway; the Location points to the gateway (the service knows it's behind it).
[[ "$(code -D "$WORK/headers" -X POST "$GATEWAY/api/v1/products" -H 'Content-Type: application/json' -d '{"name":"Lamp","price":19.5}')" == 201 ]] \
  || fail "POST /api/v1/products through the gateway: $(cat "$WORK/body")"
PRODUCT="$(json 'd["id"]' || true)"
LOCATION="$(grep -i '^location:' "$WORK/headers" | tr -d '\r' | cut -d' ' -f2- || true)"
[[ "$LOCATION" == "$GATEWAY/api/v1/products/$PRODUCT" ]] && [[ "$(code "$LOCATION")" == 200 ]] && [[ "$(json 'd["name"]')" == Lamp ]] \
  && pass "create and read through the gateway (Location: $LOCATION)" || fail "Location/read: '$LOCATION'"
# Cache (Catalog: stratum cache on; Redis in a container): the reads are cached and saving a change forgets them.
[[ "$(code "$GATEWAY/api/v1/products/$PRODUCT")" == 200 ]] && [[ "$(code "$GATEWAY/api/v1/products")" == 200 ]] \
  && [[ "$(code -X PUT "$GATEWAY/api/v1/products/$PRODUCT" -H 'Content-Type: application/json' -d '{"name":"Lamp XL","price":21}')" == 204 ]] \
  && [[ "$(code "$GATEWAY/api/v1/products/$PRODUCT")" == 200 ]] && [[ "$(json 'd["name"]')" == "Lamp XL" ]] \
  && [[ "$(code "$GATEWAY/api/v1/products")" == 200 ]] && [[ "$(json "[p['name'] for p in d['items'] if p['id'] == '$PRODUCT'][0]")" == "Lamp XL" ]] \
  && pass "cache (Redis): reads cached; after a change, the item and the list show the new data" || fail "cache: $(head -c 400 "$WORK/body")"
[[ "$(code -X POST "$GATEWAY/api/v1/products" -H 'Content-Type: application/json' -d '{"name":"x","price":1}')" == 400 ]] \
  && pass "validation: 400 through the gateway" || fail "validation: $(cat "$WORK/body")"
[[ "$(code -X POST "$GATEWAY/api/v1/orders" -H 'Content-Type: application/json' -d "{\"productId\":\"$PRODUCT\",\"quantity\":2}")" == 201 ]] \
  && ORDER="$(json 'd["id"]')" && [[ "$(code "$GATEWAY/api/v1/orders")" == 200 ]] && [[ "$(json "[o['id'] for o in d['items']]")" == *"$ORDER"* ]] \
  && pass "the clean-ddd service through the same gateway" || fail "orders: $(cat "$WORK/body")"
# Optimistic concurrency (0.73): GET gives the row version (ETag and rowVersion); a change with it saves and returns the
# new one; a change or a delete with an old one is refused (412) and overwrites nothing.
[[ "$(code -D "$WORK/headers" "$GATEWAY/api/v1/products/$PRODUCT")" == 200 ]] && V1="$(json 'd["rowVersion"]')" \
  && grep -qi "^etag: \"$V1\"" "$WORK/headers" \
  && [[ "$(code -D "$WORK/headers" -X PUT "$GATEWAY/api/v1/products/$PRODUCT" -H "If-Match: \"$V1\"" -H 'Content-Type: application/json' -d '{"name":"Lamp XXL","price":22}')" == 204 ]] \
  && V2="$(grep -i '^etag:' "$WORK/headers" | tr -d '\r"' | cut -d' ' -f2)" && [[ -n "$V2" && "$V2" != "$V1" ]] \
  && [[ "$(code -X PUT "$GATEWAY/api/v1/products/$PRODUCT" -H "If-Match: \"$V1\"" -H 'Content-Type: application/json' -d '{"name":"Lost","price":1}')" == 412 ]] \
  && [[ "$(code -X DELETE "$GATEWAY/api/v1/products/$PRODUCT" -H "If-Match: \"$V1\"")" == 412 ]] \
  && [[ "$(code "$GATEWAY/api/v1/products/$PRODUCT")" == 200 ]] && [[ "$(json 'd["name"]')" == "Lamp XXL" && "$(json 'd["rowVersion"]')" == "$V2" ]] \
  && [[ "$(code "$GATEWAY/api/v1/orders/$ORDER")" == 200 ]] && OV="$(json 'd["rowVersion"]')" && [[ -n "$OV" ]] \
  && [[ "$(code -X DELETE "$GATEWAY/api/v1/orders/$ORDER" -H "If-Match: \"${OV}9\"")" == 412 ]] && [[ "$(code "$GATEWAY/api/v1/orders/$ORDER")" == 200 ]] \
  && pass "concurrency: ETag/rowVersion; If-Match saves while it matches, an old one is refused (412) in both architectures" \
  || fail "concurrency: $(head -c 400 "$WORK/body")"
# Lifecycle (0.74): a new order starts in Draft; an operation outside its states is refused (422) and changes nothing,
# inside them it moves the state; an update can't change it.
[[ "$(code "$GATEWAY/api/v1/orders/$ORDER")" == 200 ]] && [[ "$(json 'd["status"]')" == Draft ]] \
  && [[ "$(code -X POST "$GATEWAY/api/v1/orders/$ORDER/confirm" -H 'Content-Type: application/json' -d '{}')" == 204 ]] \
  && [[ "$(code "$GATEWAY/api/v1/orders/$ORDER")" == 200 ]] && [[ "$(json 'd["status"]')" == Confirmed ]] \
  && [[ "$(code -X POST "$GATEWAY/api/v1/orders/$ORDER/confirm" -H 'Content-Type: application/json' -d '{}')" == 422 ]] \
  && grep -q "Confirm needs Status Draft (it is Confirmed)" "$WORK/body" \
  && [[ "$(code -X PUT "$GATEWAY/api/v1/orders/$ORDER" -H 'Content-Type: application/json' -d "{\"productId\":\"$PRODUCT\",\"quantity\":3,\"status\":\"Draft\"}")" == 422 ]] \
  && [[ "$(code -X POST "$GATEWAY/api/v1/orders/$ORDER/cancel" -H 'Content-Type: application/json' -d '{"reason":"No stock"}')" == 204 ]] \
  && [[ "$(code -X POST "$GATEWAY/api/v1/orders/$ORDER/cancel" -H 'Content-Type: application/json' -d '{"reason":"Again"}')" == 422 ]] \
  && [[ "$(code "$GATEWAY/api/v1/orders/$ORDER")" == 200 ]] && [[ "$(json 'd["status"]')" == Cancelled && "$(json 'd["quantity"]')" == 2 ]] \
  && pass "lifecycle: Draft → Confirm → Cancel; outside its states an operation (or an update of the state) is 422" \
  || fail "lifecycle: $(head -c 400 "$WORK/body")"
# Change history (0.76): each change of Product (vertical) and Order (clean-ddd), newest first, field by field.
[[ "$(code "$GATEWAY/api/v1/products/$PRODUCT/history")" == 200 ]] \
  && [[ "$(json 'd[-1]["action"] + ":" + d[-1]["changes"]["Name"]["after"]')" == "Created:Lamp" ]] \
  && [[ "$(json '[e["changes"]["Name"]["after"] for e in d if e["action"] == "Updated" and "Name" in e["changes"]][-1]')" == "Lamp XL" ]] \
  && [[ "$(code "$GATEWAY/api/v1/orders/$ORDER/history")" == 200 ]] \
  && [[ "$(json 'd[0]["action"] + ":" + d[0]["changes"]["Status"]["before"] + ">" + d[0]["changes"]["Status"]["after"]')" == "Updated:Confirmed>Cancelled" ]] \
  && [[ "$(json 'd[-1]["action"]')" == Created ]] && [[ "$(json 'str(len([e for e in d if "Status" in e["changes"] and e["action"] == "Updated"]))')" == 2 ]] \
  && pass "audit: the history of Product and Order (who, when, each field before and after), newest first" \
  || fail "audit: $(head -c 400 "$WORK/body")"

# The backoffice in a real browser (playwright-core with the Edge or Chrome installed): sign in with Keycloak, create,
# validate and edit, the history, two users saving the same product (412), an order's lifecycle and a delete.
command -v node >/dev/null || fail "the backoffice in a browser needs Node.js 22+"
PW="$WORK/playwright"; mkdir -p "$PW"
(cd "$PW" && npm init -y >/dev/null && npm install --no-audit --no-fund playwright-core@1 >"$WORK/npm.log" 2>&1) || { tail -20 "$WORK/npm.log"; fail "npm install playwright-core"; }
cp "$ROOT/scripts/e2e-backoffice.mjs" "$PW/"
BO_CODE=0
BO_SHOTS="${TMPDIR:-/tmp}/stratum-e2e-backoffice"   # outside $WORK: it stays after the test (its screenshots)
GATEWAY="$GATEWAY" OUT="$BO_SHOTS" BROWSER="${E2E_BROWSER:-}" node "$PW/e2e-backoffice.mjs" || BO_CODE=$?
case $BO_CODE in
  0) pass "backoffice in a browser: sign in, create, rules, edit, history, 412, lifecycle and delete" ;;
  3) echo "  – backoffice in a browser: skipped (no Edge, Chrome or Chromium; E2E_BROWSER=<executable>)" ;;
  *) fail "backoffice in a browser (screenshots in $BO_SHOTS)" ;;
esac

# The event reaches Orders (Kafka, inbox) and its handler keeps the replica.
RECEIVED=""
for _ in $(seq 1 30); do
  if [[ "$(code "$GATEWAY/services/orders/_stratum/messaging?minutes=15")" == 200 ]]; then
    RECEIVED="$(json '[m["status"] for m in d["received"] if "product" in (m.get("topic") or "").lower()]' || true)"
    [[ "$RECEIVED" == *processed* ]] && break
  fi
  sleep 2
done
[[ "$RECEIVED" == *processed* ]] && pass "event: ProductCreated published by Catalog, processed by Orders" || fail "event not processed: $RECEIVED $(cat "$WORK/body" | head -c 600)"

# The same event reaches the worker (its own consumer group and inbox); it has no public API.
RECEIVED=""
for _ in $(seq 1 30); do
  if [[ "$(code "$WORKER/_stratum/messaging?minutes=15")" == 200 ]]; then
    RECEIVED="$(json '[m["status"] for m in d["received"] if "product" in (m.get("topic") or "").lower()]' || true)"
    [[ "$RECEIVED" == *processed* ]] && break
  fi
  sleep 2
done
[[ "$RECEIVED" == *processed* ]] && [[ "$(code "$WORKER/api/v1/ping")" == 404 ]] \
  && pass "worker: ProductCreated processed by Mailer (no API: /api/v1/ping is 404)" || fail "worker: $RECEIVED $(cat "$WORK/body" | head -c 600)"

# Initial load of the replica: reads Catalog's API (the AppHost gives the address).
[[ "$(code -X POST "$GATEWAY/services/orders/_stratum/replicas/catalog/product/load")" == 200 ]] && [[ "$(json 'd["read"]')" -ge 1 ]] \
  && pass "replica: initial load from Catalog's API ($(json 'd["read"]') read)" || fail "replica load: $(cat "$WORK/body")"

# Scalar through the gateway: the OpenAPI document points to the gateway, so "Send" doesn't hit CORS.
[[ "$(code "$GATEWAY/services/catalog/openapi/v1.json")" == 200 ]] && [[ "$(json 'd["servers"][0]["url"]')" == "$GATEWAY/services/catalog" ]] \
  && [[ "$(code -L "$GATEWAY/services/catalog/scalar")" == 200 ]] \
  && pass "Scalar through the gateway: its OpenAPI points to $GATEWAY/services/catalog" || fail "openapi through the gateway: $(head -c 400 "$WORK/body")"

# The same system as a modular monolith ("stratum monolith on"): every service runs inside the gateway's process as a
# module, their events go between them in the process (no Kafka) and their tables live in one database (e2e-db), each
# module in its schema (catalog, orders, mailer).
stop_apphost
"${MSG[@]}" monolith on --path "$SYS" >"$WORK/monolith.log" 2>&1 || { cat "$WORK/monolith.log"; fail "stratum monolith on"; }
dotnet build "$SYS/E2e.AppHost" -c Debug -v q -nologo >"$WORK/build.log" 2>&1 || { grep -E " error " "$WORK/build.log" | sort -u | head -20; fail "the monolith builds (the gateway with every service inside)"; }
pass "monolith: generated and built (the gateway runs Catalog, Orders and Mailer as modules)"
start_apphost
for ((i = 0; i < TIMEOUT; i += 5)); do
  kill -0 "$APPHOST_PID" 2>/dev/null || fail "the AppHost stopped (monolith)"
  [[ "$(code "$GATEWAY/health/ready")" == 200 ]] && break   # the gateway is ready when every module is
  sleep 5
done
[[ "$(code "$GATEWAY/health/ready")" == 200 ]] || fail "the monolith isn't ready after ${TIMEOUT}s: $(cat "$WORK/body" | head -c 400)"
pass "monolith running: one process, ready when its modules are"

[[ "$(code -X POST "$GATEWAY/api/v1/products" -H 'Content-Type: application/json' -d '{"name":"Desk","price":120}')" == 201 ]] \
  || fail "monolith: POST /api/v1/products: $(cat "$WORK/body")"
DESK="$(json 'd["id"]')"
[[ "$(code -X POST "$GATEWAY/api/v1/orders" -H 'Content-Type: application/json' -d "{\"productId\":\"$DESK\",\"quantity\":1}")" == 201 ]] \
  || fail "monolith: POST /api/v1/orders: $(cat "$WORK/body")"
MONO_ORDER="$(json 'd["id"]')"
[[ "$(code "$GATEWAY/api/v1/orders")" == 200 ]] && [[ "$(json 'd["total"]')" -ge 1 ]] \
  && pass "monolith: products and orders through the same gateway" || fail "monolith orders: $(cat "$WORK/body")"
PG=""
for id in $("$RUNTIME" ps -q 2>/dev/null); do
  if "$RUNTIME" inspect --format '{{.Config.Image}} {{range .Mounts}}{{.Name}} {{end}}' "$id" 2>/dev/null | grep -qi 'postgres.*e2e\.apphost'; then PG="$id"; fi
done
SCHEMAS="$([[ -n "$PG" ]] && "$RUNTIME" exec "$PG" sh -c 'PGPASSWORD="$POSTGRES_PASSWORD" psql -U "${POSTGRES_USER:-postgres}" -d e2e-db -Atc "select schema_name from information_schema.schemata order by 1"' 2>&1 \
  | grep -E '^(catalog|mailer|orders)$' | paste -sd, - || true)"
[[ "$SCHEMAS" == "catalog,mailer,orders" ]] \
  && pass "monolith: one database (e2e-db), a schema per module (catalog, mailer, orders)" || fail "monolith schemas: '$SCHEMAS'"
RECEIVED=""
for _ in $(seq 1 30); do
  if [[ "$(code "$GATEWAY/services/orders/_stratum/messaging?minutes=15")" == 200 ]]; then
    RECEIVED="$(json '[m["status"] for m in d["received"] if m.get("messageId") and "product" in (m.get("topic") or "").lower()]' || true)"
    BROKER="$(json 'd.get("broker")' || true)"
    [[ "$(code "$WORKER/_stratum/messaging?minutes=15")" == 200 ]] && [[ "$(json "len([m for m in d['received'] if m['status'] == 'processed' and 'product' in (m.get('topic') or '').lower()])")" -ge 1 ]] && break
  fi
  sleep 2
done
[[ "$BROKER" == in-process ]] && [[ "$(code "$WORKER/_stratum/messaging?minutes=15")" == 200 ]] \
  && [[ "$(json "len([m for m in d['received'] if m['status'] == 'processed' and 'product' in (m.get('topic') or '').lower()])")" -ge 1 ]] \
  && pass "monolith: ProductCreated ($DESK) reaches the other modules inside the process (broker: in-process)" \
  || fail "monolith events: broker '$BROKER' $(cat "$WORK/body" | head -c 600)"

# One module out ("stratum monolith extract Orders --move-data"): Orders becomes a microservice next to the monolith, with
# its schema in its own database (orders-db); its events, and the other modules', go through Kafka again.
stop_apphost
"${MSG[@]}" monolith extract Orders --move-data --yes --path "$SYS" >"$WORK/extract.log" 2>&1 || { cat "$WORK/extract.log"; "$RUNTIME" ps -a --no-trunc --filter name=postgres --format '{{.Names}} | {{.State}} | {{.Labels}} | {{.Mounts}}' 2>&1 | sed 's/^/  /'; fail "stratum monolith extract Orders --move-data"; }
grep -q 'Orders: esquema orders movido de e2e-db a orders-db' "$WORK/extract.log" || { cat "$WORK/extract.log"; fail "extract: orders' data not moved"; }
dotnet build "$SYS/E2e.AppHost" -c Debug -v q -nologo >"$WORK/build.log" 2>&1 || { grep -E " error " "$WORK/build.log" | sort -u | head -20; fail "the AppHost builds with Orders out of the monolith"; }
start_apphost
for ((i = 0; i < TIMEOUT; i += 5)); do
  kill -0 "$APPHOST_PID" 2>/dev/null || fail "the AppHost stopped (Orders out of the monolith)"
  [[ "$(code "$GATEWAY/health/ready")" == 200 && "$(code "$GATEWAY/services/orders/health/ready")" == 200 ]] && break
  sleep 5
done
[[ "$(code "$GATEWAY/api/v1/orders/$MONO_ORDER")" == 200 ]] \
  && pass "monolith extract: Orders is a microservice next to the monolith, with the order created inside it (its data moved to orders-db)" \
  || fail "extracted Orders: $(cat "$WORK/body" | head -c 400)"
[[ "$(code -X POST "$GATEWAY/api/v1/products" -H 'Content-Type: application/json' -d '{"name":"Lamp","price":35}')" == 201 ]] \
  || fail "hybrid: POST /api/v1/products: $(cat "$WORK/body")"
LAMP="$(json 'd["id"]')"
BROKER=""
for _ in $(seq 1 45); do
  if [[ "$(code "$GATEWAY/services/orders/_stratum/messaging?minutes=15")" == 200 ]]; then
    BROKER="$(json 'd.get("broker")' || true)"
    [[ "$(json "len([m for m in d['received'] if m['status'] == 'processed' and 'product' in (m.get('topic') or '').lower()])")" -ge 1 ]] && break
  fi
  sleep 2
done
[[ "$BROKER" == kafka ]] && [[ "$(json "len([m for m in d['received'] if m['status'] == 'processed' and 'product' in (m.get('topic') or '').lower()])")" -ge 1 ]] \
  && pass "hybrid: ProductCreated ($LAMP) goes from the Catalog module to the extracted Orders through Kafka" \
  || fail "hybrid events: broker '$BROKER' $(cat "$WORK/body" | head -c 600)"

# Back to microservices with the data ("stratum monolith off --move-data"): each module still inside moves its schema from
# e2e-db to its own database, with its migrations' history; Orders already has its own.
stop_apphost
"${MSG[@]}" monolith off --move-data --yes --path "$SYS" >"$WORK/monolith-off.log" 2>&1 || { cat "$WORK/monolith-off.log"; fail "stratum monolith off --move-data"; }
grep -q 'Catalog: esquema catalog movido de e2e-db a catalog-db' "$WORK/monolith-off.log" && ! grep -q 'Orders: esquema' "$WORK/monolith-off.log" \
  || { cat "$WORK/monolith-off.log"; fail "move-data: catalog not moved (or orders moved twice)"; }
dotnet build "$SYS/E2e.AppHost" -c Debug -v q -nologo >"$WORK/build.log" 2>&1 || { grep -E " error " "$WORK/build.log" | sort -u | head -20; fail "the AppHost builds again (microservices)"; }
start_apphost
for ((i = 0; i < TIMEOUT; i += 5)); do
  kill -0 "$APPHOST_PID" 2>/dev/null || fail "the AppHost stopped (back to microservices)"
  [[ "$(code "$GATEWAY/services/orders/health/ready")" == 200 && "$(code "$GATEWAY/services/catalog/health/ready")" == 200 ]] && break
  sleep 5
done
[[ "$(code "$GATEWAY/api/v1/orders/$MONO_ORDER")" == 200 ]] && [[ "$(code "$GATEWAY/api/v1/products/$DESK")" == 200 ]] \
  && pass "monolith off --move-data: back to microservices, the order and the product created in the monolith are in their own databases" \
  || fail "data after moving back: $(cat "$WORK/body" | head -c 400)"

echo "✅ End to end OK"
