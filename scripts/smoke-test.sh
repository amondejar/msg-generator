#!/usr/bin/env bash
# End-to-end check: build + test + pack Stratum, generate services that consume the local Stratum.* packages,
# build them with warnings-as-errors, run one and hit its endpoints, check "stratum upgrade",
# then build and test the full variants, and run a system for real (scripts/e2e-test.sh, needs Docker).
# Usage: scripts/smoke-test.sh   (STRATUM_SKIP_E2E=1 skips the system run)
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
WORK="$(mktemp -d)"
PKGS="$WORK/packages"
PID=""
FAKE_PID=""
FAKE_SYSTEM=""
cleanup() { [[ -n "$FAKE_SYSTEM" ]] && kill "$FAKE_SYSTEM" 2>/dev/null || true; [[ -n "$PID" ]] && kill "$PID" 2>/dev/null || true; [[ -n "$FAKE_PID" ]] && kill "$FAKE_PID" 2>/dev/null || true; rm -rf "$WORK"; }
trap cleanup EXIT

pass() { echo "  ✔ $1"; }
fail() { echo "  ✘ $1"; [[ -f "$WORK/app.log" ]] && tail -20 "$WORK/app.log"; exit 1; }

# Without nuget.org (offline sandboxes) only the framework-only parts can be built; audit data can't be fetched either.
if curl -sf -m 5 https://api.nuget.org/v3/index.json >/dev/null 2>&1; then ONLINE=1; AUDIT=(); else ONLINE=0; AUDIT=(-p:NuGetAudit=false); fi

# A step whose output only matters when it fails: then its errors (or its last lines) are shown, not swallowed.
quiet() {
  local log="$WORK/step.log"
  if ! "$@" >"$log" 2>&1; then
    echo "  ✘ $*"
    if grep -qE "(error|warning) [A-Z]+[0-9]+" "$log"; then grep -E "(error|warning) [A-Z]+[0-9]+" "$log" | sort -u | head -40; else tail -40 "$log"; fi
    exit 1
  fi
}

echo "▶ Build, test and pack Stratum"
if [[ $ONLINE == 1 ]]; then
  quiet dotnet build "$ROOT/Stratum.slnx" -c Release -v q -nologo
  quiet dotnet test "$ROOT/Stratum.slnx" -c Release --no-build -v q -nologo && pass "Stratum.ServiceDefaults.* and Stratum.Messaging tests pass"
  quiet dotnet pack "$ROOT/Stratum.slnx" -c Release --no-build -o "$PKGS" -v q -nologo
else
  echo "  – nuget.org not reachable: building/packing only the framework-only projects"
  # Without nuget.org the Blazor framework assets package can't be restored: build the CLI without it.
  quiet dotnet build "$ROOT/src/Stratum.Cli" -c Release -v q -nologo -p:RequiresAspNetWebAssets=false
  quiet dotnet pack "$ROOT/src/Stratum.Ddd" -c Release -o "$PKGS" -v q -nologo
  quiet dotnet pack "$ROOT/src/Stratum.ServiceDefaults" -c Release -o "$PKGS" -v q -nologo
  quiet dotnet pack "$ROOT/src/Stratum.Messaging" -c Release -o "$PKGS" -v q -nologo
fi
pass "packed: $(ls "$PKGS" | tr '\n' ' ')"
MSG=(dotnet "$ROOT/src/Stratum.Cli/bin/Release/net10.0/stratum.dll")
VERSION="$("${MSG[@]}" --version)"
HELP_MAIN="$("${MSG[@]}" --help 2>&1)"; HELP_NEW="$("${MSG[@]}" new --help 2>&1)"
[[ "$HELP_MAIN" == *"stratum new"* && "$HELP_NEW" == *"stratum new"* && "$HELP_MAIN" != *"Exception"* ]] \
  && pass "stratum --help and stratum new --help" || fail "--help: $HELP_MAIN"
UPDATE_OUT="$(STRATUM_NO_UPDATE_CHECK=1 "${MSG[@]}" update 2>&1 || true)"
[[ "$UPDATE_OUT" == *"No se pudo consultar nuget.org"* && "$HELP_MAIN" == *"stratum update"* ]] \
  && pass "stratum update: without nuget.org (or turned off) it says so and goes on" || fail "stratum update: $UPDATE_OUT"

# The global NuGet cache keeps packages by id+version: drop this version, so we test the one just packed. Only this one:
# the services on this machine may use the others (without them, NETSDK1064 until the next restore).
GLOBAL="$(dotnet nuget locals global-packages --list | sed 's/^global-packages: //')"
rm -rf "$GLOBAL"/stratumkit.*/"$VERSION"

echo "▶ Generate every feature combination worth checking (Stratum $VERSION)"
"${MSG[@]}" new Orders  -o "$WORK/full" --package-source "$PKGS"        >/dev/null && pass "full (default features)"
"${MSG[@]}" new Billing -o "$WORK/auth" --package-source "$PKGS" --auth >/dev/null && pass "full + auth"
"${MSG[@]}" new Catalog -o "$WORK/core" --package-source "$PKGS" \
  --no-observability --no-openapi --no-resilience --no-tests            >/dev/null && pass "core (framework only)"
"${MSG[@]}" new --from "$WORK/auth/stratum.json" -o "$WORK/from" --package-source "$PKGS" >/dev/null && pass "--from stratum.json"

echo "▶ Template sanity"
if grep -rn "@stratum:\|{{Service}}\|{{service-kebab}}\|{{DevPort}}\|{{StratumVersion}}\|__Service__" "$WORK"/{full,auth,core,from} ; then
  fail "unrendered template markers found"
fi
pass "no template markers left"
for f in $(find "$WORK"/{full,auth,core,from} -name "*.json"); do
  python3 -m json.tool "$f" >/dev/null || fail "invalid JSON: $f"
done
pass "all JSON files are valid"
diff -r "$WORK/auth" "$WORK/from" >/dev/null && pass "--from reproduces the same service" || fail "--from differs"
grep -q "Include=\"StratumKit.ServiceDefaults\" Version=\"$VERSION\"" "$WORK/core/Directory.Packages.props" \
  && pass "service pins StratumKit.ServiceDefaults $VERSION" || fail "StratumKit.ServiceDefaults version"

echo "▶ Build 'core' service (TreatWarningsAsErrors)"
dotnet build "$WORK/core" -c Release -v q -nologo "${AUDIT[@]}" >/dev/null || dotnet build "$WORK/core" -c Release -nologo "${AUDIT[@]}" | tail -20
pass "core builds against the local Stratum.ServiceDefaults package with zero warnings"

echo "▶ Run 'core' service and test the contract"
PORT=5987
APP_DIR="$WORK/core/src/Catalog.Api/bin/Release/net10.0"   # content root = cwd, where appsettings.json lives
(cd "$APP_DIR" && ASPNETCORE_URLS="http://127.0.0.1:$PORT" ASPNETCORE_ENVIRONMENT=Production \
  exec dotnet Catalog.Api.dll) >"$WORK/app.log" 2>&1 &
PID=$!
for _ in $(seq 1 50); do curl -sf "http://127.0.0.1:$PORT/health/live" >/dev/null 2>&1 && break; sleep 0.2; done

BASE="http://127.0.0.1:$PORT"
[[ "$(curl -s -o /dev/null -w '%{http_code}' $BASE/health/live)"  == 200 ]] && pass "/health/live 200"  || fail "/health/live"
[[ "$(curl -s -o /dev/null -w '%{http_code}' $BASE/health/ready)" == 200 ]] && pass "/health/ready 200" || fail "/health/ready"

PING="$(curl -s $BASE/api/v1/ping)"
grep -q '"service":"catalog"' <<<"$PING" && pass "/api/v1/ping → $PING" || fail "ping: $PING"

HDRS="$(curl -s -D - -o "$WORK/404.json" -H 'X-Correlation-ID: smoke-42' $BASE/nope)"
grep -qi '^content-type: application/problem+json' <<<"$HDRS" && pass "404 is application/problem+json" || fail "404 content-type"
grep -qi '^x-correlation-id: smoke-42' <<<"$HDRS"          && pass "X-Correlation-ID echoed"        || fail "correlation header"
grep -q '"correlationId":"smoke-42"' "$WORK/404.json"           && pass "ProblemDetails has correlationId" || fail "problem body"

BAD="$(curl -s -D - -o /dev/null -H 'X-Correlation-ID: <script>' $BASE/health/live | grep -i x-correlation-id || true)"
[[ "$BAD" != *"<script>"* ]] && pass "unsafe correlation id rejected" || fail "unsafe correlation id accepted"

head -c 1 "$WORK/app.log" | grep -q '{' && pass "logs are structured JSON in Production" || fail "logs not JSON"

kill "$PID"; wait "$PID" 2>/dev/null || true; PID=""

echo "▶ Startup fails fast on invalid configuration"
if (cd "$APP_DIR" && Service__Version=banana timeout 10 dotnet Catalog.Api.dll \
     --urls "http://127.0.0.1:$((PORT+1))") >"$WORK/bad.log" 2>&1; then
  fail "service started with invalid config"
fi
grep -q "SemVer" "$WORK/bad.log" && pass "invalid Service:Version stops startup with a clear message" || fail "no validation message"

echo "▶ stratum upgrade"
cp -r "$WORK/core" "$WORK/upgraded"
"${MSG[@]}" upgrade --path "$WORK/upgraded" --to 9.9.9 >/dev/null
grep -q 'Include="StratumKit.ServiceDefaults" Version="9.9.9"' "$WORK/upgraded/Directory.Packages.props" \
  && grep -q '"stratumVersion": "9.9.9"' "$WORK/upgraded/stratum.json" \
  && pass "upgrade bumps Stratum.* packages and stratum.json" || fail "upgrade"
"${MSG[@]}" enum add Tier --values "Basic, Gold" --path "$WORK/upgraded" >/dev/null
grep -q "Include=\"StratumKit.ServiceDefaults\" Version=\"$VERSION\"" "$WORK/upgraded/Directory.Packages.props" \
  && ! grep -q 'Version="9.9.9"' "$WORK/upgraded/Directory.Packages.props" \
  && pass "a change made with this Stratum puts every Stratum.* package at $VERSION" || fail "packages not aligned"

echo "▶ stratum add entity"
"${MSG[@]}" add entity Product  --path "$WORK/full" --props "Name:string, Price:decimal, Description:string?, Stock:int" >/dev/null
"${MSG[@]}" add entity Category --path "$WORK/full" --props "Title:string, Position:int?" --plural Categories >/dev/null
"${MSG[@]}" add entity Invoice  --path "$WORK/auth" --db sqlserver --props "Number:string, Total:decimal, Paid:bool" >/dev/null
pass "entities added (postgres + sqlserver)"
if "${MSG[@]}" add entity Product --path "$WORK/full" --props "Name:string" >/dev/null 2>&1; then fail "duplicate entity accepted"; fi
pass "duplicate entity rejected"
grep -q "MapProductEndpoints" "$WORK/full/src/Orders.Api/Features/FeatureRegistration.g.cs" \
  && grep -q "Npgsql.EntityFrameworkCore.PostgreSQL" "$WORK/full/Directory.Packages.props" \
  && grep -q '"Database"' "$WORK/full/src/Orders.Api/appsettings.Development.json" \
  && pass "registration, packages and connection string wired" || fail "entity wiring"
"${MSG[@]}" new --from "$WORK/full/stratum.json" -o "$WORK/regen" --package-source "$PKGS" >/dev/null && pass "stratum new --from regenerates the entities"

echo "▶ Clean Architecture + DDD"
"${MSG[@]}" new Catalog -o "$WORK/clean" --architecture clean-ddd --package-source "$PKGS" >/dev/null
"${MSG[@]}" add entity Product  --path "$WORK/clean" --props "Name:string, Price:decimal, Description:string?" >/dev/null
"${MSG[@]}" add entity Category --path "$WORK/clean" --props "Title:string, Position:int?" --plural Categories >/dev/null
for p in Domain Application Infrastructure Api; do
  [[ -f "$WORK/clean/src/Catalog.$p/Catalog.$p.csproj" ]] || fail "missing Catalog.$p"
done
grep -q "AggregateRoot<Guid>" "$WORK/clean/src/Catalog.Domain/Products/Product.g.cs" \
  && grep -q "ICommandHandler<CreateProduct, Guid>" "$WORK/clean/src/Catalog.Application/Products/ProductCommands.g.cs" \
  && grep -q "AddScoped<IProductRepository, ProductRepository>" "$WORK/clean/src/Catalog.Infrastructure/Persistence/RepositoryRegistration.g.cs" \
  && pass "Domain / Application / Infrastructure / Api with aggregates, use cases and repositories" || fail "clean-ddd structure"
if grep -rn "@stratum:\|{{Service}}\|{{Entity}}\|__Entity__" "$WORK/clean"; then fail "unrendered markers in clean-ddd"; fi
pass "no template markers left in clean-ddd"
# Names the compiler would confuse (0.54): a class called like the service (its root namespace) or like a .NET type.
CLASH_OUT="$("${MSG[@]}" add entity Catalog --path "$WORK/clean" --props "Name:string" 2>&1 || true)"
[[ "$CLASH_OUT" == *"igual que el servicio"* ]] && ! "${MSG[@]}" add entity Task --path "$WORK/clean" --props "Name:string" >/dev/null 2>&1 \
  && ! "${MSG[@]}" enum add Type --values "A, B" --path "$WORK/clean" >/dev/null 2>&1 \
  && ! "${MSG[@]}" new Guid -o "$WORK/guid" >/dev/null 2>&1 && [[ ! -d "$WORK/guid" ]] \
  && grep -q 'using Product = global::Catalog.Domain.Products.Product;' "$WORK/clean/src/Catalog.Application/Products/ProductQueries.g.cs" \
  && grep -q 'DbSet<global::Catalog.Domain.Products.Product> Products' "$WORK/clean/src/Catalog.Infrastructure/Persistence/CatalogDbContext.g.cs" \
  && pass "class names the compiler would confuse are refused (the service's namespace, Task, Type, Guid); the entity by its full name outside its folder" \
  || fail "name clashes: $CLASH_OUT"

echo "▶ Editable entities (stratum entity)"
CP="$WORK/clean/src/Catalog.Domain/Products/Product.cs"
# User code in the partial class: must survive every regeneration.
cat > "$CP" <<'CS'
using Stratum.Ddd;

namespace Catalog.Domain.Products;

public sealed partial class Product
{
    partial void EnsureInvariants()
    {
        if (Price < 0)
        {
            throw new DomainException("Price can't be negative.");
        }
    }

    public string Label => $"{Name} ({Price})";
}
CS
OUT=$("${MSG[@]}" entity update Product --path "$WORK/clean" --props "Title:string, Price:decimal, Stock:int" --rename Name=Title)
grep -q "Product.Name se renombra a Title" <<<"$OUT" && grep -q "Product.Description se elimina" <<<"$OUT" \
  && pass "update warns about renamed/removed properties used in user code" || { echo "$OUT"; fail "entity update warnings"; }
grep -q "Label => " "$CP" && grep -q "public string Title" "$WORK/clean/src/Catalog.Domain/Products/Product.g.cs" \
  && ! grep -q "Description" "$WORK/clean/src/Catalog.Domain/Products/Product.g.cs" \
  && pass "properties regenerated in .g.cs, user partial untouched" || fail "entity update"
grep -q '"from": "Name"' "$WORK/clean/stratum.json" && pass "rename recorded in stratum.json (pendingRenames)" || fail "pendingRenames"
sed -i 's/{Name} ({Price})/{Title} ({Price})/' "$CP"
"${MSG[@]}" entity update Product --path "$WORK/clean" --props "Title:string, Price:decimal, Stock:int" | grep -q "Nada que cambiar" \
  && pass "no-op update changes nothing" || fail "no-op update"
"${MSG[@]}" add entity Tag --path "$WORK/clean" --props "Label:string" >/dev/null
"${MSG[@]}" entity remove Tag --path "$WORK/clean" --delete-own-files >/dev/null
if find "$WORK/clean" -path "*Tag*" -name "*.cs" | grep -q .; then fail "entity remove left files"; fi
grep -q "Tag" "$WORK/clean/src/Catalog.Infrastructure/Persistence/CatalogDbContext.g.cs" && fail "Tag still in DbContext"
pass "entity remove deletes its files and registrations"
# References between entities and aggregate operations (built and tested below with the full services).
"${MSG[@]}" add entity Review --path "$WORK/clean" --props "Text:string, Product:Product, ReplyToId:Review?" >/dev/null
"${MSG[@]}" entity operation add Product Discontinue --params "Reason:string" --path "$WORK/clean" >/dev/null
"${MSG[@]}" entity operation add Product Restock --path "$WORK/clean" >/dev/null
CR="$WORK/clean/src"
grep -q "HasOne<global::Catalog.Domain.Products.Product>().WithMany().HasForeignKey(e => e.ProductId)" "$CR/Catalog.Infrastructure/Persistence/Reviews/ReviewConfiguration.g.cs" \
  && grep -q "MissingReferenceAsync" "$CR/Catalog.Application/Reviews/ReviewCommands.g.cs" \
  && grep -q "InUseAsync" "$CR/Catalog.Infrastructure/Persistence/Products/ProductIntegrity.g.cs" \
  && grep -q "public partial void Discontinue(string reason)" "$CR/Catalog.Domain/Products/Product.Discontinue.cs" \
  && grep -q '"/{id:guid}/discontinue"' "$CR/Catalog.Api/Features/Products/ProductOperationEndpoints.g.cs" \
  && grep -q "record ProductRestocked(Guid ProductId)" "$CR/Catalog.Domain/Products/ProductOperations.g.cs" \
  && ! "${MSG[@]}" entity remove Product --path "$WORK/clean" >/dev/null 2>&1 \
  && pass "clean-ddd: references (foreign keys, checks) and aggregate operations" || fail "clean-ddd references/operations"
# Specification and user stories (on a copy: docs/ doesn't change how the service builds).
cp -r "$WORK/clean" "$WORK/clean-docs"
DOCS="$WORK/clean-docs/docs"
"${MSG[@]}" spec --path "$WORK/clean-docs" >/dev/null
STORY="$(ls "$DOCS"/historias/CAT-*-product-discontinue.md 2>/dev/null | head -1)"
[[ -f "$DOCS/especificacion.g.md" && -f "$DOCS/contexto.md" && -n "$STORY" ]] \
  && grep -q '/api/v1/products/{id}/discontinue' "$DOCS/especificacion.g.md" \
  && grep -q 'Característica: Discontinue de Product' "$STORY" \
  && "${MSG[@]}" spec --path "$WORK/clean-docs" | grep -q 'al día' \
  && pass "spec: especificación, contexto e historias con criterios en Gherkin" || fail "spec"
echo "mía" >> "$STORY"
"${MSG[@]}" entity operation add Product Archive --path "$WORK/clean-docs" >/dev/null
grep -q '/api/v1/products/{id}/archive' "$DOCS/especificacion.g.md" && ls "$DOCS"/historias/CAT-*-product-archive.md >/dev/null 2>&1 \
  && tail -1 "$STORY" | grep -q "mía" \
  && pass "spec: a model change updates the specification and adds the new story (the user's stay)" || fail "spec not kept up to date"
# Stories, spec-driven (0.85): a story of yours with its scenarios, rules and the model it needs; its plan; its tasks
# (the generated story of an operation: its rule file, done when it's no longer the skeleton); a test per scenario.
NEW_STORY="$("${MSG[@]}" story new "Precio nunca negativo" --as gestor --want "que ningun producto tenga precio negativo" --so "no vender a perdidas" --path "$WORK/clean-docs")"
STORY_FILE="$WORK/clean-docs/$(sed -n 's/^✔ //p' <<<"$NEW_STORY" | head -1)"
STORY_ID="$(basename "$STORY_FILE" | cut -d- -f1-2)"
python3 - "$STORY_FILE" <<'PY'
import sys
p = sys.argv[1]; s = open(p).read()
s = s.replace("  Escenario: _(por completar)_\n    Dado …\n    Cuando …\n    Entonces …",
              "  Escenario: Precio negativo\n    Cuando creo un producto con precio -1\n    Entonces la respuesta es 400")
s = s.replace("- [ ] _(por completar: cada regla, con su escenario arriba)_", "- [x] El precio es 0 o más")
s = s.replace('# stratum entity update Booking --props "…"\n', "stratum rule set Product.Price --min 0\n")
open(p, "w").write(s)
PY
mkdir -p "$WORK/clean-docs/tests/Catalog.Api.Tests/Stories"
printf 'namespace Catalog.Api.Tests.Stories;\npublic sealed class PriceTests\n{\n    [Fact]\n    [Trait("Escenario", "%s · Precio negativo")]\n    public void NegativePriceIsRejected() { }\n}\n' "$STORY_ID" > "$WORK/clean-docs/tests/Catalog.Api.Tests/Stories/PriceTests.cs"
SHOW="$("${MSG[@]}" story show "$STORY_ID" --path "$WORK/clean-docs")"
PLAN="$("${MSG[@]}" story plan "$STORY_ID" --path "$WORK/clean-docs")"
"${MSG[@]}" story plan "$STORY_ID" --apply --path "$WORK/clean-docs" >/dev/null
PLANNED="$("${MSG[@]}" story plan "$STORY_ID" --path "$WORK/clean-docs")"
DISC_ID="$(basename "$STORY" | cut -d- -f1-2)"
DISC_BEFORE="$("${MSG[@]}" story show "$DISC_ID" --path "$WORK/clean-docs")"
sed -i 's|// 1. Check the rule;.*|if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("Falta el motivo.");|' "$WORK/clean-docs/src/Catalog.Domain/Products/Product.Discontinue.cs"
DISC_AFTER="$("${MSG[@]}" story show "$DISC_ID" --path "$WORK/clean-docs")"
LIST="$("${MSG[@]}" story list --path "$WORK/clean-docs")"
"${MSG[@]}" story status "$STORY_ID" verificada --path "$WORK/clean-docs" >/dev/null 2>&1 && VERIFY_CODE=0 || VERIFY_CODE=$?
[[ "$SHOW" == *"Como gestor quiero que ningun producto tenga precio negativo"* && "$SHOW" == *"✔ Precio negativo  (test PriceTests.NegativePriceIsRejected)"* \
   && "$PLAN" == *"+ stratum rule set Product.Price --min 0"* && "$PLANNED" == *"✔ stratum rule set Product.Price --min 0"* \
   && "$(grep -c '"min": 0' "$WORK/clean-docs/stratum.json")" -ge 1 && "$(grep -c '^\*\*Estado:\*\* planificada' "$STORY_FILE")" == 1 \
   && "$DISC_BEFORE" == *"○ La regla de Product Discontinue"* && "$DISC_AFTER" == *"✔ La regla de Product Discontinue"* \
   && "$LIST" == *"PLANIFICADA (1)"* && "$VERIFY_CODE" != 0 ]] \
  && pass "story: a story of yours (scenarios, rules, model), its plan applied, its tasks and the test of each scenario" \
  || { echo "$SHOW"; echo "$PLAN"; echo "$PLANNED"; echo "$DISC_BEFORE" | grep -A3 Tareas; echo "$DISC_AFTER" | grep -A3 Tareas; echo "$LIST"; fail "story"; }
# Changes, spec-driven like OpenSpec (0.86): a change with its requirement and scenario, its design (a model command
# under its service), the task the design adds when applied, the coherence check and the archive to the living spec.
NEW_CHANGE="$("${MSG[@]}" change new "Destacar productos" --services Catalog --why "Vender mas lo que interesa." --path "$WORK/clean-docs")"
CHANGE_DIR="$WORK/clean-docs/$(sed -n 's/^✔ \([^ ]*\)\/ .*/\1/p' <<<"$NEW_CHANGE" | head -1)"
CHANGE_ID="$(basename "$CHANGE_DIR" | cut -d- -f1-2)"
DRAFT_CODE=0; "${MSG[@]}" change analyze "$CHANGE_ID" --path "$WORK/clean-docs" >/dev/null 2>&1 || DRAFT_CODE=$?
python3 - "$CHANGE_DIR" <<'PY'
import sys, os
d = sys.argv[1]
def edit(name, old, new):
    p = os.path.join(d, name); s = open(p).read(); assert old in s, (name, old); open(p, "w").write(s.replace(old, new))
edit("propuesta.md", "- _(por completar)_", "- Una operacion para destacar un producto.")
p = os.path.join(d, "requisitos.md"); s = open(p).read()
s = s[:s.index("\n## R1") + 1] + """## R1 · Destacar un producto

**Servicio:** Catalog

CUANDO el gestor destaca un producto, EL SISTEMA DEBE marcarlo como destacado.

```gherkin
Escenario: Destacar un producto
  Cuando destaco un producto
  Entonces sale destacado
```
"""
open(p, "w").write(s)
open(os.path.join(d, "diseno.md"), "w").write("# Diseño\n\n## Modelo\n\n### Catalog\n\n```bash\nstratum entity operation add Product Promote\n```\n")
edit("tareas.md", "- [ ] …", "- [ ] R1 · Mostrar los destacados primero")
PY
mkdir -p "$WORK/clean-docs/tests/Catalog.Api.Tests/Changes"
printf 'namespace Catalog.Api.Tests.Changes;\npublic sealed class PromoteTests\n{\n    [Fact]\n    [Trait("Escenario", "%s · Destacar un producto")]\n    public void PromoteMarksIt() { }\n}\n' "$CHANGE_ID" > "$WORK/clean-docs/tests/Catalog.Api.Tests/Changes/PromoteTests.cs"
CPLAN="$("${MSG[@]}" change plan "$CHANGE_ID" --path "$WORK/clean-docs")"
CAPPLY="$("${MSG[@]}" change plan "$CHANGE_ID" --apply --path "$WORK/clean-docs")"
"${MSG[@]}" change task "$CHANGE_ID" "R1 · Mostrar los destacados primero" --path "$WORK/clean-docs" >/dev/null
sed -i 's|// 1. Check the rule;.*|if (Title.Length == 0) throw new DomainException("Sin titulo.");|' "$WORK/clean-docs/src/Catalog.Domain/Products/Product.Promote.cs"
CSHOW="$("${MSG[@]}" change show "$CHANGE_ID" --path "$WORK/clean-docs")"
CANALYZE="$("${MSG[@]}" change analyze "$CHANGE_ID" --path "$WORK/clean-docs")"
PLAN_TASKS="$(grep -c 'Product.Promote.cs' "$CHANGE_DIR/tareas.md")"
ARCHIVE_CODE=0; "${MSG[@]}" change archive "$CHANGE_ID" --path "$WORK/clean-docs" >/dev/null 2>&1 || ARCHIVE_CODE=$?
"${MSG[@]}" change archive "$CHANGE_ID" --force --path "$WORK/clean-docs" >/dev/null
CLIST="$("${MSG[@]}" change list --all --path "$WORK/clean-docs")"
[[ "$DRAFT_CODE" != 0 && "$CPLAN" == *"+ stratum entity operation add Product Promote"* && "$CAPPLY" == *"1 tarea(s) nueva(s)"* \
   && "$PLAN_TASKS" == 1 && "$CSHOW" == *"Tareas: 2 de 2 hechas"* \
   && "$CSHOW" == *"✔ Destacar un producto  (PromoteTests.PromoteMarksIt)"* && "$CANALYZE" == *"✔ coherente"* && "$ARCHIVE_CODE" != 0 \
   && -f "$WORK/clean-docs/docs/specs/Catalog.md" && "$(grep -c '^## Destacar un producto' "$WORK/clean-docs/docs/specs/Catalog.md")" == 1 \
   && ! -d "$CHANGE_DIR" && "$CLIST" == *"ARCHIVADOS (1)"* ]] \
  && pass "change: proposal, requirement with its scenario and test, design applied (its task added), coherent, archived to the living spec" \
  || { echo "$NEW_CHANGE"; echo "$CPLAN"; echo "$CAPPLY"; echo "$CSHOW"; echo "$CANALYZE"; echo "$CLIST"; fail "change"; }
# 0.87: a service's command under ### sistema and a heading with spaces in front are pointed out; archiving an
# unverified change says what it still needs.
"${MSG[@]}" change new "Cambio a medias" --services Catalog --path "$WORK/clean-docs" >/dev/null
HALF_DIR="$(ls -d "$WORK/clean-docs/docs/cambios/"CAM-*-cambio-a-medias)"
HALF_ID="$(basename "$HALF_DIR" | cut -d- -f1-2)"
printf '# Diseño · %s\n\n  ## Modelo\n\n### sistema\n\n```bash\nstratum add entity Tag --props "Name:string"\n```\n' "$HALF_ID" > "$HALF_DIR/diseno.md"
HALF_ANALYZE="$("${MSG[@]}" change analyze "$HALF_ID" --path "$WORK/clean-docs" || true)"
HALF_ARCHIVE="$("${MSG[@]}" change archive "$HALF_ID" --path "$WORK/clean-docs" 2>&1 || true)"
[[ "$HALF_ANALYZE" == *"está bajo ### sistema"* && "$HALF_ANALYZE" == *"Título con espacios delante"* && "$HALF_ARCHIVE" == *"Le falta:"* && "$HALF_ARCHIVE" == *"hueco(s)"* ]] \
  && pass "change: a service command under ### sistema and indented headings are pointed out; archive says what's missing" \
  || { echo "$HALF_ANALYZE"; echo "$HALF_ARCHIVE"; fail "change coherence (0.87)"; }
# 0.88: the plan is simulated in order on a copy (a command that needs an earlier one isn't a failure, and the system
# doesn't change), a service's block can come back further down, and applying twice changes nothing.
"${MSG[@]}" change new "Paquetes" --services Catalog --path "$WORK/clean-docs" >/dev/null
PACK_DIR="$(ls -d "$WORK/clean-docs/docs/cambios/"CAM-*-paquetes)"
PACK_ID="$(basename "$PACK_DIR" | cut -d- -f1-2)"
printf '# Diseño · %s\n\n## Modelo\n\n### Catalog\n\n```bash\nstratum valueobject add Weight --props "Grams:int"\n```\n\n### Catalog\n\n```bash\nstratum add entity Parcel --props "Code:string, Weight:Weight"\n```\n' "$PACK_ID" > "$PACK_DIR/diseno.md"
PACK_PLAN="$(cd / && "${MSG[@]}" change plan "$PACK_ID" --path "$WORK/clean-docs")"
PACK_UNTOUCHED="$(grep -c '"Weight"' "$WORK/clean-docs/stratum.json" || true)"
"${MSG[@]}" change plan "$PACK_ID" --apply --path "$WORK/clean-docs" >/dev/null
PACK_AGAIN_CODE=0; PACK_AGAIN="$("${MSG[@]}" change plan "$PACK_ID" --apply --path "$WORK/clean-docs")" || PACK_AGAIN_CODE=$?
PACK_SHOW="$("${MSG[@]}" change show "$PACK_ID" --path "$WORK/clean-docs")"   # 0.89: each step in words
[[ "$PACK_PLAN" != *"✕"* && "$PACK_PLAN" == *"2 cambio(s) por aplicar"* && "$PACK_UNTOUCHED" == 0 \
   && "$(grep -c '"Parcel"' "$WORK/clean-docs/stratum.json")" -ge 1 && "$PACK_AGAIN_CODE" == 0 && "$PACK_AGAIN" == *"tiene lo que pide el cambio"* \
   && "$PACK_SHOW" == *"1. Valor compuesto Weight: Grams (número)"* && "$PACK_SHOW" == *"2. Entidad Parcel: Code (texto), Weight (Weight)"* ]] \
  && pass "change plan: simulated in order on a copy (no false failures, system untouched), repeated blocks in order, applying twice changes nothing" \
  || { echo "$PACK_PLAN"; echo "$PACK_AGAIN"; fail "change plan (0.88)"; }
# 0.90: change mode. The Studio keeps a service's whole model in the change (modelo/<servicio>.json) and the design
# applies it with "stratum model apply --from"; the system doesn't change until the plan is applied.
"${MSG[@]}" change new "Modelo del Studio" --services Catalog --path "$WORK/clean-docs" >/dev/null
MOD_DIR="$(ls -d "$WORK/clean-docs/docs/cambios/"CAM-*-modelo-del-studio)"
MOD_ID="$(basename "$MOD_DIR" | cut -d- -f1-2)"
rm -rf "$WORK/model-edit" && cp -r "$WORK/clean-docs" "$WORK/model-edit"
"${MSG[@]}" enum add Color --values "Red, Green" --path "$WORK/model-edit" >/dev/null
mkdir -p "$MOD_DIR/modelo" && cp "$WORK/model-edit/stratum.json" "$MOD_DIR/modelo/catalog.json"
printf '# Diseño · %s\n\n## Modelo\n\n### Catalog\n\n```bash\nstratum model apply --from docs/cambios/%s/modelo/catalog.json\n```\n' "$MOD_ID" "$(basename "$MOD_DIR")" > "$MOD_DIR/diseno.md"
MOD_SHOW="$("${MSG[@]}" change show "$MOD_ID" --path "$WORK/clean-docs")"
MOD_PLAN="$(cd / && "${MSG[@]}" change plan "$MOD_ID" --path "$WORK/clean-docs")"
MOD_UNTOUCHED="$(grep -c '"Color"' "$WORK/clean-docs/stratum.json" || true)"
"${MSG[@]}" change plan "$MOD_ID" --apply --path "$WORK/clean-docs" >/dev/null
MOD_AGAIN="$("${MSG[@]}" model apply --from "$MOD_DIR/modelo/catalog.json" --path "$WORK/clean-docs" --dry-run)"
[[ "$MOD_SHOW" == *"1. Modelo de Catalog editado en el Studio"* && "$MOD_SHOW" == *"· añade el enumerado Color (Red, Green)"* \
   && "$MOD_PLAN" != *"✕"* && "$MOD_PLAN" == *"1 cambio(s) por aplicar"* && "$MOD_UNTOUCHED" == 0 \
   && "$(grep -c '"Color"' "$WORK/clean-docs/stratum.json")" -ge 1 && "$MOD_AGAIN" == *"Nada que cambiar"* ]] \
  && pass "change mode: a model saved in the change is described in words, planned on a copy and applied once" \
  || { echo "$MOD_SHOW"; echo "$MOD_PLAN"; echo "$MOD_AGAIN"; fail "change mode (0.90)"; }
# 0.91: a design proposal (from the assistant, Claude Code or a file) is checked on a copy: each step in words, ✓ or ✕;
# with failures nothing is added; when it works it goes to diseno.md (and its reasons to ## Decisiones), the system untouched.
"${MSG[@]}" change new "Propuesta de diseño" --services Catalog --path "$WORK/clean-docs" >/dev/null
PROP_DIR="$(ls -d "$WORK/clean-docs/docs/cambios/"CAM-*-propuesta-de-diseno)"
PROP_ID="$(basename "$PROP_DIR" | cut -d- -f1-2)"
printf '%s' '{"steps":[{"service":null,"command":"stratum enum add Size --values \"S, M, L\""},{"service":"Catalog","command":"stratum entity operation add Nope Archive"}]}' > "$WORK/proposal-bad.json"
printf '%s' '{"steps":[{"service":"Catalog","command":"stratum enum add Size --values \"S, M, L\"","why":"R1 · las tallas"}],"decisions":"Las tallas son fijas."}' > "$WORK/proposal-ok.json"
PROP_BAD="$("${MSG[@]}" change propose "$PROP_ID" --from "$WORK/proposal-bad.json" --apply --path "$WORK/clean-docs" || true)"
PROP_CLEAN="$(grep -c '^stratum ' "$PROP_DIR/diseno.md" || true)"
PROP_OK="$("${MSG[@]}" change propose "$PROP_ID" --from "$WORK/proposal-ok.json" --apply --path "$WORK/clean-docs")"
PROP_AGAIN="$("${MSG[@]}" change propose "$PROP_ID" --from "$WORK/proposal-ok.json" --path "$WORK/clean-docs")"
[[ "$PROP_BAD" == *"✕ 1. Lista de valores Size: S, M, L"*"falta el servicio"* && "$PROP_BAD" == *"No existe la entidad 'Nope'"* \
   && "$PROP_BAD" == *"no se ha añadido nada"* && "$PROP_CLEAN" == 0 \
   && "$PROP_OK" == *"✓ 1. Lista de valores Size: S, M, L"* && "$PROP_OK" == *"✔ Añadidos 1 paso(s)"* \
   && "$(grep -c '^stratum enum add Size' "$PROP_DIR/diseno.md")" == 1 && "$(grep -c 'Las tallas son fijas' "$PROP_DIR/diseno.md")" == 1 \
   && "$(grep -c 'R1 · las tallas' "$PROP_DIR/diseno.md")" == 1 && "$(grep -c '"Size"' "$WORK/clean-docs/stratum.json" || true)" == 0 \
   && "$PROP_AGAIN" == *"ya están en el diseño"* ]] \
  && pass "change propose: a design proposal is checked on a copy (✓/✕ in words), added only when it works, never repeated" \
  || { echo "$PROP_BAD"; echo "$PROP_OK"; echo "$PROP_AGAIN"; fail "change propose (0.91)"; }
# 0.92: what looks wrong in a design is said before applying it (states that lead nowhere, commands outside ## Modelo), and
# once applied nothing is pending, although it has the states of an entity step by step.
"${MSG[@]}" change new "Paquetes con estado" --services Catalog --path "$WORK/clean-docs" >/dev/null
ST_DIR="$(ls -d "$WORK/clean-docs/docs/cambios/"CAM-*-paquetes-con-estado)"
ST_ID="$(basename "$ST_DIR" | cut -d- -f1-2)"
st_design() {   # $1: where Fail leads
  printf '# Diseño · %s\n\n## Modelo\n\n### Catalog\n\n```bash\nstratum enum add BoxStatus --values "Open, Closed, Broken"\nstratum add entity Box --props "Code:string, Status:BoxStatus"\nstratum entity operation add Box Close\nstratum entity lifecycle Box --state Status --transition "Close: Open -> Closed"\nstratum entity operation add Box Fail\nstratum entity lifecycle Box --state Status --transition "Close: Open -> Closed" --transition "Fail: Open -> %s"\n```\n' "$ST_ID" "$1" > "$ST_DIR/diseno.md"
}
st_design Open
ST_BAD="$("${MSG[@]}" change analyze "$ST_ID" --path "$WORK/clean-docs" || true)"
sed -i.bak 's/^## Modelo$/## Otra cosa/' "$ST_DIR/diseno.md" && rm -f "$ST_DIR/diseno.md.bak"
ST_OUT="$("${MSG[@]}" change analyze "$ST_ID" --path "$WORK/clean-docs" || true)"
st_design Broken
ST_OK="$("${MSG[@]}" change analyze "$ST_ID" --path "$WORK/clean-docs" || true)"
"${MSG[@]}" change plan "$ST_ID" --apply --path "$WORK/clean-docs" >/dev/null
ST_AGAIN="$("${MSG[@]}" change plan "$ST_ID" --path "$WORK/clean-docs")"
[[ "$ST_BAD" == *"Fail sale de Open y vuelve a Open"* && "$ST_BAD" == *"Ninguna acción lleva a Broken"* \
   && "$ST_OUT" == *"6 comandos fuera de «## Modelo»"* && "$ST_OK" != *"Ninguna acción"* && "$ST_OK" != *"fuera de"* \
   && "$ST_AGAIN" == *"ya tiene todo lo que pide"* ]] \
  && pass "change design: states that lead nowhere and commands outside ## Modelo are said; once applied nothing is pending" \
  || { echo "$ST_BAD"; echo "$ST_OUT"; echo "$ST_AGAIN"; fail "change design warnings (0.92)"; }
# 0.94: the next thing to do in a change, and what is badly written in its requirements.
"${MSG[@]}" change new "Siguiente paso" --services Catalog --path "$WORK/clean-docs" >/dev/null
NX_DIR="$(ls -d "$WORK/clean-docs/docs/cambios/"CAM-*-siguiente-paso)"
NX_ID="$(basename "$NX_DIR" | cut -d- -f1-2)"
now() { "${MSG[@]}" change show "$NX_ID" --path "$WORK/clean-docs" | grep '^Ahora: '; }
NX_1="$(now)"
sed -i.bak 's/_(por completar)_/Porque hace falta/' "$NX_DIR/propuesta.md" && rm -f "$NX_DIR/propuesta.md.bak"
NX_2="$(now)"
printf '# Requisitos\n\n**Servicio:** Catalog\n\n## R1 · Avisar\n\nCUANDO pasa algo, EL SISTEMA DEBE avisar.\n\n´´´gherkin\nEscenario: Avisa\n  Cuando pasa\n  Entonces avisa\n´´´\n' > "$NX_DIR/requisitos.md"
NX_BAD="$("${MSG[@]}" change analyze "$NX_ID" --path "$WORK/clean-docs" || true)"
NX_3="$(now)"
printf '# Requisitos\n\n## R1 · Avisar\n\n**Servicio:** Catalog\n\nCUANDO pasa algo, EL SISTEMA DEBE avisar.\n\n```gherkin\nEscenario: Avisa\n  Cuando pasa\n  Entonces avisa\n```\n' > "$NX_DIR/requisitos.md"
NX_4="$(now)"
[[ "$NX_1" == *"Completa la propuesta"* && "$NX_2" == *"primer requisito"* && "$NX_BAD" == *"fuera de un requisito"* && "$NX_BAD" == *"usa ´´´"* \
   && "$NX_3" == *"Arregla los requisitos"* && "$NX_4" == *"Haz el diseño"* ]] \
  && pass "change: the next thing to do, step by step; requirements badly written by hand are pointed out" \
  || { echo "$NX_1"; echo "$NX_2"; echo "$NX_BAD"; echo "$NX_3"; echo "$NX_4"; fail "change: next step (0.94)"; }
# 0.95: a handler from a form (with its repository query) and the test of a scenario, filled in from its own words.
GD="$WORK/guides"; mkdir -p "$GD"
"${MSG[@]}" new Sales -o "$GD/sales" --architecture clean-ddd >/dev/null
"${MSG[@]}" new Notices -o "$GD/notices" --architecture clean-ddd >/dev/null
"${MSG[@]}" add entity Order --props "Number:string, Total:decimal" --path "$GD/sales" >/dev/null
"${MSG[@]}" add entity Notice --props "OrderId:guid, Message:string" --path "$GD/notices" >/dev/null
for s in sales notices; do "${MSG[@]}" messaging on --broker inMemory --path "$GD/$s" >/dev/null; done
"${MSG[@]}" events on Order --path "$GD/sales" >/dev/null
"${MSG[@]}" subscribe "$GD/sales" Order.Created --path "$GD/notices" >/dev/null
GD_MISSING="$("${MSG[@]}" handler Order.Created --path "$GD/notices" 2>&1 || true)"
echo '{"entity":"Notice","once":["OrderId"],"values":{"OrderId":"event:Id","Message":"text:Pedido {Number}: {Total:0.00} EUR"}}' > "$GD/handler.json"
"${MSG[@]}" handler Order.Created --from "$GD/handler.json" --apply --path "$GD/notices" >/dev/null
GD_AGAIN="$("${MSG[@]}" handler Order.Created --from "$GD/handler.json" --apply --path "$GD/notices" 2>&1 || true)"
GD_HANDLER="$(cat "$GD/notices/src/Notices.Application/Events/Sales/OrderCreatedHandler.cs")"
"${MSG[@]}" change new "Avisos" --services Notices --path "$GD" >/dev/null
printf '# Requisitos\n\n## R1 · Un pedido avisa\n\n**Servicio:** notices\n\nCUANDO sales crea un pedido, EL SISTEMA DEBE avisar.\n\n```gherkin\nEscenario: Un pedido avisa\n  Cuando notices recibe que se creó el pedido\n  Entonces hay un aviso que dice "Pedido"\n```\n' > "$(ls -d "$GD/docs/cambios/"CAM-01-*)/requisitos.md"
"${MSG[@]}" change test CAM-01 "Un pedido avisa" --apply --path "$GD" >/dev/null
GD_TEST="$(cat "$GD/notices/tests/Notices.Api.Tests/Changes/Cam01Tests.cs")"
[[ "$GD_MISSING" == *"Escribe el texto de Message"* && "$GD_AGAIN" == *"ya tiene código tuyo"* && "$GD_HANDLER" == *'{integrationEvent.Total:0.00} EUR'* && "$GD_HANDLER" == *'ExistsAsync(integrationEvent.Id, cancellationToken)'* \
   && "$GD_TEST" == *'[Trait("Escenario", "CAM-01 · Un pedido avisa")]'* && "$GD_TEST" == *'Assert.Contains("Pedido", notice.Message'* ]] \
  && grep -q "ExistsAsync(Guid orderId" "$GD/notices/src/Notices.Infrastructure/Persistence/Notices/NoticeRepository.cs" \
  && pass "stratum handler and change test: written from a form, never over your code" \
  || { echo "$GD_MISSING"; echo "$GD_AGAIN"; echo "$GD_HANDLER"; echo "$GD_TEST"; fail "handler and test guides (0.95)"; }
# 0.97: a value that can't be repeated, and the test of a scenario that starts at the API.
"${MSG[@]}" add entity Customer --props "Name:string, Email:string" --path "$GD/notices" >/dev/null
"${MSG[@]}" rule set Customer.Email --format email --unique --path "$GD/notices" >/dev/null
printf '\n%s' "## R2 · Email único\n\n**Servicio:** notices\n\nCUANDO se crea un cliente con un email repetido, EL SISTEMA DEBE rechazarlo.\n\n\`\`\`gherkin\nEscenario: Un email repetido se rechaza\n  Dado un cliente con el email ana@correo.com\n  Cuando se crea otro cliente con el email ANA@correo.com\n  Entonces la API responde 422 y no se guarda\n\`\`\`\n" | sed 's/\\n/\n/g' >> "$(ls -d "$GD/docs/cambios/"CAM-01-*)/requisitos.md"
"${MSG[@]}" change test CAM-01 "Un email repetido se rechaza" --apply --path "$GD" >/dev/null
UQ_TEST="$(cat "$GD/notices/tests/Notices.Api.Tests/Changes/Cam01Tests.cs")"
[[ "$UQ_TEST" == *'Email: "ANA@correo.com"'* && "$UQ_TEST" == *'HttpStatusCode.UnprocessableEntity'* && "$UQ_TEST" != *'Assert.Fail'* ]] \
  && grep -q 'HasIndex(e => e.Email).IsUnique()' "$GD/notices/src/Notices.Infrastructure/Persistence/Customers/CustomerConfiguration.g.cs" \
  && grep -q 'DuplicateReferenceAsync' "$GD/notices/src/Notices.Application/Customers/CustomerCommands.g.cs" \
  && pass "a unique value, and the test of a scenario of the API" \
  || { echo "$UQ_TEST"; fail "unique values and API tests (0.97)"; }
# 0.96: undoing an applied change: the system exactly as it was; your code, only with --force, and a copy of it kept.
un_files() { (cd "$GD" && find . -type f ! -path './docs/*' ! -path '*/bin/*' ! -path '*/obj/*' | LC_ALL=C sort | xargs md5sum); }
"${MSG[@]}" change new "Clientes" --services clients --path "$GD" >/dev/null
UN_BEFORE="$(un_files)"
UN_NONE="$("${MSG[@]}" change undo CAM-02 --path "$GD" 2>&1 || true)"
"${MSG[@]}" change plan CAM-02 --apply --path "$GD" >/dev/null
UN_MADE="$([[ -f "$GD/clients/stratum.json" ]] && echo yes)"
echo "// mine" >> "$GD/clients/src/Clients.Api/Program.cs"
UN_ASK="$("${MSG[@]}" change undo CAM-02 --apply --path "$GD" 2>&1 || true)"
UN_DONE="$("${MSG[@]}" change undo CAM-02 --apply --force --path "$GD")"
UN_COPY="$(cat "$GD"/docs/cambios/CAM-02-*/codigo-guardado-*/clients/src/Clients.Api/Program.cs)"
[[ "$UN_NONE" == *"No hay nada guardado"* && "$UN_MADE" == yes && "$UN_ASK" == *"código tuyo"* && "$UN_DONE" == *"como antes de CAM-02"* && "$UN_COPY" == *"// mine"* \
   && ! -e "$GD/clients" && "$(un_files)" == "$UN_BEFORE" ]] \
  && pass "stratum change undo: the system as it was, and a copy of your code" \
  || { echo "$UN_NONE"; echo "$UN_ASK"; echo "$UN_DONE"; diff <(echo "$UN_BEFORE") <(un_files); fail "change undo (0.96)"; }
# 0.98: deployed to a Linux server from GitHub. The steps of the workflow run here, with an ssh that goes to a folder
# (the "server") and stand-ins for docker, aspire and curl: a version that works stays, one that doesn't goes back.
CD="$WORK/cd"; rm -rf "$CD"; mkdir -p "$CD/server" "$CD/bin" "$CD/runner"; cp -r "$GD" "$CD/sys"; rm -rf "$CD/sys/docs"
echo '{"github":{"layout":"system","repository":"acme/follow"}}' > "$CD/sys/stratum.workspace.json"
CD_NOT="$("${MSG[@]}" deploy github on --path "$CD/sys" 2>&1 || true)"
"${MSG[@]}" gateway on --path "$CD/sys" >/dev/null
"${MSG[@]}" deploy add docker --public-url https://1-2-3-4.sslip.io --path "$CD/sys" >/dev/null
CD_ON="$("${MSG[@]}" deploy github on --path "$CD/sys" 2>&1)"
CD_APP="$(basename "$(ls -d "$CD/sys/"*.AppHost)")"; CD_SYS="${CD_APP%.AppHost}"
printf '#!/bin/bash\n[ "$1" = server ] || exit 9; cd "$CD_HOME" && HOME="$CD_HOME" exec bash -c "$2"\n' > "$CD/bin/ssh"
printf '#!/bin/bash\n[ "$1" = ps ] && echo "x-1|running|Up 3 seconds|$HOME/stratum/%s/app/x"; exit 0\n' "$CD_SYS" > "$CD/bin/docker"
printf '#!/bin/bash\n[ ! -f broken ]\n' > "$CD/bin/aspire"; printf '#!/bin/bash\nprintf 200\n' > "$CD/bin/curl"; chmod +x "$CD/bin/"*
cd_deploy() {   # the steps of the deploy job, as GitHub would run them
  rm -rf "$CD/runner"; mkdir -p "$CD/runner/home"; git clone -q "$CD/sys" "$CD/runner/version"; cp -r "$CD/runner/version" "$CD/runner/tools"; : > "$CD/env"
  python3 - "$CD" <<'PY'
import os, re, subprocess, sys, yaml
cd = sys.argv[1]
job = yaml.safe_load(open(f"{cd}/runner/tools/.github/workflows/deploy.yml"))["jobs"]["deploy"]
known = {"vars.DEPLOY_HOST": "srv", "vars.DEPLOY_USER": "stratum", "vars.DEPLOY_PORT || '22'": "22", "secrets.DEPLOY_SSH_KEY": os.environ.get("CD_KEY", "llave\r\nde prueba"), "vars.DEPLOY_KNOWN_HOSTS": "srv ssh-ed25519 AAAA"}
value = lambda text: re.sub(r"\$\{\{ (.+?) \}\}", lambda m: known[m[1]], str(text))
base = {**os.environ, "HOME": f"{cd}/runner/home", "CD_HOME": f"{cd}/server", "GITHUB_ENV": f"{cd}/env", "PATH": f"{cd}/bin:" + os.environ["PATH"], "STRATUM_DEPLOY_PAUSE": "0", "STRATUM_DEPLOY_WAIT": "5"}
base |= {k: value(v) for k, v in job["env"].items()}
code = 0
for step in job["steps"]:
    if "run" not in step or (code and step.get("if") != "always()"): continue
    late = dict(line.split("=", 1) for line in open(f"{cd}/env").read().split() if "=" in line)
    env = {**base, **late, **{k: value(v) for k, v in step.get("env", {}).items()}}
    done = subprocess.run(["bash", "-eo", "pipefail", "-c", step["run"]], cwd=f"{cd}/runner/" + step.get("working-directory", ""), env=env)
    code = code or done.returncode
sys.exit(code)
PY
}
cd_commit() { git -C "$CD/sys" add -A && git -C "$CD/sys" -c user.name=smoke -c user.email=smoke@example.com commit -qm "$1"; git -C "$CD/sys" rev-parse --short=12 HEAD; }
git -C "$CD/sys" init -q -b main; CD_V1="$(cd_commit uno)"
CD_NOKEY="$(CD_KEY="" cd_deploy 2>&1 || true)"
CD_OK="$(cd_deploy 2>&1)" && CD_OK_CODE=0 || CD_OK_CODE=1; CD_NOW1="$(cat "$CD/server/stratum/$CD_SYS/current" 2>/dev/null)"
touch "$CD/sys/broken"; CD_V2="$(cd_commit dos)"
CD_BAD="$(cd_deploy 2>&1)" && CD_BAD_CODE=0 || CD_BAD_CODE=1
CD_NOW2="$(cat "$CD/server/stratum/$CD_SYS/current" 2>/dev/null)"
# With the backups in the server (1.3): one before touching anything, and how they are at the end.
printf '#!/bin/bash\nif [[ "$*" == *service=backups* ]]; then echo "b1|$HOME/stratum/%s/app/x"; elif [ "$1" = ps ]; then echo "x-1|running|Up 3 seconds|$HOME/stratum/%s/app/x"; elif [ "$1" = exec ]; then echo "[$*]"; [ ! -f "$HOME/nobackup" ] || exit 1; fi\n' "$CD_SYS" "$CD_SYS" > "$CD/bin/docker"
rm "$CD/sys/broken"; CD_V3="$(cd_commit tres)"; CD_BK="$(cd_deploy 2>&1 || true)"; touch "$CD/server/nobackup"; CD_NOBK="$(cd_deploy 2>&1 || true)"
[[ "$CD_BK" == *"[exec b1 backup now]"*"Desplegando $CD_V3"*"[exec b1 backup status]"*"OK: $CD_V3"* && "$CD_BK" != *AVISO* && "$CD_NOBK" == *"AVISO: no se ha podido hacer una copia"*"OK: $CD_V3"* && "$CD_OK" != *AVISO* ]] \
  && pass "deploy github: a backup before each deployment" || { echo "$CD_BK"; echo "$CD_NOBK"; fail "deploy github: backups (1.3)"; }
CD_OFF="$("${MSG[@]}" deploy github off --path "$CD/sys" 2>&1)"
[[ "$CD_NOT" == *"no se despliega con Docker todavía"* && "$CD_ON" == *"con cada cambio de main"*"gh secret set DEPLOY_SSH_KEY"* && "$CD_NOKEY" == *"Falta configurar el servidor en GitHub (KEY)"* \
   && $CD_OK_CODE == 0 && "$CD_NOW1" == "$CD_V1" && $CD_BAD_CODE == 1 && "$CD_NOW2" == "$CD_V1" && ! -e "$CD/server/stratum/$CD_SYS/app/broken" && ! -e "$CD/runner/home/.ssh" \
   && "$CD_OFF" == *"- .github/deploy/server.sh"* && ! -e "$CD/sys/.github/workflows/deploy.yml" ]] \
  && pass "deploy github: the workflow takes a version to the server, and goes back if it doesn't work" \
  || { echo "$CD_NOT"; echo "$CD_ON"; echo "$CD_NOKEY"; echo "$CD_OK ($CD_OK_CODE $CD_NOW1 $CD_V1)"; echo "$CD_BAD ($CD_BAD_CODE $CD_NOW2)"; echo "$CD_OFF"; fail "deploy github (0.98)"; }
# 0.98.1: after applying a change, what it touches and who listens to its events is built. A new field of the event
# breaks a test of the other service: it's said in words, with the null it needs, and written with --fix.
CB="$WORK/change-build"; rm -rf "${CB:?}"; mkdir -p "$CB"
"${MSG[@]}" new Sales -o "$CB/sales" --architecture clean-ddd >/dev/null
"${MSG[@]}" new Notices -o "$CB/notices" --architecture clean-ddd >/dev/null
"${MSG[@]}" add entity Order --props "Number:string, Total:decimal" --path "$CB/sales" >/dev/null
"${MSG[@]}" add entity Notice --props "OrderId:guid, Message:string" --path "$CB/notices" >/dev/null
for s in sales notices; do "${MSG[@]}" messaging on --broker inMemory --path "$CB/$s" >/dev/null; done
"${MSG[@]}" events on Order --path "$CB/sales" >/dev/null
"${MSG[@]}" subscribe "$CB/sales" Order.Created --path "$CB/notices" >/dev/null
# Only the contract and the tests, in a project of their own: seconds, and no packages.
rm -f "${CB:?}"/*/*.slnx "${CB:?}"/*/Directory.*
CB_PROPS='<TargetFramework>net10.0</TargetFramework><EnableDefaultCompileItems>false</EnableDefaultCompileItems><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings>'
echo "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>$CB_PROPS</PropertyGroup></Project>" > "$CB/sales/toy.csproj"
echo "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>$CB_PROPS</PropertyGroup><ItemGroup><Compile Include=\"src/**/IntegrationEvents/**/*.cs;tests/**/Changes/*.cs;tests/**/TestEvents.g.cs;stub.cs\" /></ItemGroup></Project>" > "$CB/notices/toy.csproj"
echo 'namespace Stratum.Messaging { public abstract record IntegrationEvent; [AttributeUsage(AttributeTargets.Class)] public sealed class IntegrationEventAttribute(string topic) : Attribute { public string Topic => topic; } }' > "$CB/notices/stub.cs"
CB_TESTS="$CB/notices/tests/Notices.Api.Tests/Changes/Cam00Tests.cs"; mkdir -p "$(dirname "$CB_TESTS")"
printf 'using Notices.IntegrationEvents.Sales;\nnamespace Notices.Api.Tests.Changes;\ninternal static class Cam00Tests\n{\n    public static OrderCreated One() => new OrderCreated(Guid.NewGuid(), "a, b", 3m);\n    public static OrderCreated Two() => TestEvents.OrderCreated(Number: "a");\n}\n' > "$CB_TESTS"
"${MSG[@]}" change new "Cliente" --services sales --path "$CB" >/dev/null
python3 - "$(ls -d "$CB/docs/cambios/"CAM-01-*)/diseno.md" <<'PY'
import sys
text = open(sys.argv[1], encoding="utf-8").read()
step = '\n### sales\n\n```bash\nstratum entity update Order --props "Number:string, CustomerId:guid?, Total:decimal"\n```\n\n## Decisiones'
open(sys.argv[1], "w", encoding="utf-8").write(text.replace("\n## Decisiones", step, 1))
PY
CB_PLAN="$("${MSG[@]}" change plan CAM-01 --path "$CB")"
"${MSG[@]}" change plan CAM-01 --apply --path "$CB" >/dev/null
CB_BAD="$("${MSG[@]}" change build CAM-01 --path "$CB")" && CB_CODE=0 || CB_CODE=1
CB_FIX="$("${MSG[@]}" change build CAM-01 --fix --path "$CB" || true)"
CB_CLEAN="$("${MSG[@]}" clean --path "$CB")"
[[ "$CB_PLAN" == *"OrderCreated añade CustomerId"*"Cam00Tests.cs"* && $CB_CODE == 1 && "$CB_BAD" == *"✔ sales"* && "$CB_BAD" == *"a OrderCreated le falta el dato CustomerId"* && "$CB_BAD" == *"un error de compilación"* \
   && "$CB_FIX" == *"✔ notices (escucha a Sales): compila."* && "$CB_CLEAN" == *"2 proyecto(s)"* && ! -d "$CB/notices/obj" ]] \
  && grep -q 'new OrderCreated(Guid.NewGuid(), "a, b", null, 3m)' "$CB_TESTS" \
  && pass "change build: what a new field of an event breaks in another service, and its fix" \
  || { echo "$CB_PLAN"; echo "$CB_BAD"; echo "$CB_FIX"; echo "$CB_CLEAN"; fail "change build (0.98.1)"; }
# 0.99: the rules of the architecture (stratum.rules.json): said in the plan, a change that breaks one isn't applied, an
# exception needs its reason; and stratum check, one verdict with everything.
AR="$WORK/rules"; rm -rf "${AR:?}"; mkdir -p "$AR"
for s in Sales Notices; do "${MSG[@]}" new "$s" -o "$AR/$(echo "$s" | tr 'A-Z' 'a-z')" --architecture clean-ddd >/dev/null; done
"${MSG[@]}" add entity Order --props "Number:string, Email:string" --path "$AR/sales" >/dev/null
"${MSG[@]}" events on Order --path "$AR/sales" >/dev/null
"${MSG[@]}" rules init --path "$AR" >/dev/null
AR_ADD="$("${MSG[@]}" rules add never notices sales --because "Los avisos no saben de ventas" --path "$AR")"
AR_OK="$("${MSG[@]}" check --path "$AR")" && AR_OK_CODE=0 || AR_OK_CODE=1
"${MSG[@]}" change new "Avisar" --services notices --path "$AR" >/dev/null
python3 - "$(ls -d "$AR/docs/cambios/"CAM-01-*)/diseno.md" <<'PY'
import sys
text = open(sys.argv[1], encoding="utf-8").read()
step = '\n### notices\n\n```bash\nstratum subscribe sales Order.Created\n```\n\n## Decisiones'
open(sys.argv[1], "w", encoding="utf-8").write(text.replace("\n## Decisiones", step, 1))
PY
AR_PLAN="$("${MSG[@]}" change plan CAM-01 --path "$AR")"
AR_APPLY="$("${MSG[@]}" change plan CAM-01 --apply --path "$AR" 2>&1)" && AR_CODE=0 || AR_CODE=1
AR_BEFORE="$(grep -c '"subscriptions"' "$AR/notices/stratum.json" || true)"
AR_NOWHY="$("${MSG[@]}" rules allow A4 notices --path "$AR" 2>&1 || true)"
"${MSG[@]}" rules allow A4 notices --because "Lo pide R1" --path "$AR" >/dev/null
"${MSG[@]}" change plan CAM-01 --apply --path "$AR" >/dev/null
"${MSG[@]}" rules add private Email --path "$AR" >/dev/null
echo 'using Microsoft.EntityFrameworkCore;' > "$AR/sales/src/Sales.Domain/Mine.cs"
AR_BAD="$("${MSG[@]}" check --path "$AR")" && AR_BAD_CODE=0 || AR_BAD_CODE=1
AR_MD="$("${MSG[@]}" check --markdown --path "$AR" || true)"
[[ "$AR_ADD" == *"A4 · notices no depende de sales"* && $AR_OK_CODE == 0 && "$AR_OK" == *"Bien, a falta de compilar"* && "$AR_PLAN" == *"Rompe una regla de arquitectura: A4"*"Los avisos no saben de ventas"* \
   && $AR_CODE == 1 && "$AR_APPLY" == *"no se aplica"* && "$AR_BEFORE" == 0 && "$AR_NOWHY" == *"necesita su motivo"* && "$(grep -c '"subscriptions"' "$AR/notices/stratum.json")" == 1 \
   && $AR_BAD_CODE == 1 && "$AR_BAD" == *"A3 · sales: El dominio usa Microsoft.EntityFrameworkCore  (sales/src/Sales.Domain/Mine.cs:1)"* && "$AR_BAD" == *"A5 · sales: OrderCreated lleva Email"* && "$AR_BAD" == *"No está listo: 3"* && "$AR_MD" == "## ❌ No está listo"* ]] \
  && pass "architecture rules: a change that breaks one isn't applied, and stratum check gives one verdict" \
  || { echo "$AR_ADD"; echo "$AR_OK"; echo "$AR_PLAN"; echo "$AR_APPLY"; echo "$AR_NOWHY"; echo "$AR_BAD"; echo "$AR_MD"; fail "architecture rules (0.99)"; }
# 1.0: stratum eject, the system as an ordinary .NET solution in another folder: the packages are source code, nothing needs
# the tool, and the original stays as it was.
EJ="$WORK/eject"; EJO="$WORK/ejected"; rm -rf "${EJ:?}" "${EJO:?}"; mkdir -p "$EJ"
"${MSG[@]}" new Sales -o "$EJ/sales" --architecture clean-ddd >/dev/null
"${MSG[@]}" new Notices -o "$EJ/notices" >/dev/null
"${MSG[@]}" add entity Order --props "Number:string, Total:decimal" --path "$EJ/sales" >/dev/null
"${MSG[@]}" add entity Notice --props "Text:string" --path "$EJ/notices" >/dev/null
for s in sales notices; do "${MSG[@]}" messaging on --broker kafka --path "$EJ/$s" >/dev/null; done
"${MSG[@]}" events on Order --path "$EJ/sales" >/dev/null
"${MSG[@]}" subscribe "$EJ/sales" Order.Created --path "$EJ/notices" >/dev/null
"${MSG[@]}" rules init --path "$EJ" >/dev/null
"${MSG[@]}" spec --path "$EJ" >/dev/null
"${MSG[@]}" aspire --path "$EJ" >/dev/null
"${MSG[@]}" gateway on --path "$EJ" >/dev/null
mkdir -p "$EJ/.github/workflows"
cat > "$EJ/.github/workflows/system.yml" <<'YML'
# Generado por Stratum (stratum github).
name: system
on: [push]
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4

      # The rules and the contracts.
      - name: Check
        run: |
          dotnet tool install StratumKit.Cli --tool-path "$RUNNER_TEMP/stratum"
          "$RUNNER_TEMP/stratum/stratum" check

      - name: Build
        run: dotnet build
  plan:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
      - run: '"$RUNNER_TEMP/stratum/stratum" diff'
YML
EJ_BEFORE="$(cd "$EJ" && find . -type f -not -path '*/obj/*' -not -path '*/bin/*' -exec cksum {} + | LC_ALL=C sort)"
EJ_OUT="$("${MSG[@]}" eject --path "$EJ" --output "$EJO")" && EJ_CODE=0 || EJ_CODE=$?
EJ_AFTER="$(cd "$EJ" && find . -type f -not -path '*/obj/*' -not -path '*/bin/*' -exec cksum {} + | LC_ALL=C sort)"
EJ_AGAIN="$("${MSG[@]}" eject --path "$EJ" --output "$EJO" 2>&1 || true)"
EJ_LEFT="$(cd "$EJO" && { find . -name '*.g.cs' -o -name '*.g.md' -o -name 'stratum*.json'; grep -rlE 'StratumKit|stratum-hash' . || true; } | head -5)"
[[ $EJ_CODE == 0 && "$EJ_OUT" == *"el sistema sin Stratum"* && "$EJ_BEFORE" == "$EJ_AFTER" && "$EJ_AGAIN" == *"ya existe y no está vacía"* && -z "$EJ_LEFT" ]] \
  && [[ -f "$EJO/sales/src/Shared/Stratum.Messaging.Kafka/Stratum.Messaging.Kafka.csproj" && -f "$EJO/sales/src/Sales.Domain/Orders/Order.Generated.cs" && -f "$EJO/shared/LICENSE" ]] \
  && grep -q 'run: dotnet build' "$EJO/.github/workflows/system.yml" && ! grep -q 'plan:' "$EJO/.github/workflows/system.yml" && ! grep -rq 'tratum' "$EJO/.github" && dotnet build "$EJO/sales/src/Sales.Application" -v q -nologo >"$WORK/eject.log" 2>&1 \
  && pass "eject: the system without Stratum, in another folder; the original stays the same" \
  || { echo "$EJ_OUT"; echo "$EJ_AGAIN"; echo "$EJ_LEFT"; tail -20 "$WORK/eject.log" 2>/dev/null; grep -rn 'tratum' "$EJO/.github"; fail "eject (1.0)"; }
# 1.1: MongoDB as the database of a service: documents instead of tables, no migrations, and what it can't do is said.
MG="$WORK/mongo"; rm -rf "${MG:?}"; mkdir -p "$MG"
"${MSG[@]}" new Orders -o "$MG/orders" --architecture clean-ddd >/dev/null
"${MSG[@]}" enum add OrderStatus --values "Placed, Confirmed" --path "$MG/orders" >/dev/null
"${MSG[@]}" valueobject add Money --props "Currency:string, Amount:decimal" --path "$MG/orders" >/dev/null
"${MSG[@]}" add entity Customer --props "Name:string, Code:string?" --db mongodb --path "$MG/orders" >/dev/null
"${MSG[@]}" rule set Customer.Code --unique --path "$MG/orders" >/dev/null
MG_ADD="$("${MSG[@]}" add entity Order --props "Number:string, Total:Money, Status:OrderStatus, CustomerId:Customer" --path "$MG/orders")"
"${MSG[@]}" messaging on --broker kafka --path "$MG/orders" >/dev/null
"${MSG[@]}" aspire --name Shop --path "$MG" >/dev/null
MG_P="$MG/orders/src/Orders.Infrastructure/Persistence"
MG_NEW="$("${MSG[@]}" entity update Order --props "Code:string, Total:Money, Status:OrderStatus, CustomerId:Customer, Notes:string" --rename Number=Code --path "$MG/orders" --dry-run)"
MG_NO="$("${MSG[@]}" monolith on --path "$MG" 2>&1 || true) $("${MSG[@]}" deploy add docker --path "$MG" 2>&1 || true) $("${MSG[@]}" migration review --path "$MG/orders" 2>&1 || true)"
[[ "$MG_ADD" != *"dotnet ef"* ]] && grep -q 'UseMongoDB(connectionString)' "$MG_P/PersistenceExtensions.cs" && [[ -f "$MG_P/MongoSaveErrors.g.cs" ]] \
  && grep -q 'ToCollection("orders")' "$MG_P/Orders/OrderConfiguration.g.cs" && grep -q 'OwnsOne(e => e.Total' "$MG_P/Orders/OrderConfiguration.g.cs" \
  && grep -q 'HasOrderPreservingStorage' "$MG_P/Orders/OrderConfiguration.g.cs" && grep -q 'PartialFilterExpression' "$MG_P/Customers/CustomerConfiguration.g.cs" \
  && ! grep -q 'EntityFrameworkCore.Design\|Npgsql' "$MG/orders/Directory.Packages.props" && grep -q 'replSet rs0' "$MG/Shop.AppHost/StratumServices.g.cs" \
  && grep -q 'replSet rs0' "$MG/orders/compose.yaml" && ! grep -rq '@stratum' "$MG/orders" \
  && [[ "$MG_NEW" == *'$rename: { "Number": "Code" }'* && "$MG_NEW" == *'"Notes": { $exists: false }'* ]] \
  && [[ "$MG_NO" == *"no puede ser un módulo del monolito"* && "$MG_NO" == *"todavía no lo despliega"* && "$MG_NO" == *"no tiene migraciones"* ]] \
  && pass "MongoDB: documents, a replica set, no migrations; what a change leaves in the documents, and what isn't there yet" \
  || { echo "$MG_ADD"; echo "$MG_NEW"; echo "$MG_NO"; fail "MongoDB (1.1)"; }
# 1.2: turning the sign-in on with an ApiFactory.cs of yours, the backoffice's packages, a repository on master, and the
# validation of a value object's fields. All came out of using it for real.
NW="$WORK/v12"; rm -rf "${NW:?}"; mkdir -p "$NW"
"${MSG[@]}" new Orders -o "$NW/orders" --architecture clean-ddd --package-source "$PKGS" >/dev/null
"${MSG[@]}" valueobject add Money --props "Currency:string, Amount:decimal" --path "$NW/orders" >/dev/null
"${MSG[@]}" rule set Money.Currency --pattern '^[A-Z]{3}$' --example EUR --path "$NW/orders" >/dev/null
"${MSG[@]}" add entity Order --props "Number:string, Total:Money" --db postgres --path "$NW/orders" >/dev/null
NW_T="$NW/orders/tests/Orders.Api.Tests"; mkdir -p "$NW_T/Changes"
echo "// mine" >> "$NW_T/ApiFactory.cs"; cp "$NW_T/ApiFactory.cs" "$WORK/v12-factory.cs"
printf 'using System.Net;\n\nnamespace Orders.Api.Tests.Changes;\n\npublic sealed class MineTests(ApiFactory factory) : IClassFixture<ApiFactory>\n{\n    [Fact]\n    public async Task Mine()\n    {\n        using var client = factory.CreateClient();\n        using var response = await client.GetAsync(new Uri("/api/v1/orders", UriKind.Relative));\n        Assert.Equal(HttpStatusCode.OK, response.StatusCode);\n    }\n}\n' > "$NW_T/Changes/MineTests.cs"
NW_AUTH="$("${MSG[@]}" feature on auth --path "$NW/orders")"
[[ "$NW_AUTH" == *"tests/Orders.Api.Tests/Changes/MineTests.cs"* && "$NW_AUTH" != *"Stratum no los pisa"* ]] && cmp -s "$NW_T/ApiFactory.cs" "$WORK/v12-factory.cs" \
  && grep -q 'CreateAuthenticatedClient(this ApiFactory factory' "$NW_T/ApiFactory.g.cs" && grep -q 'Currency: "EUR"' "$NW_T/Features/OrderEndpointsTests.g.cs" \
  && pass "sign-in: ApiFactory.cs isn't needed for it, and your tests that call the API without a user are listed" \
  || { echo "$NW_AUTH"; fail "sign-in with an ApiFactory.cs of yours (1.2)"; }
"${MSG[@]}" aspire --name Shop --path "$NW" >/dev/null && "${MSG[@]}" gateway on --path "$NW" >/dev/null && "${MSG[@]}" backoffice on --path "$NW" >/dev/null
if command -v node >/dev/null; then
  NW_NONE="$("${MSG[@]}" check --path "$NW" || true)"; mkdir -p "$NW/Shop.Backoffice/node_modules/vite"; echo '{}' > "$NW/Shop.Backoffice/node_modules/vite/package.json"
  NW_HALF="$("${MSG[@]}" check --path "$NW" || true)"
  [[ "$NW_NONE" != *"stratum backoffice repair"* && "$NW_HALF" == *"están a medias: falla vite."*"stratum backoffice repair"* ]] \
    && pass "backoffice: packages left halfway are said (not installed yet is fine)" || { echo "$NW_HALF"; fail "backoffice packages (1.2)"; }
  rm "$NW/Shop.Backoffice/node_modules/vite/package.json" && rmdir "$NW/Shop.Backoffice/node_modules/vite" "$NW/Shop.Backoffice/node_modules"
fi
"${MSG[@]}" deploy add docker --path "$NW" >/dev/null
printf '{ "gitHub": { "repository": "acme/shop", "layout": "system" } }\n' > "$NW/stratum.workspace.json"
NWG=(git -C "$NW" -c user.name=smoke -c user.email=smoke@example.com -c core.autocrlf=false)
"${NWG[@]}" init -q && "${NWG[@]}" symbolic-ref HEAD refs/heads/master && "${NWG[@]}" add -A && "${NWG[@]}" commit -q -m base
git init -q --bare "$WORK/v12.git" && "${NWG[@]}" remote add origin "$WORK/v12.git" && "${NWG[@]}" push -q -u origin master 2>/dev/null
NW_ON="$("${MSG[@]}" deploy github on --path "$NW")"; NW_LOCAL="$("${MSG[@]}" deploy github --path "$NW" 2>&1 || true)"
"${NWG[@]}" add -A && "${NWG[@]}" commit -q -m deploy && "${NWG[@]}" push -q 2>/dev/null; NW_UP="$("${MSG[@]}" deploy github --path "$NW" 2>&1 || true)"
[[ "$NW_ON" == *"con cada cambio de master"* && "$NW_LOCAL" == *"no en la rama master de GitHub"* && "$NW_UP" != *"no en la rama"* ]] && grep -q 'branches: \[master\]' "$NW/.github/workflows/deploy.yml" \
  && pass "GitHub: a repository on master is deployed from master, and it says if the workflow isn't there yet" \
  || { echo "$NW_ON"; echo "$NW_LOCAL"; echo "$NW_UP"; fail "a repository on master (1.2)"; }
# 1.3: what a service asks of the row it points to in its copy of another service ("only an active player can book"), the
# event map that doesn't alarm when what travels is the same, and the backups of the server. All came out of using it for real.
RQ="$WORK/v13"; rm -rf "${RQ:?}"; mkdir -p "$RQ"
"${MSG[@]}" new Depot -o "$RQ/depot" --architecture vertical-slice --package-source "$PKGS" >/dev/null
"${MSG[@]}" enum add ProductState --values "Draft, OnSale, Retired" --path "$RQ/depot" >/dev/null
"${MSG[@]}" valueobject add Money --props "Currency:string, Amount:decimal" --path "$RQ/depot" >/dev/null
"${MSG[@]}" add entity Product --props "Name:string, State:ProductState, Stock:int, Price:Money" --path "$RQ/depot" >/dev/null
"${MSG[@]}" messaging on --broker kafka --path "$RQ/depot" >/dev/null; "${MSG[@]}" events on Product --path "$RQ/depot" >/dev/null
for s in Orders:clean-ddd Shop:vertical-slice; do
  d="$RQ/$(echo "${s%%:*}" | tr 'A-Z' 'a-z')"
  "${MSG[@]}" new "${s%%:*}" -o "$d" --architecture "${s##*:}" --package-source "$PKGS" >/dev/null
  "${MSG[@]}" add entity Note --props "Text:string" --path "$d" >/dev/null
  "${MSG[@]}" messaging on --broker kafka --path "$d" >/dev/null
  "${MSG[@]}" replica add "$RQ/depot" Product --fields "Name, State" --path "$d" >/dev/null
  "${MSG[@]}" type add Line --props "ProductId:Product, Quantity:int" --path "$d" >/dev/null
  "${MSG[@]}" add entity Sale --props "Number:string, Lines:Line[], MainId:Product, GiftId:Product?" --path "$d" >/dev/null
  "${MSG[@]}" replica fields "$RQ/depot" Product --fields "Name, State, Stock" --path "$d" >/dev/null
  "${MSG[@]}" rule set Line.ProductId --requires "Stock >= 1" --path "$d" >/dev/null
  "${MSG[@]}" rule set Sale.MainId --requires "State = OnSale|Draft and Stock >= 5" --requires-message 'Ese producto no se "vende".' --path "$d" >/dev/null
  "${MSG[@]}" rule set Sale.GiftId --requires "State != Retired" --path "$d" >/dev/null
done
RQ_TYPO="$("${MSG[@]}" rule set Sale.MainId --requires "State = Onsale" --dry-run --path "$RQ/orders")"
RQ_NOT="$("${MSG[@]}" rule set Sale.MainId --requires "Price >= 3" --path "$RQ/orders" 2>&1 || true)"
RQ_I="$RQ/orders/src/Orders.Infrastructure/Persistence/Sales/SaleIntegrity.g.cs"
[[ "$RQ_TYPO" == *"nunca vale Onsale: puede ser Draft, OnSale, Retired"* && "$RQ_NOT" == *"la copia de Product no tiene Price"* ]] \
  && grep -qF 'e.Id == mainIdValue && (e.State == "OnSale" || e.State == "Draft") && e.Stock >= 5' "$RQ_I" && grep -qF 'return "Ese producto no se \"vende\".";' "$RQ_I" \
  && grep -qF 'command.MainId == entity.MainId ? null : command.MainId' "$RQ/orders/src/Orders.Application/Sales/SaleCommands.g.cs" \
  && grep -qF 'request.GiftId == entity.GiftId ? null : request.GiftId' "$RQ/shop/src/Shop.Api/Features/Sales/SaleEndpoints.g.cs" \
  && grep -qF 'State = "OnSale", Stock = 5,' "$RQ/orders/tests/Orders.Api.Tests/ApiFactory.g.cs" && grep -q 'ReferenceThatDoesNotMeetTheRuleIsRejected' "$RQ/shop/tests/Shop.Api.Tests/Features/SaleEndpointsTests.g.cs" \
  && ! grep -q '"requires"' "$RQ/depot/stratum.json" \
  && pass "rules over another service's copy: on create, and on update only what changes; a value that never comes is said" \
  || { echo "$RQ_TYPO"; echo "$RQ_NOT"; fail "rules over a copy (1.3)"; }
RQ_RENAME="$("${MSG[@]}" entity update Product --props "Name:string, Phase:ProductState, Stock:int, Price:Money" --rename State=Phase --path "$RQ/depot" 2>&1)"
"${MSG[@]}" rule list --path "$RQ/orders" | grep -qF 'Product con Phase = OnSale|Draft and Stock >= 5' \
  && pass "rules over a copy: they follow a renamed field" || { echo "$RQ_RENAME"; fail "rules over a copy: rename (1.3)"; }
# A rule in the publisher: it reaches who listens; a copy left behind is a note, not a problem.
RQ_FOLLOW="$("${MSG[@]}" rule set Money.Currency --pattern '^[A-Z]{3}$' --example EUR --path "$RQ/depot")"
python3 - "$RQ/orders/stratum.json" <<'PY'
import sys
text = open(sys.argv[1], encoding="utf-8").read()
open(sys.argv[1], "w", encoding="utf-8").write(text.replace('"example": "EUR"', '"example": "USD"'))
PY
RQ_MAP="$("${MSG[@]}" events map --path "$RQ")"; "${MSG[@]}" subscribe --sync --path "$RQ/orders" >/dev/null; RQ_MAP2="$("${MSG[@]}" events map --path "$RQ")"
[[ "$RQ_FOLLOW" == *"También en Orders"*"siguen las reglas nuevas"* && "$RQ_MAP" == *"Orders: copia del contrato anticuada (lo que llega es igual)"* && "$RQ_MAP" != *"⚠"* && "$RQ_MAP2" != *"anticuada"* ]] \
  && pass "event map: a rule of a field isn't a change of the event, and it reaches who listens" \
  || { echo "$RQ_FOLLOW"; echo "$RQ_MAP"; fail "event map with rules (1.3)"; }
# In the design of a change: the copy there is changes what it keeps, and the rule, without writing commands by hand.
"${MSG[@]}" change new "Precio" --services orders --path "$RQ" >/dev/null
python3 - "$(ls -d "$RQ/docs/cambios/"CAM-01-*)/diseno.md" <<'PY'
import sys
text = open(sys.argv[1], encoding="utf-8").read()
step = '\n### orders\n\n```bash\nstratum replica fields depot Product --fields "Name, Stock, Phase"\nstratum rule set Sale.GiftId --requires "Stock >= 2"\n```\n\n## Decisiones'
open(sys.argv[1], "w", encoding="utf-8").write(text.replace("\n## Decisiones", step, 1))
PY
RQ_PLAN="$("${MSG[@]}" change plan CAM-01 --path "$RQ")"; "${MSG[@]}" change plan CAM-01 --apply --path "$RQ" >/dev/null; RQ_AGAIN="$("${MSG[@]}" change plan CAM-01 --path "$RQ")"
[[ "$RQ_PLAN" == *"2 cambio(s) por aplicar"* && "$RQ_AGAIN" == *"ya tiene todo lo que pide"* ]] \
  && pass "design: change what a copy keeps, and a rule over it" || { echo "$RQ_PLAN"; echo "$RQ_AGAIN"; fail "design: copies (1.3)"; }
# The backups: only with a server and PostgreSQL; their containers, the server's script and the morning's look.
"${MSG[@]}" aspire --name Shop --path "$RQ" >/dev/null; "${MSG[@]}" gateway on --path "$RQ" >/dev/null
BK_NO="$("${MSG[@]}" deploy backups on --path "$RQ" 2>&1 || true)"
"${MSG[@]}" deploy add docker --public-url https://1-2-3-4.sslip.io --path "$RQ" >/dev/null
printf '{ "gitHub": { "repository": "acme/shop", "layout": "system" } }\n' > "$RQ/stratum.workspace.json"; "${MSG[@]}" deploy github on --path "$RQ" >/dev/null
BK_KEY="$("${MSG[@]}" deploy backups on --copy-to 'fuera:a$(x)' --path "$RQ" 2>&1 || true)"
BK_ON="$("${MSG[@]}" deploy backups on --keep 30 --copy-to fuera:copias/shop --path "$RQ" 2>&1)"
BK_H="$RQ/Shop.AppHost/StratumServices.g.cs"
[[ "$BK_NO" == *"primero stratum deploy add docker --public-url"* && "$BK_KEY" == *"no es un destino"* && "$BK_ON" == *"30 días y también en fuera:copias/shop"*"rclone config"*"restore"* ]] \
  && grep -q '<StratumBackups>30</StratumBackups>' "$RQ/Shop.AppHost/Shop.AppHost.csproj" && grep -q 'AddContainer("backups"' "$BK_H" && grep -q 'AddContainer("backups-copy"' "$BK_H" \
  && grep -q 'backup status' "$RQ/.github/workflows/backups.yml" && grep -q '^backups now' "$RQ/.github/deploy/server.sh" \
  && "${MSG[@]}" aspire --path "$RQ" >/dev/null && grep -q 'AddContainer("backups"' "$BK_H" \
  && "${MSG[@]}" deploy backups off --path "$RQ" >/dev/null && ! grep -q 'StratumBackups\|"backups"' "$RQ/Shop.AppHost/Shop.AppHost.csproj" "$BK_H" && [[ ! -e "$RQ/.github/workflows/backups.yml" && ! -e "$RQ/Shop.AppHost/Deploy/backups" ]] \
  && "${MSG[@]}" deploy backups on --copy-to fuera:copias/shop --path "$RQ" >/dev/null \
  && pass "backups on the server: on, kept by stratum aspire, off" || { echo "$BK_NO"; echo "$BK_KEY"; echo "$BK_ON"; fail "backups on the server (1.3)"; }
# And the backups themselves, with a PostgreSQL of this machine if there's one: made, tried, a disaster undone.
PGBIN="$(ls -d /usr/lib/postgresql/*/bin 2>/dev/null | tail -n 1)"
if [[ -n "$PGBIN" && $(id -u) == 0 ]] && id postgres >/dev/null 2>&1; then
  PGT="$(mktemp -d)"; mkdir -p "$PGT/data" "$PGT/backups" "$PGT/keycloak/h2"; echo usuarios > "$PGT/keycloak/h2/keycloakdb.mv.db"; chown -R postgres "$PGT"; chmod 755 "$PGT"
  su postgres -c "$PGBIN/initdb -D $PGT/data -A trust >/dev/null && $PGBIN/pg_ctl -D $PGT/data -o '-p 5599 -k $PGT -h \"\"' -l $PGT/log -w start >/dev/null"
  bk() { env PATH="$PGBIN:$PATH" PGHOST="$PGT" PGPORT=5599 PGUSER=postgres BACKUP_FOLDER="$PGT/backups" BACKUP_KEYCLOAK="$PGT/keycloak" bash "$RQ/Shop.AppHost/Deploy/backups/backup.g.sh" "$@"; }
  bksql() { PGHOST="$PGT" PGPORT=5599 "$PGBIN/psql" -X -q -A -t -U postgres "$@"; }
  bksql -c 'create database "orders-db"'; bksql -d orders-db -c 'create table "Sales"(id int, n text)' -c "insert into \"Sales\" select g, 'x' from generate_series(1, 500) g"
  BK_NOW="$(bk now)"; bksql -d orders-db -c 'delete from "Sales"'; BK_BACK="$(bk restore orders-db)"; BK_ROWS="$(bksql -d orders-db -c 'select count(*) from "Sales"')"
  BK_OLD="$(bksql -c "select count(*) from pg_database where datname like 'orders-db\_before\_restore\_%'")"; BK_STATUS="$(bk status)" && BK_CODE=0 || BK_CODE=1
  BK_LAST="$(readlink "$PGT/backups/latest")"; head -c 700 "$PGT/backups/$BK_LAST/orders-db.dump" > "$PGT/half" && cp "$PGT/half" "$PGT/backups/$BK_LAST/orders-db.dump"
  BK_BAD="$(bk check)" && BK_BADCODE=0 || BK_BADCODE=1; bk restore orders-db >/dev/null && BK_BADBACK=0 || BK_BADBACK=1
  [[ "$BK_NOW" == *"1 base(s) de datos y los usuarios de Keycloak"*"sirve."* && "$BK_ROWS" == 500 && "$BK_OLD" == 1 && $BK_CODE == 0 && $BK_BADCODE == 1 && "$BK_BAD" == *"no se puede restaurar"* && $BK_BADBACK == 1 \
     && "$(bksql -d orders-db -c 'select count(*) from "Sales"')" == 500 ]] \
    && pass "backups: made, tried by restoring them, a disaster undone, and a damaged one refused" || { echo "$BK_NOW"; echo "$BK_BACK ($BK_ROWS, $BK_OLD)"; echo "$BK_STATUS"; echo "$BK_BAD"; fail "backups with PostgreSQL (1.3)"; }
  su postgres -c "$PGBIN/pg_ctl -D $PGT/data -m fast stop >/dev/null"; rm -rf "${PGT:?}"
fi
# 1.0: the example of examples/shop, made with its script, so what its README tells is always true.
SHOP="$WORK/shop"; SHOPO="$WORK/shop-ejected"; rm -rf "${SHOP:?}" "${SHOPO:?}"
SHOP_OUT="$(STRATUM="${MSG[*]}" bash "$ROOT/examples/shop/create.sh" "$SHOP" 2>&1)" && SHOP_CODE=0 || SHOP_CODE=$?
[[ $SHOP_CODE == 0 && -d "$SHOP/Shop.AppHost" && -d "$SHOP/Shop.Gateway" ]] \
  && grep -q 'ExistsAsync(integrationEvent.Id' "$SHOP/shipping/src/Shipping.Application/Events/Orders/OrderConfirmedHandler.cs" \
  && "${MSG[@]}" eject --path "$SHOP" --output "$SHOPO" >/dev/null \
  && dotnet build "$SHOPO/shipping/src/Shipping.Application" -v q -nologo >"$WORK/shop.log" 2>&1 \
  && pass "example: examples/shop makes its system, and stratum check approves it" \
  || { echo "$SHOP_OUT"; tail -20 "$WORK/shop.log" 2>/dev/null; fail "examples/shop (1.0)"; }
"${MSG[@]}" feature on mcp --path "$WORK/clean" >/dev/null
grep -q 'app.MapMcp("/mcp")' "$CR/Catalog.Api/StratumWiring.g.cs" \
  && grep -q 'Name = "discontinue_product"' "$CR/Catalog.Api/Features/Products/ProductMcpTools.g.cs" \
  && grep -q 'Name = "create_review"' "$CR/Catalog.Api/Features/Reviews/ReviewMcpTools.g.cs" \
  && grep -q 'Include="ModelContextProtocol.AspNetCore"' "$CR/Catalog.Api/Catalog.Api.csproj" \
  && pass "feature mcp: /mcp with the entities' CRUD and operations as tools" || fail "feature mcp"
"${MSG[@]}" add entity Supplier --path "$WORK/full" --props "Name:string" >/dev/null
"${MSG[@]}" add entity Shipment --path "$WORK/full" --props "Code:string, SupplierId:Supplier, ProductId:Product?" >/dev/null
grep -q "MissingReferencesAsync" "$WORK/full/src/Orders.Api/Features/Shipments/ShipmentEndpoints.g.cs" \
  && grep -q "UsedByAsync" "$WORK/full/src/Orders.Api/Features/Suppliers/SupplierEndpoints.g.cs" \
  && grep -q "await CreateSupplierAsync(client)" "$WORK/full/tests/Orders.Api.Tests/Features/ShipmentEndpointsTests.g.cs" \
  && ! "${MSG[@]}" entity operation add Supplier Approve --path "$WORK/full" >/dev/null 2>&1 \
  && ! "${MSG[@]}" add entity Bad --path "$WORK/full" --props "X:Nope" >/dev/null 2>&1 \
  && pass "vertical slice: references with 400/409 checks and test data" || fail "vertical references"
"${MSG[@]}" enum add ShipmentState --values "pending, Sent, Delivered" --path "$WORK/full" >/dev/null
"${MSG[@]}" entity update Shipment --path "$WORK/full" --props "Code:string, SupplierId:Supplier, ProductId:Product?, State:ShipmentState, Previous:ShipmentState?" >/dev/null
"${MSG[@]}" enum add ProductLine --values "Basic, Premium" --path "$WORK/clean" >/dev/null
"${MSG[@]}" entity operation add Product Reclassify --params "Line:ProductLine" --path "$WORK/clean" >/dev/null
grep -q "public enum ShipmentState" "$WORK/full/src/Orders.Api/Features/Enums.g.cs" \
  && grep -q "HasConversion<string>()" "$WORK/full/src/Orders.Api/Features/Shipments/ShipmentConfiguration.g.cs" \
  && grep -q '<Using Include="Orders.Api.Features" />' "$WORK/full/tests/Orders.Api.Tests/Orders.Api.Tests.csproj" \
  && grep -q "public enum ProductLine" "$WORK/clean/src/Catalog.Domain/Enums.g.cs" \
  && grep -q "ProductLine line" "$WORK/clean/src/Catalog.Domain/Products/Product.Reclassify.cs" \
  && ! "${MSG[@]}" enum remove ShipmentState --path "$WORK/full" >/dev/null 2>&1 \
  && pass "enums: C# enum, stored as text, usable in properties and operations" || fail "enums"
# Lists: of basic types, of enums and of objects (item types, own table, replaced on update). The tests of "full"
# and "clean" (run at the end) create, read and update them against a real database.
"${MSG[@]}" type add ShipmentLine --props "Sku:string, Quantity:int, State:ShipmentState, Note:string?" --path "$WORK/full" >/dev/null
"${MSG[@]}" entity update Shipment --path "$WORK/full" --props "Code:string, SupplierId:Supplier, ProductId:Product?, State:ShipmentState, Previous:ShipmentState?, Tags:string[], States:ShipmentState[], Lines:ShipmentLine[]" >/dev/null
"${MSG[@]}" type add BundleLine --props "Sku:string, Price:decimal, Line:ProductLine" --path "$WORK/clean" >/dev/null
"${MSG[@]}" add entity Bundle --path "$WORK/clean" --props "Name:string, Codes:int[], Lines:BundleLine[]" >/dev/null
grep -q "public sealed class ShipmentLine" "$WORK/full/src/Orders.Api/Features/Types.g.cs" \
  && grep -q 'OwnsMany(e => e.Lines' "$WORK/full/src/Orders.Api/Features/Shipments/ShipmentConfiguration.g.cs" \
  && grep -q 'ToTable("shipment_lines")' "$WORK/full/src/Orders.Api/Features/Shipments/ShipmentConfiguration.g.cs" \
  && grep -q "PrimitiveCollection(e => e.States)" "$WORK/full/src/Orders.Api/Features/Shipments/ShipmentConfiguration.g.cs" \
  && grep -q "IReadOnlyList<ShipmentLineContract> Lines" "$WORK/full/src/Orders.Api/Features/Shipments/ShipmentContracts.g.cs" \
  && grep -q "public sealed class BundleLine" "$WORK/clean/src/Catalog.Domain/Types.g.cs" \
  && grep -q "Lines = \[.. lines\];" "$WORK/clean/src/Catalog.Domain/Bundles/Bundle.g.cs" \
  && ! "${MSG[@]}" type remove ShipmentLine --path "$WORK/full" >/dev/null 2>&1 \
  && ! "${MSG[@]}" add entity Bad --path "$WORK/full" --props "Tags:string[]?" >/dev/null 2>&1 \
  && pass "lists: string[], enum[] and item types (own table, replaced on update)" || fail "lists"
# Relations between entities (1–N, 1–1, what deleting does) and compositions (one item inside the entity, its columns in
# the same table). "full" and "clean" are built and tested at the end against a real database.
"${MSG[@]}" type add PostalAddress --props "Street:string, City:string, Zip:string?" --path "$WORK/full" >/dev/null
"${MSG[@]}" add entity Profile --path "$WORK/full" --props "Bio:string?" >/dev/null
"${MSG[@]}" relation add Profile Supplier --one-to-one --on-delete cascade --path "$WORK/full" >/dev/null
"${MSG[@]}" relation add Shipment.CarrierId Supplier --optional --on-delete set-null --path "$WORK/full" >/dev/null
"${MSG[@]}" relation compose Supplier.Address PostalAddress --path "$WORK/full" >/dev/null
"${MSG[@]}" relation compose Supplier.Billing PostalAddress --optional --path "$WORK/full" >/dev/null
"${MSG[@]}" type add Dimensions --props "Width:decimal, Height:decimal" --path "$WORK/clean" >/dev/null
"${MSG[@]}" add entity Manual --path "$WORK/clean" --props "Title:string" >/dev/null
"${MSG[@]}" relation add Manual Product --one-to-one --on-delete cascade --path "$WORK/clean" >/dev/null
"${MSG[@]}" relation compose Product.Size Dimensions --optional --path "$WORK/clean" >/dev/null
RF="$WORK/full/src/Orders.Api/Features"
grep -q 'WithOne().HasForeignKey<global::Orders.Api.Features.Profiles.Profile>(e => e.SupplierId).OnDelete(DeleteBehavior.Cascade)' "$RF/Profiles/ProfileConfiguration.g.cs" \
  && grep -q 'HasForeignKey(e => e.CarrierId).OnDelete(DeleteBehavior.SetNull)' "$RF/Shipments/ShipmentConfiguration.g.cs" \
  && grep -q 'OwnsOne(e => e.Address' "$RF/Suppliers/SupplierConfiguration.g.cs" \
  && grep -q 'Navigation(e => e.Address).IsRequired()' "$RF/Suppliers/SupplierConfiguration.g.cs" \
  && grep -q 'DuplicateReferencesAsync' "$RF/Profiles/ProfileEndpoints.g.cs" \
  && grep -q 'Guid? carrierId' "$RF/Shipments/ShipmentEndpoints.g.cs" \
  && grep -q 'DuplicateReferenceAsync' "$WORK/clean/src/Catalog.Infrastructure/Persistence/Manuals/ManualIntegrity.g.cs" \
  && grep -q 'OwnsOne(e => e.Size' "$WORK/clean/src/Catalog.Infrastructure/Persistence/Products/ProductConfiguration.g.cs" \
  && "${MSG[@]}" relation list --path "$WORK/full" | grep -q "Profile.SupplierId → Supplier   1–1" \
  && ! "${MSG[@]}" relation add Shipment.OtherId Supplier --on-delete set-null --path "$WORK/full" >/dev/null 2>&1 \
  && pass "relations: 1–1 (unique), on delete cascade / set null, ?supplierId= filter, compositions (OwnsOne)" || fail "relations"
# Value objects (stratum valueobject): partial records valid from their constructor, EF Core complex types (one, optional,
# a list as JSON), a single-value one as a column with a conversion (and in the API, its value); a file of the user's.
"${MSG[@]}" valueobject add Money --props "Currency:string, Value:decimal" --path "$WORK/full" >/dev/null
"${MSG[@]}" rule set Money.Currency --pattern '^[A-Z]{3}$' --example EUR --path "$WORK/full" >/dev/null
"${MSG[@]}" valueobject add EmailAddress --props "Value:string" --path "$WORK/full" >/dev/null
"${MSG[@]}" rule set EmailAddress.Value --format email --path "$WORK/full" >/dev/null
# A value object inside the items of a list (0.70): Receipt.Amount:Money as JSON in its column, Receipt.Mail as its value.
"${MSG[@]}" type add Receipt --props "Label:string, Amount:Money, Tip:Money?, Mail:EmailAddress" --path "$WORK/full" >/dev/null
"${MSG[@]}" add entity Wallet --path "$WORK/full" --props "Owner:string, Credit:Money, Discount:Money?, Prices:Money[], Contact:EmailAddress, Backup:EmailAddress?, Contacts:EmailAddress[], Receipts:Receipt[]" >/dev/null
VO_NEST="$("${MSG[@]}" valueobject add Nested --props "Inner:Money" --path "$WORK/full" 2>&1 || true)"
"${MSG[@]}" valueobject add Money --props "Currency:string, Amount:decimal" --path "$WORK/clean" >/dev/null
"${MSG[@]}" add entity Offer --path "$WORK/clean" --props "Title:string, Cost:Money, Extra:Money?" >/dev/null
"${MSG[@]}" entity operation add Offer Reprice --params "Cost:Money" --path "$WORK/clean" >/dev/null
VO_BAD="$("${MSG[@]}" valueobject add Bad --props "Value:string?" --path "$WORK/full" 2>&1 || true)"
VO_TYPE="$("${MSG[@]}" type update Money --props "A:int" --path "$WORK/full" 2>&1 || true)"
VO_LIST="$("${MSG[@]}" valueobject list --path "$WORK/full")"
WALLET="$RF/Wallets"
grep -q 'public sealed partial record Money' "$RF/Types.g.cs" && grep -q 'global::Stratum.Ddd.DomainException("Money.Currency has an invalid format.")' "$RF/Types.g.cs" \
  && grep -q 'public Money ToItem() => new(Currency, Value);' "$RF/Types.g.cs" && ! grep -q 'record EmailAddressContract' "$RF/Types.g.cs" \
  && grep -q 'partial record Money' "$RF/ValueObjects/Money.cs" \
  && grep -q 'ComplexProperty(e => e.Credit' "$WALLET/WalletConfiguration.g.cs" && grep -q 'ComplexCollection(e => e.Prices' "$WALLET/WalletConfiguration.g.cs" \
  && grep -q 'HasConversion(v => v!.Value, v => new EmailAddress(v))' "$WALLET/WalletConfiguration.g.cs" \
  && grep -q 'EmailAddress\] string Contact,' "$WALLET/WalletContracts.g.cs" && grep -q 'IReadOnlyList<string> Contacts' "$WALLET/WalletContracts.g.cs" \
  && grep -q 'public sealed partial record Money' "$WORK/clean/src/Catalog.Domain/Types.g.cs" && [[ -f "$WORK/clean/src/Catalog.Domain/ValueObjects/Money.cs" ]] \
  && grep -q 'ComplexProperty(e => e.Cost' "$WORK/clean/src/Catalog.Infrastructure/Persistence/Offers/OfferConfiguration.g.cs" \
  && grep -q 'items.Property(i => i.Amount).HasConversion(' "$WALLET/WalletConfiguration.g.cs" && grep -q 'Deserialize<Money>' "$WALLET/WalletConfiguration.g.cs" \
  && grep -q 'items.Property(i => i.Mail).HasConversion(v => v!.Value, v => new EmailAddress(v))' "$WALLET/WalletConfiguration.g.cs" \
  && grep -rq '\[property: Required\] MoneyContract Amount,' "$RF" && grep -rq 'Tip = Tip?.ToItem(),' "$RF" \
  && [[ "$VO_NEST" == *"un value object solo tiene campos de tipos básicos y enumerados"* ]] \
  && [[ "$VO_BAD" == *"un value object de un solo campo"* && "$VO_TYPE" == *"Money es un value object"* && "$VO_LIST" == *"Money: Currency:string, Value:decimal  ← Wallet.Credit, Wallet.Discount, Wallet.Prices"* ]] \
  && pass "value objects: partial records valid from their constructor, complex types (one, optional, JSON list), single-value as a column" \
  || { echo "$VO_BAD"; echo "$VO_TYPE"; echo "$VO_LIST"; echo "$VO_NEST"; fail "value objects"; }
# Validation rules (stratum rule): length, format, pattern and range, in the API (400), the domain, the column and the tests.
"${MSG[@]}" rule set Supplier.Name --min-length 2 --max-length 80 --path "$WORK/full" >/dev/null
"${MSG[@]}" rule set Product.Stock --min 0 --max 10000 --path "$WORK/full" >/dev/null
"${MSG[@]}" rule set PostalAddress.Zip --pattern '^[0-9]{5}$' --example 28001 --path "$WORK/full" >/dev/null
"${MSG[@]}" rule set Category.Title --max-length 60 --format email --path "$WORK/clean" >/dev/null
"${MSG[@]}" rule set Product.Price --min 0.01 --max 99999.99 --path "$WORK/clean" >/dev/null
grep -q '\[property: Required, MinLength(2), MaxLength(80)\] string Name' "$RF/Suppliers/SupplierContracts.g.cs" \
  && grep -q 'HasMaxLength(80)' "$RF/Suppliers/SupplierConfiguration.g.cs" \
  && grep -q 'Range(typeof(int), "0", "10000"' "$RF/Products/ProductContracts.g.cs" \
  && grep -q 'RegularExpression(@"^\[0-9\]{5}\$")' "$WORK/full/src/Orders.Api/Features/Types.g.cs" \
  && grep -q 'HasMaxLength(60)' "$WORK/clean/src/Catalog.Infrastructure/Persistence/Categories/CategoryConfiguration.g.cs" \
  && grep -q 'EmailAddressAttribute().IsValid' "$WORK/clean/src/Catalog.Domain/Categories/Category.g.cs" \
  && grep -q 'is < 0.01m or > 99999.99m' "$WORK/clean/src/Catalog.Domain/Products/Product.g.cs" \
  && "${MSG[@]}" rule list --path "$WORK/full" | grep -q "Supplier.Name   2–80 caracteres" \
  && ! "${MSG[@]}" rule set Supplier.Name --pattern '^[A-Z]+$' --path "$WORK/full" >/dev/null 2>&1 \
  && ! "${MSG[@]}" rule set Product.Stock --min-length 3 --path "$WORK/full" >/dev/null 2>&1 \
  && pass "validation rules: attributes (400), domain guards, column length, samples; bad rules rejected" || fail "validation rules"
# Lists: ?sort=field|-field and ?search=text (vertical: ListOptions; clean-ddd: the Lister of Infrastructure).
grep -q 'public static IReadOnlyList<string> SortFields { get; } = \["name", "createdAt", "updatedAt"\]' "$RF/Suppliers/SupplierListOptions.g.cs" \
  && grep -q 'rows.Where(e => e.Name.ToLower().Contains(term))' "$RF/Suppliers/SupplierListOptions.g.cs" \
  && grep -q 'SupplierListOptions.Problems(sort, search)' "$RF/Suppliers/SupplierEndpoints.g.cs" \
  && grep -q '"-price" => rows.OrderByDescending(e => e.Price)' "$WORK/clean/src/Catalog.Infrastructure/Persistence/Products/ProductLister.g.cs" \
  && grep -q 'IProductLister, global::Catalog.Infrastructure.Persistence.Products.ProductLister' "$WORK/clean/src/Catalog.Infrastructure/Persistence/RepositoryRegistration.g.cs" \
  && grep -q 'ListSearchesAndSorts' "$WORK/full/tests/Orders.Api.Tests/Features/SupplierEndpointsTests.g.cs" \
  && grep -q 'search=sample&sort=name' "$WORK/full/src/Orders.Api/Orders.Api.http" \
  && pass "lists: sort (-field descending) and search in text fields, 400 for an unknown field" || fail "lists: sort and search"
# Operations on lists (clean-ddd): one item or a list of items as parameters, with a head start for the rule.
"${MSG[@]}" entity operation add Bundle AddLine --params "Line:BundleLine" --path "$WORK/clean" >/dev/null
"${MSG[@]}" entity operation add Bundle ReplaceLines --params "Lines:BundleLine[]" --path "$WORK/clean" >/dev/null
grep -q "Lines.Add(line);" "$WORK/clean/src/Catalog.Domain/Bundles/Bundle.AddLine.cs" \
  && grep -q "Lines = \[.. lines\];" "$WORK/clean/src/Catalog.Domain/Bundles/Bundle.ReplaceLines.cs" \
  && grep -q "record BundleLineAdded(Guid BundleId, BundleLine Line)" "$WORK/clean/src/Catalog.Domain/Bundles/BundleOperations.g.cs" \
  && grep -q "\[property: Required\] BundleLineContract Line" "$WORK/clean/src/Catalog.Api/Features/Bundles/BundleOperationEndpoints.g.cs" \
  && pass "operations on lists: AddLine(Line:BundleLine) → BundleLineAdded, with the rule started" || fail "operations on lists"
# Best practices of dotnet/skills (dotnet-webapi, test-anti-patterns) and instructions for coding agents.
grep -q '.WithSummary("Create a Shipment")' "$WORK/full/src/Orders.Api/Features/Shipments/ShipmentEndpoints.g.cs" \
  && grep -q "<GenerateDocumentationFile>true</GenerateDocumentationFile>" "$WORK/full/src/Orders.Api/Orders.Api.csproj" \
  && grep -q "JsonNumberHandling.Strict" "$WORK/full/src/Orders.Api/Program.cs" \
  && grep -q "public sealed record ShipmentLineContract(" "$WORK/full/src/Orders.Api/Features/Types.g.cs" \
  && grep -q "IReadOnlyList<BundleLineContract> Lines" "$WORK/clean/src/Catalog.Api/Features/Bundles/BundleContracts.g.cs" \
  && grep -q "# @name createShipment" "$WORK/full/src/Orders.Api/Orders.Api.http" \
  && grep -q "UpdateReplacesTheData" "$WORK/full/tests/Orders.Api.Tests/Features/ShipmentEndpointsTests.g.cs" \
  && grep -q "Never edit them" "$WORK/clean/AGENTS.md" && grep -q "@AGENTS.md" "$WORK/clean/CLAUDE.md" \
  && pass "best practices: OpenAPI metadata, strict JSON, item contracts, .http, focused tests, AGENTS.md" || fail "best practices"
# An entity from Stratum < 0.10 (no "layout" in stratum.json) is read-only until converted.
python3 - "$WORK/full/stratum.json" <<'PY'
import json, sys
p = sys.argv[1]; d = json.load(open(p))
for e in d["entities"]:
    if e["name"] == "Category": e.pop("layout", None)
json.dump(d, open(p, "w"), indent=2)
PY
if "${MSG[@]}" entity update Category --path "$WORK/full" --props "Title:string" >/dev/null 2>&1; then fail "legacy entity edited without converting"; fi
"${MSG[@]}" entity convert Category --path "$WORK/full" --dry-run | grep -q "(archivo tuyo)" \
  && "${MSG[@]}" entity convert Category --path "$WORK/full" >/dev/null \
  && "${MSG[@]}" entity update Category --path "$WORK/full" --props "Title:string, Position:int?, Color:string?" >/dev/null \
  && pass "legacy entity: blocked, converted (shows user files), then editable" || fail "entity convert"

echo "▶ stratum import openapi"
cat > "$WORK/library.yaml" <<'YAML'
openapi: 3.0.3
info:
  title: Library API
  version: 1.0.0
paths:
  /authors:
    get:
      responses:
        '200':
          description: All
          content:
            application/json:
              schema:
                type: array
                items:
                  $ref: '#/components/schemas/Author'
    post:
      requestBody:
        content:
          application/json:
            schema:
              $ref: '#/components/schemas/Author'
      responses:
        '201':
          description: Created
  /authors/{id}:
    get:
      responses:
        '200':
          description: One
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/Author'
  /books:
    post:
      requestBody:
        content:
          application/json:
            schema:
              $ref: '#/components/schemas/Book'
      responses:
        '201':
          description: Created
  /books/{id}/lend:
    post:
      requestBody:
        content:
          application/json:
            schema:
              type: object
              required: [member]
              properties:
                member:
                  type: string
      responses:
        '204':
          description: Lent
  /stats:
    get:
      responses:
        '200':
          description: Stats
components:
  schemas:
    Author:
      type: object
      required: [full_name]
      properties:
        id:
          type: string
          format: uuid
        full_name:
          type: string
        born:
          type: string
          format: date
    Book:
      type: object
      required: [title, author_id]
      properties:
        title:
          type: string
        author_id:
          type: string
          format: uuid
        pages:
          type: integer
        tags:
          type: array
          items:
            type: string
YAML
OUT=$("${MSG[@]}" import openapi "$WORK/library.yaml" -a clean-ddd -o "$WORK/imported" --package-source "$PKGS")
grep -q "Author (/api/v1/authors): FullName:string, Born:date?" <<<"$OUT" \
  && grep -q "Book (/api/v1/books): Title:string, AuthorId:Author, Pages:int?" <<<"$OUT" \
  && grep -q "operación Lend(Member:string) → BookLent" <<<"$OUT" \
  && grep -q "Pages:int?, Tags:string\[\]" <<<"$OUT" && grep -q "GET /stats" <<<"$OUT" \
  && [[ -f "$WORK/imported/src/LibraryAPI.Domain/Books/Book.Lend.cs" ]] \
  && pass "import openapi: entities, references, operations and a report of the rest" || { echo "$OUT"; fail "import openapi"; }
# Lifecycle of an aggregate (clean-ddd): the state, its transitions per operation and their checks (built and tested below).
IMP="$WORK/imported"; IBD="$IMP/src/LibraryAPI.Domain/Books"
"${MSG[@]}" enum add BookState --values "OnShelf, Lent, Lost" --path "$IMP" >/dev/null
"${MSG[@]}" entity update Book --props "Title:string, AuthorId:Author, Pages:int?, Tags:string[], State:BookState" --path "$IMP" >/dev/null
"${MSG[@]}" entity operation add Book Return --path "$IMP" >/dev/null
LC_BAD=$("${MSG[@]}" entity lifecycle Book --state State --transition "Lend: OnShelf -> Gone" --path "$IMP" 2>&1 || true)
LC_OUT=$("${MSG[@]}" entity lifecycle Book --state State --transition "Lend: OnShelf -> Lent" --transition "Return: Lent -> OnShelf" --path "$IMP")
"${MSG[@]}" spec --path "$IMP" >/dev/null
grep -q "OnShelf (inicial): Lend → Lent" <<<"$LC_OUT" && grep -q "Lost: final" <<<"$LC_OUT" \
  && grep -q "'Gone' no es un valor de BookState" <<<"$LC_BAD" \
  && grep -q "public bool CanLend => State is BookState.OnShelf;" "$IBD/BookOperations.g.cs" \
  && grep -qF 'throw new DomainException($"Return needs State Lent (it is {State}).");' "$IBD/BookOperations.g.cs" \
  && grep -q "entity.PerformLend(command.Member);" "$IMP/src/LibraryAPI.Application/Books/BookOperations.g.cs" \
  && grep -q "if (state != BookState.OnShelf)" "$IBD/Book.g.cs" \
  && grep -q "OnShelf --> Lent: Lend" "$IMP/docs/especificacion.g.md" \
  && "${MSG[@]}" verify --path "$IMP" >/dev/null \
  && pass "entity lifecycle: states and transitions with their checks, the diagram and the specification" || { echo "$LC_OUT"; echo "$LC_BAD"; fail "entity lifecycle"; }

echo "▶ stratum upgrade: services from before 0.22 (Msg.*, msg.json)"
OLD="$WORK/oldnames"
"${MSG[@]}" new Shipping -o "$OLD" --package-source "$PKGS" >/dev/null
"${MSG[@]}" add entity Parcel --path "$OLD" --props "Code:string" >/dev/null
"${MSG[@]}" messaging on --broker inMemory --path "$OLD" >/dev/null
"${MSG[@]}" events on Parcel --path "$OLD" >/dev/null
python3 - "$OLD" <<'PY'
import os, re, sys
root = sys.argv[1]
for d, dirs, files in os.walk(root):
    dirs[:] = [x for x in dirs if x not in ("bin", "obj")]
    for n in files:
        p = os.path.join(d, n)
        try: s = open(p, encoding="utf-8").read()
        except UnicodeDecodeError: continue
        t = re.sub(r"\bStratum(?:Kit)?\.(?=(ServiceDefaults|Ddd|Messaging)\b)", "Msg.", s)
        t = re.sub(r"\b(Add|Use|Map)Stratum(?=[A-Z])", r"\1Msg", t)
        t = t.replace("StratumWiring", "MsgWiring").replace('"stratumVersion"', '"msgVersion"').replace('pattern="StratumKit.*"', 'pattern="Msg.*"')
        if t != s: open(p, "w", encoding="utf-8").write(t)
os.rename(os.path.join(root, "stratum.json"), os.path.join(root, "msg.json"))
w = os.path.join(root, "src", "Shipping.Api")
os.rename(os.path.join(w, "StratumWiring.g.cs"), os.path.join(w, "MsgWiring.g.cs"))
PY
BLOCKED=$("${MSG[@]}" add entity Box --path "$OLD" --props "Size:int" 2>&1 || true)
PLAN=$("${MSG[@]}" upgrade --path "$OLD" --dry-run)
grep -q "stratum upgrade" <<<"$BLOCKED" && grep -q "msg.json → stratum.json" <<<"$PLAN" \
  && "${MSG[@]}" upgrade --path "$OLD" >/dev/null \
  && [[ -f "$OLD/stratum.json" && ! -f "$OLD/msg.json" && -f "$OLD/src/Shipping.Api/StratumWiring.g.cs" && ! -f "$OLD/src/Shipping.Api/MsgWiring.g.cs" ]] \
  && grep -q "AddStratumWiring()" "$OLD/src/Shipping.Api/Program.cs" \
  && ! grep -rqE "\bMsg\.(ServiceDefaults|Ddd|Messaging)|AddMsg|UseMsg" "$OLD" --include=*.cs --include=*.csproj --include=*.props \
  && grep -q 'Include="StratumKit.ServiceDefaults"' "$OLD/Directory.Packages.props" \
  && pass "upgrade migrates Msg.* / msg.json / MsgWiring to Stratum (user code included)" || fail "legacy names migration"
# Services from before 0.36.1 reference Stratum.* packages; on nuget.org they are StratumKit.*: any change renames them.
KIT="$WORK/kit"
"${MSG[@]}" new Kit -o "$KIT" --package-source "$PKGS" >/dev/null
find "$KIT" -name '*.csproj' -o -name 'Directory.Packages.props' -o -name 'nuget.config' | xargs sed -i 's/Include="StratumKit\./Include="Stratum./; s/pattern="StratumKit\.\*"/pattern="Stratum.*"/'
"${MSG[@]}" add entity Box --path "$KIT" --props "Size:int" >/dev/null
! grep -rq 'Include="Stratum\.' "$KIT" --include=*.csproj --include=*.props \
  && grep -q 'Include="StratumKit.ServiceDefaults"' "$KIT/Directory.Packages.props" && grep -q 'pattern="StratumKit.\*"' "$KIT/nuget.config" \
  && pass "packages renamed Stratum.* → StratumKit.* on the next change" || fail "StratumKit rename"

echo "▶ Features on/off in an existing service (stratum feature)"
FS="$WORK/features"
"${MSG[@]}" new Shop -o "$FS" --package-source "$PKGS" >/dev/null
"${MSG[@]}" add entity Product --path "$FS" --props "Name:string" >/dev/null
"${MSG[@]}" feature off docker openApi --path "$FS" >/dev/null
[[ ! -f "$FS/Dockerfile" ]] && ! grep -q "Scalar.AspNetCore" "$FS/src/Shop.Api/Shop.Api.csproj" "$FS/Directory.Packages.props" "$FS/src/Shop.Api/StratumWiring.g.cs" \
  && grep -q "AddStratumWiring()" "$FS/src/Shop.Api/Program.cs" \
  && pass "feature off removes its files, packages and wiring (Program.cs untouched)" || fail "feature off"
"${MSG[@]}" feature on docker openApi --path "$FS" >/dev/null
[[ -f "$FS/Dockerfile" ]] && grep -q 'Include="Scalar.AspNetCore"' "$FS/src/Shop.Api/Shop.Api.csproj" && grep -q "MapScalarApiReference" "$FS/src/Shop.Api/StratumWiring.g.cs" \
  && pass "feature on brings them back" || fail "feature on"
sed -i 's/builder.AddFeatures();/builder.AddFeatures(); \/\/ tweak/' "$FS/src/Shop.Api/StratumWiring.g.cs"
"${MSG[@]}" feature on auth --path "$FS" --dry-run | grep -q "Has editado a mano" \
  && pass "a hand-edited .g.cs is detected before overwriting it" || fail "hand-edit detection"
"${MSG[@]}" feature on auth --path "$FS" >/dev/null   # restores the generated wiring (and keeps auth for the build below)
LP="$WORK/legacy-program"; cp -r "$FS" "$LP"
cat > "$LP/src/Shop.Api/Program.cs" <<'CS'
using Shop.Api;
using Shop.Api.Endpoints;
using Shop.Api.Features;
using Stratum.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddStratumServiceDefaults();
builder.Services.AddValidatedOptions<ServiceOptions>(ServiceOptions.SectionName);
builder.Services.AddValidation();
builder.AddFeatures();
var app = builder.Build();
app.UseStratumServiceDefaults();
app.MapStratumDefaultEndpoints();
var v1 = app.MapGroup("/api/v1");
v1.MapPingEndpoints();
v1.MapFeatures();
await app.RunAsync().ConfigureAwait(false);
CS
if "${MSG[@]}" feature off docker --path "$LP" >/dev/null 2>&1; then fail "features changed with a Program.cs from before 0.12"; fi
"${MSG[@]}" feature convert --path "$LP" >/dev/null && grep -q "AddStratumWiring()" "$LP/src/Shop.Api/Program.cs" \
  && "${MSG[@]}" feature off docker --path "$LP" >/dev/null \
  && pass "Program.cs from before 0.12: blocked, converted, then editable" || fail "feature convert"

echo "▶ Cache (stratum cache)"
"${MSG[@]}" feature on mcp --path "$WORK/full" >/dev/null   # the MCP tools call the cached endpoints too (built online)
"${MSG[@]}" cache on --path "$WORK/full" >/dev/null
"${MSG[@]}" cache on --path "$WORK/clean" >/dev/null
grep -q '"cache": true' "$WORK/full/stratum.json" \
  && grep -q 'Include="StratumKit.ServiceDefaults.Caching"' "$WORK/full/src/Orders.Api/Orders.Api.csproj" \
  && grep -q "StratumKit.ServiceDefaults.Caching\" Version=\"$VERSION\"" "$WORK/full/Directory.Packages.props" \
  && grep -q 'AddStratumCaching("orders")' "$WORK/full/src/Orders.Api/StratumWiring.g.cs" \
  && grep -q 'WithEntities<global::Orders.Api.Data.OrdersDbContext>(addInterceptors: true, typeof(global::Orders.Api.Features.Products.Product), typeof(global::Orders.Api.Features.Categories.Category), ' "$WORK/full/src/Orders.Api/StratumWiring.g.cs" \
  && grep -q 'cache.GetOrCreateAsync<Product, ProductResponse?>' "$WORK/full/src/Orders.Api/Features/Products/ProductEndpoints.g.cs" \
  && grep -q 'cache.InvalidateDeletedAsync<Product>(db, CancellationToken.None)' "$WORK/full/src/Orders.Api/Features/Products/ProductEndpoints.g.cs" \
  && grep -q 'CachedReadsFollowTheChanges' "$WORK/full/tests/Orders.Api.Tests/Features/ProductEndpointsTests.g.cs" \
  && grep -q 'await Get(id, db, cache, cancellationToken)' "$WORK/full/src/Orders.Api/Features/Products/ProductMcpTools.g.cs" \
  && grep -q 'await List(handler, cache, page' "$WORK/clean/src/Catalog.Api/Features/Products/ProductMcpTools.g.cs" \
  && grep -q 'WithEntities<global::Catalog.Infrastructure.Persistence.CatalogDbContext>(addInterceptors: false, typeof(global::Catalog.Domain.Products.Product)' "$WORK/clean/src/Catalog.Api/StratumWiring.g.cs" \
  && grep -q 'cache.GetOrCreateAsync<Product, PagedResponse<ProductResponse>>' "$WORK/clean/src/Catalog.Api/Features/Products/ProductEndpoints.g.cs" \
  && pass "cache on: package, wiring (entities, interceptors), cached GET and lists, invalidation after ExecuteDelete, test" || fail "cache on"
"${MSG[@]}" cache off --entity Category --path "$WORK/full" >/dev/null
CACHE_STATUS="$("${MSG[@]}" cache --path "$WORK/full")"
grep -q '"cache": false' "$WORK/full/stratum.json" && ! grep -q 'Categories.Category)' "$WORK/full/src/Orders.Api/StratumWiring.g.cs" \
  && ! grep -q 'EntityCache cache, HttpContext' "$WORK/full/src/Orders.Api/Features/Categories/CategoryEndpoints.g.cs" \
  && grep -q 'InvalidateDeletedAsync<Category>' "$WORK/full/src/Orders.Api/Features/Categories/CategoryEndpoints.g.cs" \
  && [[ "$CACHE_STATUS" == *"[x] Product"* && "$CACHE_STATUS" == *"[ ] Category"* ]] \
  && pass "cache off --entity: that entity reads from the database (its deletes still forget what points to it)" || fail "cache off --entity: $CACHE_STATUS"
"${MSG[@]}" cache on --entity Category --path "$WORK/full" >/dev/null
grep -q 'Categories.Category)' "$WORK/full/src/Orders.Api/StratumWiring.g.cs" && grep -q 'Products.Product)' "$WORK/full/src/Orders.Api/StratumWiring.g.cs" \
  && pass "cache on --entity adds it back (the others stay)" || fail "cache on --entity"
CF="$WORK/cache-off"; cp -r "$WORK/features" "$CF"
"${MSG[@]}" cache on --path "$CF" >/dev/null && "${MSG[@]}" cache off --path "$CF" >/dev/null
! grep -q 'cache' "$CF/stratum.json" && ! grep -rq 'StratumKit.ServiceDefaults.Caching\|EntityCache\|AddStratumCaching' "$CF/src" "$CF/Directory.Packages.props" \
  && pass "cache off takes everything out (stratum.json as before)" || fail "cache off"
rm -rf "$CF"   # a second Shop under $WORK would confuse the events map below
if grep -rln --include=*.cs --include=*.csproj --exclude-dir=bin --exclude-dir=obj "@stratum:\|{{[A-Za-z-]*}}" "$WORK/full/src" "$WORK/clean/src" "$WORK/full/tests" >/dev/null; then fail "unrendered markers with cache"; fi

echo "▶ Messaging (stratum messaging / stratum events)"
# Messaging follows usage: publishing turns it on (no order to remember).
OUT="$("${MSG[@]}" events on Product --path "$FS")"
[[ "$OUT" == *"Mensajería activada en Shop con kafka"* ]] && pass "events on without messaging turns messaging on" || fail "events on: $OUT"
"${MSG[@]}" messaging on --broker kafka --path "$FS" >/dev/null
grep -q "UseKafka(builder.Configuration)" "$FS/src/Shop.Api/StratumWiring.g.cs" \
  && grep -q "UseEntityFramework<ShopDbContext>" "$FS/src/Shop.Api/StratumWiring.g.cs" \
  && grep -q 'Include="StratumKit.Messaging.Kafka"' "$FS/src/Shop.Api/Shop.Api.csproj" \
  && grep -q '"kafka": "localhost:9092"' "$FS/src/Shop.Api/appsettings.Development.json" \
  && grep -q "MessagingModel.ConfigureOutbox" "$FS/src/Shop.Api/Data/MessagingConfiguration.g.cs" \
  && pass "messaging on: Kafka, outbox/inbox tables, packages and connection string" || fail "messaging on"
grep -q "MessagingModel.ConfigureReceived" "$FS/src/Shop.Api/Data/MessagingConfiguration.g.cs" \
  && grep -q "app.MapStratumMessagingDiagnostics()" "$FS/src/Shop.Api/StratumWiring.g.cs" \
  && pass "event traces: msg_received journal and GET /_stratum/messaging (Development)" || fail "event traces wiring"
grep -q 'IntegrationEvent("shop.product-created")' "$FS/src/Shop.Api/IntegrationEvents/ProductIntegrationEvents.g.cs" \
  && grep -q "PublishAsync(new ProductCreated" "$FS/src/Shop.Api/Features/Products/ProductEndpoints.g.cs" \
  && pass "vertical slice: Product events published from the endpoints (outbox)" || fail "events on (vertical)"
"${MSG[@]}" messaging on --broker kafka --path "$WORK/clean" >/dev/null
"${MSG[@]}" events on Product Bundle --path "$WORK/clean" >/dev/null
grep -q "ProductIntegrationEventsMapper : IIntegrationEventMapper" "$WORK/clean/src/Catalog.Infrastructure/Persistence/Products/ProductIntegrationEventsMapper.g.cs" \
  && grep -q 'IntegrationEvent("catalog.product-created")' "$WORK/clean/src/Catalog.Application/IntegrationEvents/ProductIntegrationEvents.g.cs" \
  && pass "clean + DDD: domain events mapped to integration events" || fail "events on (clean)"
python3 -m json.tool "$FS/src/Shop.Api/appsettings.Development.json" >/dev/null || fail "invalid appsettings.Development.json with Kafka"
# Each one listens to the other: contracts copied, handlers created, names that collide on purpose (ProductCreated).
"${MSG[@]}" subscribe "$FS" Product --path "$WORK/clean" >/dev/null
"${MSG[@]}" subscribe "$WORK/clean" Product.Created --path "$FS" >/dev/null
"${MSG[@]}" subscribe "$WORK/clean" Bundle.Updated --path "$FS" >/dev/null
# A published operation: its own integration event (ProductReclassified) besides ProductUpdated.
"${MSG[@]}" entity operation publish Product Reclassify --path "$WORK/clean" >/dev/null
"${MSG[@]}" subscribe "$WORK/clean" Product.Reclassified --path "$FS" >/dev/null
grep -q 'IntegrationEvent("catalog.product-reclassified")' "$WORK/clean/src/Catalog.Application/IntegrationEvents/ProductIntegrationEvents.g.cs" \
  && grep -q "(ProductReclassified operation, Product entity) => \[new Integration.ProductUpdated(" "$WORK/clean/src/Catalog.Infrastructure/Persistence/Products/ProductIntegrationEventsMapper.g.cs" \
  && grep -q "new Integration.ProductReclassified(entity.Id" "$WORK/clean/src/Catalog.Infrastructure/Persistence/Products/ProductIntegrationEventsMapper.g.cs" \
  && grep -q "string Line) : IntegrationEvent" "$FS/src/Shop.Api/IntegrationEvents/Catalog/ProductReclassified.g.cs" \
  && "${MSG[@]}" events map --path "$WORK" | grep -q "catalog.product-reclassified .*→ Shop" \
  && pass "published operation: ProductReclassified with its own topic, subscribable" || fail "published operation"
grep -q "IReadOnlyList<BundleUpdated.BundleLine> Lines" "$FS/src/Shop.Api/IntegrationEvents/Catalog/BundleUpdated.g.cs" \
  && grep -q "public sealed record BundleLine(string Sku, decimal Price, string Line);" "$FS/src/Shop.Api/IntegrationEvents/Catalog/BundleUpdated.g.cs" \
  && grep -q "new Integration.BundleUpdated.BundleLine(i.Sku, i.Price, i.Line.ToString())" "$WORK/clean/src/Catalog.Infrastructure/Persistence/Bundles/BundleIntegrationEventsMapper.g.cs" \
  && pass "events with lists: the item records travel inside the contract" || fail "events with lists"
grep -q 'IntegrationEvent("shop.product-deleted")' "$WORK/clean/src/Catalog.Application/IntegrationEvents/Shop/ProductDeleted.g.cs" \
  && grep -q "IIntegrationEventHandler<ProductCreated>" "$WORK/clean/src/Catalog.Application/Events/Shop/ProductCreatedHandler.cs" \
  && grep -q 'IntegrationEvent("catalog.product-created")' "$FS/src/Shop.Api/IntegrationEvents/Catalog/ProductCreated.g.cs" \
  && grep -q "IIntegrationEventHandler<ProductCreated>" "$FS/src/Shop.Api/Events/Catalog/ProductCreatedHandler.cs" \
  && pass "subscribe: contract copied and handler created (both architectures)" || fail "subscribe"
"${MSG[@]}" events map --path "$WORK" | grep -q "shop.product-created .*→ Catalog" \
  && pass "events map shows who publishes and who listens" || { "${MSG[@]}" events map --path "$WORK"; fail "events map"; }
# A change that breaks what another service listens to: the plan says so first, with the consumer's file that uses it.
BREAK="$("${MSG[@]}" entity update Product --path "$FS" --props "Title:string" --dry-run)"
[[ "$BREAK" == *"ESTE CAMBIO ROMPE EVENTOS QUE ESCUCHAN CATALOG"* && "$BREAK" == *"ProductCreated deja de llevar Name"* ]] \
  && pass "a change that breaks a consumer's event is flagged in the plan" || { echo "$BREAK"; fail "breaking change not flagged"; }
"${MSG[@]}" entity update Product --path "$FS" --props "Name:string, Sku:string?" --no-consumers >/dev/null   # without its consumers: --sync later
CHECK="$("${MSG[@]}" events check --path "$WORK")" && CODE=0 || CODE=$?
[[ "$CHECK" == *"ProductCreated lleva también Sku: Catalog lo ignora"* ]] \
  && pass "events check: a consumer left behind (compatible: data it doesn't take yet)" || { echo "$CHECK"; fail "events check (compatible)"; }
"${MSG[@]}" entity update Product --path "$FS" --props "Title:string, Sku:string?" --no-consumers >/dev/null
CHECK="$("${MSG[@]}" events check --path "$WORK")" && CODE=0 || CODE=$?
[[ "$CODE" == 1 && "$CHECK" == *"ProductCreated ya no lleva Name, que Catalog usa"* ]] \
  && pass "events check: what breaks, exit code 1 (for CI)" || { echo "$CHECK"; fail "events check (breaking)"; }
# Compatibility over time (0.82), against the deployed release in git (a tag here): the events still in the broker, the
# services of that release while the deploy rolls, and its code on the migrated database (a rollback).
REL="$WORK/release"; mkdir -p "$REL"
"${MSG[@]}" new Catalog -o "$REL/catalog" >/dev/null && "${MSG[@]}" add entity Product --props "Name:string, Price:decimal" --db postgres --path "$REL/catalog" >/dev/null \
  && "${MSG[@]}" messaging on --broker kafka --path "$REL/catalog" >/dev/null && "${MSG[@]}" events on Product --path "$REL/catalog" >/dev/null \
  && "${MSG[@]}" new Orders -o "$REL/orders" >/dev/null && "${MSG[@]}" add entity Order --props "Number:string" --db postgres --path "$REL/orders" >/dev/null \
  && "${MSG[@]}" messaging on --broker kafka --path "$REL/orders" >/dev/null && "${MSG[@]}" subscribe "$REL/catalog" Product.Created --path "$REL/orders" >/dev/null \
  && git -C "$REL" init -q && git -C "$REL" add -A && git -C "$REL" -c user.name=smoke -c user.email=smoke@example.com commit -q -m v1 && git -C "$REL" tag v1 \
  || fail "release check: set up"
"${MSG[@]}" entity update Product --props "Name:string, Sku:string" --path "$REL/catalog" >/dev/null   # Orders follows: Sku required, Price gone
mkdir -p "$REL/orders/src/Orders.Api/Migrations"
cat > "$REL/orders/src/Orders.Api/Migrations/20260201000000_RenameNumber.cs" <<'CS'
public partial class RenameNumber : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.RenameColumn(
            name: "Number",
            table: "orders",
            newName: "Code");

        migrationBuilder.AddColumn<string>(
            name: "Notes",
            table: "orders",
            type: "text",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
CS
REL_EVENTS="$("${MSG[@]}" events check --against v1 --path "$REL")" && REL_CODE=0 || REL_CODE=$?
REL_MIG="$("${MSG[@]}" migration check --against v1 --path "$REL")" && REL_MCODE=0 || REL_MCODE=$?
REL_NONE="$("${MSG[@]}" migration check --against v1 --path "$REL/catalog")" && REL_NCODE=0 || REL_NCODE=$?
[[ "$REL_CODE" == 1 && "$REL_EVENTS" == *"Los ProductCreated que publicó la versión de v1 (aún en el broker) no llevan Sku, que Orders espera siempre"* \
   && "$REL_EVENTS" == *"Orders de la versión de v1 (mientras se despliega, o si vuelves atrás) espera Price en ProductCreated"* \
   && "$REL_MCODE" == 1 && "$REL_MIG" == *"renombra orders.Number a Code"* && "$REL_MIG" != *"Notes"* \
   && "$REL_NCODE" == 0 && "$REL_NONE" == *"Ninguna migración nueva desde v1"* ]] \
  && pass "against the deployed release: old events in the broker, the old consumers, and a rollback onto the migrated database" \
  || { echo "$REL_EVENTS"; echo "$REL_MIG"; echo "$REL_NONE"; fail "release compatibility (--against)"; }
# Git hooks (0.83): after a merge that leaves the generated code not matching its models (git merges line by line,
# without a conflict), post-merge regenerates it; pre-push stops a push the CI would reject. The hooks call "stratum":
# here a shim to this build.
HK="$WORK/hooks"; mkdir -p "$HK" "$WORK/bin"
printf '#!/bin/sh\nexec %s "$@"\n' "${MSG[*]}" > "$WORK/bin/stratum"; chmod +x "$WORK/bin/stratum"
"${MSG[@]}" new Orders -o "$HK/orders" >/dev/null && "${MSG[@]}" add entity Order --props "Number:string" --db postgres --path "$HK/orders" >/dev/null \
  && git -C "$HK" init -q -b main && git -C "$HK" add -A && git -C "$HK" -c user.name=smoke -c user.email=smoke@example.com commit -q -m base \
  || fail "hooks: set up"
HK_INSTALL="$("${MSG[@]}" github hooks --path "$HK")"
git -C "$HK" -c user.name=smoke -c user.email=smoke@example.com commit -q -m hooks
git -C "$HK" checkout -q -b by-hand
python3 - "$HK/orders/stratum.json" <<'PY'
import json, sys
d = json.load(open(sys.argv[1])); d['entities'][0]['properties'].append({"name": "Notes", "type": "string", "nullable": True})
json.dump(d, open(sys.argv[1], 'w'), indent=2)
PY
git -C "$HK" -c user.name=smoke -c user.email=smoke@example.com commit -q -am "model changed without regenerating"
git -C "$HK" checkout -q main
HK_PUSH="$(git init -q --bare "$WORK/hooks-remote.git" && git -C "$HK" remote add origin "$WORK/hooks-remote.git" \
  && git -C "$HK" checkout -q by-hand && PATH="$WORK/bin:$PATH" git -C "$HK" push origin by-hand 2>&1)" && HK_PCODE=0 || HK_PCODE=$?
git -C "$HK" checkout -q main
HK_MERGE="$(PATH="$WORK/bin:$PATH" git -C "$HK" -c user.name=smoke -c user.email=smoke@example.com merge by-hand 2>&1)"
HK_AFTER="$("${MSG[@]}" verify --path "$HK")" && HK_VCODE=0 || HK_VCODE=$?
[[ "$HK_INSTALL" == *"git usa .githooks (core.hooksPath)"* && "$(git -C "$HK" config core.hooksPath)" == ".githooks" \
   && "$(git -C "$HK" ls-files -s .githooks/post-merge)" == 100755* \
   && "$HK_PCODE" != 0 && "$HK_PUSH" == *"paro el push"* \
   && "$HK_MERGE" == *"archivo(s) regenerados"* && "$HK_VCODE" == 0 ]] \
  && pass "git hooks: a merge regenerates what doesn't match its models; a push the CI would reject stops" \
  || { echo "$HK_INSTALL"; echo "$HK_PUSH"; echo "$HK_MERGE"; echo "$HK_AFTER"; fail "git hooks"; }
"${MSG[@]}" entity update Product --path "$FS" --props "Name:string, Sku:string?" --no-consumers >/dev/null
"${MSG[@]}" events map --path "$WORK" | grep -q "ha cambiado los datos de ProductCreated" \
  && "${MSG[@]}" subscribe --sync --path "$WORK/clean" | grep -q "IntegrationEvents/Shop/ProductCreated.g.cs" \
  && grep -q "string? Sku" "$WORK/clean/src/Catalog.Application/IntegrationEvents/Shop/ProductCreated.g.cs" \
  && pass "a changed contract is detected and --sync copies it again" || fail "subscribe --sync"
"${MSG[@]}" events off Product --path "$FS" >/dev/null
"${MSG[@]}" subscribe --sync --prune --path "$WORK/clean" >/dev/null
[[ ! -d "$WORK/clean/src/Catalog.Application/IntegrationEvents/Shop" ]] && ! grep -q '"service": "Shop"' "$WORK/clean/stratum.json" \
  && pass "--prune drops subscriptions to events no longer published" || fail "subscribe --prune"
"${MSG[@]}" events on Product --path "$FS" >/dev/null
# Replicas: a local copy of another service's entity, kept up to date with its Created/Updated/Deleted events.
"${MSG[@]}" replica add "$FS" Product --fields "Name" --path "$WORK/clean" >/dev/null
"${MSG[@]}" replica add "$WORK/clean" Product --path "$FS" >/dev/null
CR="$WORK/clean/src/Catalog.Infrastructure/Persistence/Replicas/Shop/ProductReplicaStore.g.cs"
grep -q 'IIntegrationEventHandler<ProductDeleted>' "$CR" && grep -q 'builder.ToTable("replica_products")' "$CR" \
  && grep -q 'public interface IProductReplicas' "$WORK/clean/src/Catalog.Application/Replicas/Shop/ProductReplica.g.cs" \
  && grep -q 'IProductReplicas, global::Catalog.Infrastructure.Persistence.Replicas.Shop.ProductReplicaStore' "$WORK/clean/src/Catalog.Infrastructure/Persistence/RepositoryRegistration.g.cs" \
  && grep -q 'replica.LastEventAt > occurredAt' "$FS/src/Shop.Api/Replicas/Catalog/ProductReplicaHandler.g.cs" \
  && grep -q 'DbSet<global::Shop.Api.Replicas.Catalog.ProductReplica> ProductReplicas' "$FS/src/Shop.Api/Data/ShopDbContext.g.cs" \
  && [[ ! -f "$FS/src/Shop.Api/Events/Catalog/ProductUpdatedHandler.cs" ]] && [[ -f "$FS/src/Shop.Api/Events/Catalog/ProductCreatedHandler.cs" ]] \
  && "${MSG[@]}" replica list --path "$FS" | grep -q "Catalog.Product" \
  && ! "${MSG[@]}" replica add "$FS" Product --fields "Nope" --path "$WORK/full" >/dev/null 2>&1 \
  && "${MSG[@]}" unsubscribe Catalog Product.Created --path "$FS" >/dev/null && grep -q '"handler": false' "$FS/stratum.json" \
  && "${MSG[@]}" subscribe "$WORK/clean" Product.Created --path "$FS" >/dev/null \
  && pass "replicas: table, handler of Created/Updated/Deleted, reader in clean-ddd; your handlers stay apart" || fail "replicas"
grep -q 'protected override string Route => "products";' "$FS/src/Shop.Api/Replicas/Catalog/ProductReplicaLoader.g.cs" \
  && grep -q 'services.AddHostedService(sp => sp.GetRequiredService<global::Shop.Api.Replicas.Catalog.ProductReplicaLoader>());' "$FS/src/Shop.Api/Replicas/ReplicaLoading.g.cs" \
  && grep -q 'builder.Services.AddReplicaLoading();' "$FS/src/Shop.Api/StratumWiring.g.cs" && grep -q 'app.MapReplicaLoading()' "$FS/src/Shop.Api/StratumWiring.g.cs" \
  && grep -q 'class ProductReplicaLoader' "$WORK/clean/src/Catalog.Infrastructure/Persistence/Replicas/Shop/ProductReplicaLoader.g.cs" \
  && grep -q 'global::Catalog.Infrastructure.Persistence.Replicas.Shop.ProductReplicaLoader' "$WORK/clean/src/Catalog.Infrastructure/Persistence/Replicas/ReplicaLoading.g.cs" \
  && pass "replicas: initial load from the publisher's API (hosted service + Development endpoint)" || fail "replica initial load"
# Contract changes: the publisher is warned about the services that listen (field retyped, event no longer published).
"${MSG[@]}" entity update Product --props "Title:string, Price:string, Stock:int, Size:Dimensions?" --path "$WORK/clean" --dry-run --no-consumers > "$WORK/contract.txt" 2>&1
"${MSG[@]}" entity update Product --props "Title:string, Price:string, Stock:int, Size:Dimensions?" --path "$WORK/clean" --dry-run > "$WORK/contract-follow.txt" 2>&1
grep -q "También en Shop (escucha estos eventos):" "$WORK/contract-follow.txt" && grep -q "Shop escucha estos eventos: se actualiza también al aplicar" "$WORK/contract-follow.txt" \
  && grep -q "réplica de Product: Price cambia de tipo" "$WORK/contract-follow.txt" \
  && pass "contract changes: the services that listen are updated with it (shown in the plan)" || { cat "$WORK/contract-follow.txt"; fail "contract changes followed"; }
"${MSG[@]}" events off Product --path "$WORK/clean" --dry-run > "$WORK/contract-off.txt" 2>&1
grep -q "Cambio que rompe el contrato con Shop" "$WORK/contract.txt" \
  && grep -q "ProductCreated.Price cambia de decimal a string y Shop lo usa (lo copia su réplica)" "$WORK/contract.txt" \
  && grep -q "deja de publicar ProductUpdated y Shop lo escucha" "$WORK/contract-off.txt" && grep -q "subscribe --sync --prune en Shop" "$WORK/contract-off.txt" \
  && "${MSG[@]}" entity update Product --props "Title:string, Price:decimal, Stock:int, Size:Dimensions?, Color:string?" --path "$WORK/clean" --dry-run --no-consumers | grep -q "Cambio compatible para Shop" \
  && pass "contract changes: the publisher is warned about what breaks in the services that listen" || fail "contract changes"
# References to replicas (0.80): an id of another service's entity, checked against the replica (400 / 422), in the
# entity and inside its items; the tests' factory puts one row in each replica (TestReplicas).
"${MSG[@]}" events on Manual --path "$WORK/clean" >/dev/null
"${MSG[@]}" replica add "$WORK/clean" Manual --fields "Title" --path "$FS" >/dev/null
"${MSG[@]}" type add Pick --props "ManualId:Manual, Note:string?" --path "$FS" >/dev/null
"${MSG[@]}" add entity Basket --props "Label:string, ManualId:Manual?, Picks:Pick[]" --path "$FS" >/dev/null
"${MSG[@]}" add entity Coupon --props "Code:string" --path "$FS" >/dev/null
"${MSG[@]}" events on Coupon --path "$FS" >/dev/null
"${MSG[@]}" replica add "$FS" Coupon --fields "Code" --path "$WORK/clean" >/dev/null
"${MSG[@]}" type add VoucherUse --props "CouponId:Coupon, Times:int" --path "$WORK/clean" >/dev/null
"${MSG[@]}" add entity Voucher --props "Name:string, CouponId:Coupon, Uses:VoucherUse[]" --path "$WORK/clean" >/dev/null
RR_LIST="$("${MSG[@]}" add entity Bad --props "ManualIds:Manual[]" --path "$FS" 2>&1 || true)"
RR_REMOVE="$("${MSG[@]}" replica remove Catalog.Manual --path "$FS" 2>&1 || true)"
FSE="$FS/src/Shop.Api/Features/Baskets/BasketEndpoints.g.cs"
CVI="$WORK/clean/src/Catalog.Infrastructure/Persistence/Vouchers/VoucherIntegrity.g.cs"
python3 -c "
import json, sys
d = json.load(open(sys.argv[1]))
basket = next(e for e in d['entities'] if e['name'] == 'Basket')
pick = next(t for t in d['types'] if t['name'] == 'Pick')
ok = any(p['name'] == 'ManualId' and p.get('replicaOf') == 'Manual' and 'references' not in p for p in basket['properties']) \
     and any(p['name'] == 'ManualId' and p.get('replicaOf') == 'Manual' for p in pick['properties'])
sys.exit(0 if ok else 1)" "$FS/stratum.json" \
  && grep -q 'request.ManualId is { } manualIdValue && !await db.ManualReplicas.AnyAsync(e => e.Id == manualIdValue, cancellationToken)' "$FSE" \
  && grep -q '(request.Picks?.Select(item => (Guid?)item.ManualId) ?? \[\]).OfType<Guid>().Distinct().ToList()' "$FSE" \
  && grep -q 'en la réplica de Catalog' "$FSE" && ! grep -q 'HasOne<.*Manual' "$FS/src/Shop.Api/Features/Baskets/Basket.g.cs" \
  && grep -q 'public static readonly Guid Manual = new(' "$FS/tests/Shop.Api.Tests/ApiFactory.g.cs" \
  && grep -q 'db.ManualReplicas.Add(new global::Shop.Api.Replicas.Catalog.ManualReplica { Id = TestReplicas.Manual' "$FS/tests/Shop.Api.Tests/ApiFactory.g.cs" \
  && grep -q 'ManualId: TestReplicas.Manual' "$FS/tests/Shop.Api.Tests/Features/BasketEndpointsTests.g.cs" \
  && grep -q 'MissingReferenceAsync(Guid couponId, IReadOnlyCollection<Guid> usesCouponId, CancellationToken cancellationToken)' "$CVI" \
  && grep -q 'db.CouponReplicas.Where(e => usesCouponIdIds.Contains(e.Id))' "$CVI" \
  && grep -q 'MissingReferenceAsync(command.CouponId, command.Uses.Select(item => (Guid?)item.CouponId)' "$WORK/clean/src/Catalog.Application/Vouchers/VoucherCommands.g.cs" \
  && grep -q 'IVoucherIntegrity, global::Catalog.Infrastructure.Persistence.Vouchers.VoucherIntegrity' "$WORK/clean/src/Catalog.Infrastructure/Persistence/RepositoryRegistration.g.cs" \
  && [[ "$RR_LIST" == *"una lista de ids de una réplica"* && "$RR_REMOVE" == *"apunta a la réplica de Manual"* ]] \
  && "${MSG[@]}" replica list --path "$FS" | grep -q "Catalog.Manual" \
  && pass "references to replicas: checked against the replica (entity and items), no foreign key, test rows in TestReplicas" \
  || { echo "$RR_LIST"; echo "$RR_REMOVE"; fail "references to replicas"; }
# Adjustable test data (0.81): the generated tests pass every request through AdjustSample (yours, optional) and call
# ApiFactory.SeedTestData (yours, optional) before they start; the replica rows carry sample values. Compiled and run
# with the full services below (features and clean).
cat > "$FS/tests/Shop.Api.Tests/Features/BasketEndpointsTests.Rules.cs" <<'CS'
using Shop.Api.Features.Baskets;

namespace Shop.Api.Tests.Features;

public sealed partial class BasketEndpointsTests
{
    // A rule like "no two baskets with the same label": every request gets its own.
    static partial void AdjustSample(ref BasketRequest request, int sequence, bool changed) =>
        request = request with { Label = $"basket {sequence}" };
}
CS
cat > "$FS/tests/Shop.Api.Tests/ApiFactory.Seed.cs" <<'CS'
using Shop.Api.Data;

namespace Shop.Api.Tests;

public sealed partial class ApiFactory
{
    // A replica row as the rules need it.
    partial void SeedTestData(ShopDbContext db) => db.ManualReplicas.Find(TestReplicas.Manual)!.Title = "Manual de pruebas";
}
CS
cat > "$WORK/clean/tests/Catalog.Api.Tests/Features/VoucherEndpointsTests.Rules.cs" <<'CS'
using Catalog.Api.Features.Vouchers;

namespace Catalog.Api.Tests.Features;

public sealed partial class VoucherEndpointsTests
{
    static partial void AdjustSample(ref VoucherRequest request, int sequence, bool changed) =>
        request = request with { Name = changed ? $"changed {sequence}" : $"voucher {sequence}" };
}
CS
FST="$FS/tests/Shop.Api.Tests"
grep -q 'static partial void AdjustSample(ref BasketRequest request, int sequence, bool changed);' "$FST/Features/BasketEndpointsTests.g.cs" \
  && grep -q 'AdjustSample(ref request, Interlocked.Increment(ref samples), changed: true);' "$FST/Features/BasketEndpointsTests.g.cs" \
  && grep -q 'private static Task<BasketRequest> DefaultSampleRequestAsync(HttpClient client)' "$FST/Features/BasketEndpointsTests.g.cs" \
  && grep -q 'partial void SeedTestData(ShopDbContext db);' "$FST/ApiFactory.g.cs" \
  && grep -q 'ManualReplica { Id = TestReplicas.Manual, Title = "' "$FST/ApiFactory.g.cs" \
  && grep -q 'static partial void AdjustSample(ref VoucherRequest request' "$WORK/clean/tests/Catalog.Api.Tests/Features/VoucherEndpointsTests.g.cs" \
  && pass "adjustable test data: AdjustSample on every request, SeedTestData, replica rows with sample values" \
  || fail "adjustable test data"
# An operation's event: a past-tense name keeps it (Expired → ProductExpired, not ProductExpireded), and unsubscribing it
# removes the subscription even when the consumer has a replica of that entity (a replica only reads Created/Updated/Deleted).
UNS="$WORK/unsubscribe"; mkdir -p "$UNS"; cp -r "$WORK/clean" "$UNS/clean"; cp -r "$FS" "$UNS/features"
"${MSG[@]}" entity operation add Product Expired --publish --path "$UNS/clean" >/dev/null
"${MSG[@]}" subscribe "$UNS/clean" Product.Expired --path "$UNS/features" >/dev/null
UNS_IN="$(grep -c '"event": "Expired"' "$UNS/features/stratum.json" || true)"
"${MSG[@]}" unsubscribe Catalog Product.Expired --path "$UNS/features" >/dev/null
grep -q '"event": "ProductExpired"' "$UNS/clean/stratum.json" && ! grep -q 'Expireded' "$UNS/clean/stratum.json" \
  && [[ "$UNS_IN" == 1 ]] && ! grep -q '"event": "Expired"' "$UNS/features/stratum.json" \
  && grep -q '"event": "Created"' "$UNS/features/stratum.json" \
  && pass "operation events: a past-tense name keeps it; unsubscribe removes it even with a replica of the entity" \
  || fail "operation event names / unsubscribe"

echo "▶ Guided migrations (stratum migration review)"
MIG="$WORK/migration"; cp -r "$WORK/clean" "$MIG"
mkdir -p "$MIG/src/Catalog.Infrastructure/Migrations"
MF="$MIG/src/Catalog.Infrastructure/Migrations/20990101000000_RenameTitle.cs"
# What "dotnet ef migrations add" scaffolds for a renamed property: drop + add (the data would be lost).
cat > "$MF" <<'CS'
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Catalog.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RenameTitle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "tags");

            migrationBuilder.DropColumn(
                name: "Name",
                table: "products");

            migrationBuilder.AddColumn<string>(
                name: "Title",
                table: "products",
                type: "character varying(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Title",
                table: "products");

            migrationBuilder.AddColumn<string>(
                name: "Name",
                table: "products",
                type: "character varying(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");
        }
    }
}
CS
OUT=$("${MSG[@]}" migration review --path "$MIG" --dry-run)
grep -q "RenameColumn" <<<"$OUT" && grep -q "BORRA DATOS: Borra la tabla tags" <<<"$OUT" && ! grep -q "RenameColumn" "$MF" \
  && pass "review --dry-run reports the rename fix and the dropped table without writing" || { echo "$OUT"; fail "migration review --dry-run"; }
"${MSG[@]}" migration review --path "$MIG" >/dev/null
grep -q 'migrationBuilder.RenameColumn' "$MF" && ! grep -q 'name: "Title",' <<<"$(sed -n '/void Up/,/void Down/p' "$MF" | grep -A1 AddColumn)" \
  && ! grep -q pendingRenames "$MIG/stratum.json" \
  && pass "review turns drop + add into RenameColumn and clears pendingRenames" || { cat "$MF"; fail "migration review"; }

# Undo without a database (stratum migration undo --offline): the files out, the snapshot back to the previous model.
MD="$MIG/src/Catalog.Infrastructure/Migrations"
for m in 20980101000000_Initial; do
  printf '// %s\n' "$m" > "$MD/$m.cs"
  printf 'partial class Initial\n{\n    protected override void BuildTargetModel(ModelBuilder modelBuilder)\n    {\n        modelBuilder.Entity("Old", b => { b.Property<string>("Text").HasDefaultValueSql("'"'"'}'"'"'"); });\n    }\n}\n' > "$MD/$m.Designer.cs"
done
printf 'partial class RenameTitle\n{\n    protected override void BuildTargetModel(ModelBuilder modelBuilder)\n    {\n        modelBuilder.Entity("New");\n    }\n}\n' > "$MD/20990101000000_RenameTitle.Designer.cs"
printf 'partial class CatalogDbContextModelSnapshot : ModelSnapshot\n{\n    protected override void BuildModel(ModelBuilder modelBuilder)\n    {\n        modelBuilder.Entity("New");\n    }\n}\n' > "$MD/CatalogDbContextModelSnapshot.cs"
UNDO="$("${MSG[@]}" migration undo --offline --path "$MIG" 2>&1)"
[[ ! -f "$MF" && ! -f "$MD/20990101000000_RenameTitle.Designer.cs" && -f "$MD/20980101000000_Initial.cs" ]] \
  && grep -q 'Entity("Old"' "$MD/CatalogDbContextModelSnapshot.cs" && ! grep -q 'Entity("New"' "$MD/CatalogDbContextModelSnapshot.cs" \
  && grep -q 'void BuildModel' "$MD/CatalogDbContextModelSnapshot.cs" && [[ "$UNDO" == *"deshecha"* ]] \
  && "${MSG[@]}" migration undo --offline --path "$MIG" >/dev/null && [[ ! -f "$MD/CatalogDbContextModelSnapshot.cs" && ! -f "$MD/20980101000000_Initial.cs" ]] \
  && pass "migration undo --offline: files out, the snapshot back to the previous model (deleted with the first one)" || { echo "$UNDO"; fail "migration undo"; }

echo "▶ N–M relations"
"${MSG[@]}" relation add Supplier Product --many --on-delete cascade --path "$WORK/full" >/dev/null
"${MSG[@]}" relation add Product Category --many --path "$WORK/clean" >/dev/null
grep -q '"name": "ProductIds"' "$WORK/full/stratum.json" \
  && grep -q 'e.ProductIds.Contains(productId.Value)' "$RF/Suppliers/SupplierEndpoints.g.cs" \
  && grep -q 'var foundProductIds = await db.Products.Where(e => request.ProductIds.Contains(e.Id))' "$RF/Suppliers/SupplierEndpoints.g.cs" \
  && grep -q 'row.ProductIds.Remove(id);' "$RF/Products/ProductEndpoints.g.cs" \
  && grep -q 'UnknownIdInAManyToManyListIsRejected' "$WORK/full/tests/Orders.Api.Tests/Features/SupplierEndpointsTests.g.cs" \
  && "${MSG[@]}" relation list --path "$WORK/full" | grep -q "Supplier.ProductIds → Product\[\]   N–M, al borrar Product: se quita de la lista" \
  && grep -q 'e.CategoryIds.Contains(id)' "$WORK/clean/src/Catalog.Infrastructure/Persistence/Categories/CategoryIntegrity.g.cs" \
  && grep -q 'e.CategoryIds.Contains(query.CategoryId.Value)' "$WORK/clean/src/Catalog.Infrastructure/Persistence/Products/ProductLister.g.cs" \
  && ! "${MSG[@]}" relation add Product Category --many --optional --path "$WORK/clean" >/dev/null 2>&1 \
  && pass "N–M relations: list of ids checked to exist, ?productId= filter, restrict (409) or leave the list on delete" || fail "N–M relations"

echo "▶ Change history (stratum entity audit)"
# Shipment (vertical, with lists and enums) and Book (clean-ddd): built and tested below.
AU_OUT=$("${MSG[@]}" entity audit Shipment --path "$WORK/full")
"${MSG[@]}" entity audit Book --path "$WORK/imported" >/dev/null
FD="$WORK/full/src/Orders.Api"; ID="$WORK/imported/src"
grep -q "GET /api/v1/shipments/{id}/history" <<<"$AU_OUT" && grep -q '"audit": true' "$WORK/full/stratum.json" \
  && grep -qF 'Audited = new(StringComparer.Ordinal) { "Shipment" }' "$FD/Data/Audit.g.cs" && grep -q 'builder.ToTable("audit_entries")' "$FD/Data/Audit.g.cs" \
  && grep -q "optionsBuilder.AddInterceptors(AuditInterceptor.Instance);" "$FD/Data/RowVersions.g.cs" \
  && grep -q "builder.Services.AddHttpContextAccessor();" "$FD/StratumWiring.g.cs" \
  && grep -q 'group.MapGet("/{id:guid}/history", History).WithName("GetShipmentHistory")' "$FD/Features/Shipments/ShipmentEndpoints.g.cs" \
  && grep -q 'db.Add(AuditEntry.Deleted("Shipment", id));' "$FD/Features/Shipments/ShipmentEndpoints.g.cs" \
  && ! grep -q "History" "$FD/Features/Products/ProductEndpoints.g.cs" \
  && grep -q "public interface IAuditTrail" "$ID/LibraryAPI.Application/Auditing/AuditTrail.g.cs" \
  && grep -q "AddScoped<global::LibraryAPI.Application.Auditing.IAuditTrail, AuditTrail>" "$ID/LibraryAPI.Infrastructure/InfrastructureExtensions.g.cs" \
  && grep -q 'trail.ReadAsync("Book", id, cancellationToken)' "$ID/LibraryAPI.Api/Features/Books/BookEndpoints.g.cs" \
  && "${MSG[@]}" verify --path "$WORK/full" >/dev/null && "${MSG[@]}" verify --path "$WORK/imported" >/dev/null \
  && pass "entity audit: history of each change (who, when, each field before and after), GET .../{id}/history, vertical and clean-ddd" \
  || { echo "$AU_OUT"; fail "entity audit"; }

echo "▶ Team templates (.stratum)"
TEAM="$WORK/team"; mkdir -p "$TEAM/services"
"${MSG[@]}" templates eject service/src/__Service__.Api/Program.cs --path "$TEAM" >/dev/null
sed -i '1i // {{Company}} conventions' "$TEAM/.stratum/templates/service/src/__Service__.Api/Program.cs"
printf '{ "tokens": { "Company": "Acme" } }\n' > "$TEAM/.stratum/config.json"
printf '* @{{Company}}/backend\n' > "$TEAM/.stratum/templates/service/CODEOWNERS"
: > "$TEAM/.stratum/templates/service/Dockerfile"
"${MSG[@]}" new Orders -o "$TEAM/services/orders" --package-source "$PKGS" >/dev/null
"${MSG[@]}" add entity Product --path "$TEAM/services/orders" --props "Name:string" >/dev/null
head -1 "$TEAM/services/orders/src/Orders.Api/Program.cs" | grep -q "Acme conventions" \
  && [[ "$(cat "$TEAM/services/orders/CODEOWNERS")" == "* @Acme/backend" ]] \
  && [[ ! -f "$TEAM/services/orders/Dockerfile" ]] \
  && pass "team templates: replace, add, remove and tokens (found walking up)" || fail "team templates"
echo '// @stratum:if bogus' >> "$TEAM/.stratum/templates/service/CODEOWNERS"
{ "${MSG[@]}" new Broken -o "$TEAM/services/broken" 2>&1 || true; } | grep -q ".stratum/templates/service/CODEOWNERS, línea 2" \
  && pass "a broken team template is reported with file and line" || fail "broken template error"

echo "▶ stratum aspire"
SYS="$WORK/system"; mkdir -p "$SYS"
"${MSG[@]}" new Orders  -o "$SYS/orders"  --package-source "$PKGS" >/dev/null
"${MSG[@]}" add entity Order --path "$SYS/orders" --props "Number:string, Total:decimal" >/dev/null
"${MSG[@]}" new Billing -o "$SYS/billing" --architecture clean-ddd --package-source "$PKGS" >/dev/null
"${MSG[@]}" add entity Invoice --path "$SYS/billing" --db sqlserver --props "Number:string" >/dev/null
"${MSG[@]}" messaging on --broker kafka --path "$SYS/orders" >/dev/null
"${MSG[@]}" events on Order --path "$SYS/orders" >/dev/null
"${MSG[@]}" aspire --path "$SYS" --name Shop >/dev/null
for f in Shop.AppHost/Shop.AppHost.csproj Shop.AppHost/AppHost.cs Shop.AppHost/StratumServices.g.cs Shop.slnx .aspire/settings.json; do
  [[ -f "$SYS/$f" ]] || fail "missing $f"
done
grep -q 'AddKafka("kafka")' "$SYS/Shop.AppHost/StratumServices.g.cs" && grep -q 'WithKafkaUI' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && grep -q 'Aspire.Hosting.Kafka' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && pass "AppHost: Kafka + Kafka UI for the services with messaging" || fail "AppHost Kafka"
grep -q 'AddProject<Projects.Orders_Api>("orders")' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && grep -q 'connectionName: "Database"' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && grep -q 'AddPostgres' "$SYS/Shop.AppHost/StratumServices.g.cs" && grep -q 'AddSqlServer' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && pass "AppHost with both services, their databases and health checks" || fail "AppHost content"
[[ -z "$("${MSG[@]}" aspire --path "$SYS" --name Shop | grep '^  [+~]')" ]] && pass "stratum aspire is idempotent" || fail "stratum aspire rewrote files"
"${MSG[@]}" cache on --path "$SYS/orders" >/dev/null
"${MSG[@]}" aspire --path "$SYS" --name Shop >/dev/null
grep -q 'var systemCache = builder.AddRedis("cache");' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && [[ "$(grep -c 'WithReference(systemCache)' "$SYS/Shop.AppHost/StratumServices.g.cs")" == 1 ]] \
  && grep -q 'Include="Aspire.Hosting.Redis" Version=' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && pass "AppHost: a Redis for the services with cache (only they get ConnectionStrings:cache)" || fail "AppHost cache"
"${MSG[@]}" cache store valkey --path "$SYS" >/dev/null
grep -q 'builder.AddValkey("cache")' "$SYS/Shop.AppHost/StratumServices.g.cs" && grep -q '<StratumCache>valkey</StratumCache>' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && grep -q 'Include="Aspire.Hosting.Valkey"' "$SYS/Shop.AppHost/Shop.AppHost.csproj" && ! grep -q 'Aspire.Hosting.Redis' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && [[ -z "$("${MSG[@]}" aspire --path "$SYS" --name Shop | grep '^  [+~]')" ]] \
  && ! "${MSG[@]}" cache store memcached --path "$SYS" >/dev/null 2>&1 \
  && pass "stratum cache store valkey: another server, its package instead of Redis's, kept by stratum aspire" || fail "cache store"
"${MSG[@]}" new Payments -o "$WORK/elsewhere/payments" --package-source "$PKGS" >/dev/null
"${MSG[@]}" workspace add "$WORK/elsewhere/payments" --path "$SYS" >/dev/null
"${MSG[@]}" aspire --path "$SYS" --name Shop >/dev/null
grep -q '"../elsewhere/payments"' "$SYS/stratum.workspace.json" \
  && grep -q 'elsewhere\\payments\\src\\Payments.Api\\Payments.Api.csproj' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && grep -q 'AddProject<Projects.Payments_Api>("payments")' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && "${MSG[@]}" workspace list --path "$SYS" | grep -q "stratum.workspace.json" \
  && pass "a service in another folder joins the system (stratum.workspace.json → AppHost)" || fail "workspace add"
"${MSG[@]}" new Notifications -o "$SYS/notifications" --package-source "$PKGS" >/dev/null
"${MSG[@]}" aspire --path "$SYS" --name Shop >/dev/null
"${MSG[@]}" messaging on --broker azureServiceBus --path "$SYS/notifications" >/dev/null
"${MSG[@]}" subscribe "$SYS/orders" Order.Created --path "$SYS/notifications" >/dev/null
"${MSG[@]}" aspire --path "$SYS" --name Shop >/dev/null
grep -q 'AddAzureServiceBus("servicebus")' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && grep -q 'AddServiceBusSubscription("notifications-orders-order-created", "notifications")' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && grep -q 'Aspire.Hosting.Azure.ServiceBus' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && grep -q "UseAzureServiceBus" "$SYS/notifications/src/Notifications.Api/StratumWiring.g.cs" \
  && "${MSG[@]}" events map --path "$SYS" | grep -q "no le llegarán" \
  && pass "Azure Service Bus: emulator, topics and subscriptions in the AppHost; broker mismatch reported" || fail "Azure Service Bus"
"${MSG[@]}" add entity Notice --path "$SYS/notifications" --props "Text:string" >/dev/null
"${MSG[@]}" replica add "$SYS/orders" Order --fields "Number" --path "$SYS/notifications" >/dev/null
"${MSG[@]}" aspire --path "$SYS" --name Shop >/dev/null
grep -q 'notifications.WithReference(orders);   // initial load of its replicas' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && grep -q '"route": "orders"' "$SYS/notifications/stratum.json" \
  && pass "AppHost: a service with replicas gets the publisher's address (initial load)" || fail "AppHost replica reference"
# A change of an entity others copy (0.55): its consumers follow it (contract, replica, rename) and the replica reloads.
FW="$WORK/follow"; mkdir -p "$FW"
"${MSG[@]}" new Inventory -o "$FW/inventory" --package-source "$PKGS" >/dev/null
"${MSG[@]}" add entity Product --path "$FW/inventory" --props "Name:string, Price:decimal" >/dev/null
"${MSG[@]}" messaging on --broker kafka --path "$FW/inventory" >/dev/null
"${MSG[@]}" events on Product --path "$FW/inventory" >/dev/null
"${MSG[@]}" new Store -o "$FW/store" --package-source "$PKGS" >/dev/null
"${MSG[@]}" messaging on --broker kafka --path "$FW/store" >/dev/null
"${MSG[@]}" add entity Cart --path "$FW/store" --props "Total:decimal" >/dev/null
"${MSG[@]}" replica add "$FW/inventory" Product --fields "Name, Price" --path "$FW/store" >/dev/null
RL="$FW/store/src/Store.Api/Replicas/Inventory"
PRINT_BEFORE="$(grep -o 'Fingerprint => "[0-9a-f]*"' "$RL/ProductReplicaLoader.g.cs")"
FOLLOW="$("${MSG[@]}" entity update Product --props "Title:string, Price:decimal" --rename Name=Title --path "$FW/inventory" 2>&1)"
[[ "$FOLLOW" == *"También en Store"* && "$FOLLOW" == *"Name → Title"* && "$FOLLOW" == *"pasa a llamarse Title"* ]] \
  && grep -q '"entity": "ProductReplica"' "$FW/store/stratum.json" && grep -q '"to": "Title"' "$FW/store/stratum.json" \
  && grep -q 'replica.Title = integrationEvent.Title;' "$RL/ProductReplicaHandler.g.cs" && grep -q 'public string Title' "$RL/ProductReplica.g.cs" \
  && grep -q 'string Title' "$FW/store/src/Store.Api/IntegrationEvents/Inventory/ProductCreated.g.cs" \
  && [[ "$(grep -o 'Fingerprint => "[0-9a-f]*"' "$RL/ProductReplicaLoader.g.cs")" != "$PRINT_BEFORE" ]] \
  && grep -q '__StratumReplicas' "$FW/store/src/Store.Api/Replicas/ReplicaLoading.g.cs" \
  && pass "a renamed field reaches the services that copy it (contract, replica, pending rename; the replica reloads)" || { echo "$FOLLOW"; fail "consumers follow the publisher"; }
mkdir -p "$FW/store/src/Store.Api/Migrations"
cat > "$FW/store/src/Store.Api/Migrations/20990101000000_FollowCatalog.cs" <<'CS'
using Microsoft.EntityFrameworkCore.Migrations;

namespace Store.Api.Migrations
{
    public partial class FollowCatalog : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Name",
                table: "replica_products");

            migrationBuilder.AddColumn<string>(
                name: "Title",
                table: "replica_products",
                type: "character varying(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Title",
                table: "replica_products");

            migrationBuilder.AddColumn<string>(
                name: "Name",
                table: "replica_products",
                type: "character varying(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");
        }
    }
}
CS
"${MSG[@]}" migration review --path "$FW/store" >/dev/null
grep -q 'newName: "Title"' "$FW/store/src/Store.Api/Migrations/20990101000000_FollowCatalog.cs" && ! grep -q 'DropColumn' <<<"$(sed -n '/void Up/,/void Down/p' "$FW/store/src/Store.Api/Migrations/20990101000000_FollowCatalog.cs")" \
  && ! grep -q pendingRenames "$FW/store/stratum.json" \
  && pass "the consumer's migration renames the replica's column (no data lost)" || fail "replica rename migration"
rm -rf "$FW/store/src/Store.Api/Migrations"

# GitHub (0.56): the system as one repository (or one per service); publish, save and update with a fake gh (bare repos).
GH_PLAN="$("${MSG[@]}" github publish --owner acme --path "$FW" 2>&1)"
GH_PLAN_SVC="$("${MSG[@]}" github publish --owner acme --layout service --path "$FW" 2>&1)"
[[ "$GH_PLAN" == *"acme/follow  ← la carpeta del sistema (inventory, store)"* && "$GH_PLAN" == *"+ .github/workflows/inventory.yml"* \
   && "$GH_PLAN_SVC" == *"acme/follow-store  ← store"* && ! -d "$FW/.git" ]] \
  && pass "github publish: the plan (one repository for the system, or one per service) without writing anything" || { echo "$GH_PLAN"; fail "github publish plan"; }
FAKE="$WORK/fake-gh"; REMOTES="$WORK/remotes"; mkdir -p "$FAKE" "$REMOTES"
cat > "$FAKE/gh" <<GH
#!/usr/bin/env bash
case "\$1" in
  --version) echo "gh version 0.0.0 (smoke)";;
  api) [[ "\$2" == user ]] && { echo smoke; exit 0; }; [[ "\$2" == user/orgs ]] && { echo acme; exit 0; }; cat >/dev/null; echo "HTTP 403: Upgrade to GitHub Pro" >&2; exit 1;;
  repo) if [[ "\$2" == create ]]; then mkdir -p "$REMOTES/\$3.git" && git init -q --bare -b main "$REMOTES/\$3.git" && git remote add origin "$REMOTES/\$3.git" && git push -q -u origin HEAD; exit \$?; fi
        if [[ "\$2" == clone ]]; then git clone -q "$REMOTES/\$3.git" "\$4"; exit \$?; fi
        if [[ "\$2" == view ]]; then d="$REMOTES/\$3.git"; [[ -d "\$d" ]] || { echo "GraphQL: Could not resolve to a Repository with the name '\$3'." >&2; exit 1; }
          e=true; git -C "\$d" rev-parse -q --verify HEAD >/dev/null 2>&1 && e=false
          echo "{\"nameWithOwner\":\"\$3\",\"isEmpty\":\$e,\"isPrivate\":true,\"url\":\"https://github.com/\$3\",\"defaultBranchRef\":{\"name\":\"main\"}}"; exit 0; fi
        if [[ "\$2" == list ]]; then echo '[{"nameWithOwner":"acme/follow","description":"El sistema","isPrivate":true,"isEmpty":false,"isFork":false,"isArchived":false,"updatedAt":"2026-12-01T10:00:00Z","url":"https://github.com/acme/follow","defaultBranchRef":{"name":"main"}},{"nameWithOwner":"acme/empty-one","description":null,"isPrivate":false,"isEmpty":true,"isFork":false,"isArchived":false,"updatedAt":"2026-12-02T10:00:00Z","url":"https://github.com/acme/empty-one","defaultBranchRef":null}]'; exit 0; fi;;
  pr) case "\$2" in list) echo "[]";; view) exit 1;; create) echo "\$*" > "$FAKE/pr"; echo "https://github.com/acme/follow/pull/1";; esac;;
  run) echo "[]";;
esac
GH
chmod +x "$FAKE/gh"
export GIT_AUTHOR_NAME=Smoke GIT_AUTHOR_EMAIL=smoke@example.com GIT_COMMITTER_NAME=Smoke GIT_COMMITTER_EMAIL=smoke@example.com
GH_OUT="$(PATH="$FAKE:$PATH" "${MSG[@]}" github publish --owner acme --yes --path "$FW" 2>&1)"
echo "// cambio" >> "$FW/store/README.md"
GH_SAVE="$(PATH="$FAKE:$PATH" "${MSG[@]}" github save "Cambio en store" --path "$FW" 2>&1)"
[[ "$GH_OUT" == *"repositorio acme/follow creado y subido"* && -d "$REMOTES/acme/follow.git" ]] \
  && head -1 "$FW/.github/workflows/store.yml" | grep -q "Generado por Stratum" && grep -q "paths: \['store/\*\*'" "$FW/.github/workflows/store.yml" \
  && grep -q "working-directory: store" "$FW/.github/workflows/store.yml" && grep -q '"repository": "acme/follow"' "$FW/stratum.workspace.json" \
  && grep -q '"$RUNNER_TEMP/stratum/stratum" verify' "$FW/.github/workflows/store.yml" \
  && python3 -c 'import sys,yaml; [yaml.safe_load(open(f)) for f in sys.argv[1:]]' "$FW"/.github/workflows/*.yml \
  && [[ "$GH_SAVE" == *"pull request https://github.com/acme/follow/pull/1"* ]] && grep -q -- "--head stratum/cambio-en-store" "$FAKE/pr" \
  && grep -q "Servicios: Store" "$FAKE/pr" && git -C "$REMOTES/acme/follow.git" rev-parse --verify -q stratum/cambio-en-store >/dev/null \
  && PATH="$FAKE:$PATH" "${MSG[@]}" github status --path "$FW" | grep -q "Store .*sin cambios" \
  && PATH="$FAKE:$PATH" "${MSG[@]}" github update --path "$FW" >/dev/null && [[ "$(git -C "$FW" branch --show-current)" == main ]] \
  && pass "github: published (workflow per service in the root), changes saved as a branch with its pull request, back to main" \
  || { echo "$GH_OUT"; echo "$GH_SAVE"; fail "github publish / save"; }
rm -rf "$FW/.git"
# GitHub (0.65): what's already there is used as it is. A folder that already points to a repository is only connected
# (no repository, commit, push or workflow); publishing reuses a repository that exists empty and refuses one with
# content; link puts the system in an empty repository of the account; repos lists the account's.
GHX="$WORK/gh-existing"; rm -rf "$GHX"; cp -r "$FW" "$GHX"; rm -f "$GHX/stratum.workspace.json"; rm -rf "$GHX/.github"
git -C "$GHX" init -q -b main && git -C "$GHX" add -A && git -C "$GHX" commit -qm "Mi sistema" && git -C "$GHX" remote add origin https://github.com/acme/existing.git
GHX_STATUS="$(PATH="$FAKE:$PATH" "${MSG[@]}" github status --path "$GHX" 2>&1 || true)"
GHX_CONNECT="$(PATH="$FAKE:$PATH" "${MSG[@]}" github connect --path "$GHX" 2>&1 || true)"
[[ "$GHX_STATUS" == *"Ya está en GitHub (acme/existing)"*"stratum github connect"* && "$GHX_CONNECT" == *"Trabaja con acme/existing"* ]] \
  && grep -q '"repository": "acme/existing"' "$GHX/stratum.workspace.json" && grep -q '"workflows": false' "$GHX/stratum.workspace.json" \
  && [[ "$(git -C "$GHX" rev-list --count HEAD)" == 1 && ! -e "$GHX/.github" && ! -d "$REMOTES/acme/existing.git" ]] \
  && pass "github: a folder that's already a repository on GitHub is used as it is (nothing created, committed or pushed)" \
  || { echo "$GHX_STATUS"; echo "$GHX_CONNECT"; fail "github connect"; }
REWRITE=(env GIT_CONFIG_COUNT=1 "GIT_CONFIG_KEY_0=url.$REMOTES/.insteadOf" "GIT_CONFIG_VALUE_0=https://github.com/")   # "GitHub" is the bare repositories
GHN="$WORK/gh-new"; rm -rf "$GHN"; cp -r "$FW" "$GHN"; rm -f "$GHN/stratum.workspace.json"; rm -rf "$GHN/.github"
git init -q --bare -b main "$REMOTES/acme/empty1.git"
GHN_TAKEN="$(PATH="$FAKE:$PATH" "${MSG[@]}" github publish --owner acme --name follow --path "$GHN" 2>&1 || true)"
GHN_PLAN="$(PATH="$FAKE:$PATH" "${MSG[@]}" github publish --owner acme --name empty1 --no-workflows --path "$GHN" 2>&1 || true)"
GHN_OUT="$(PATH="$FAKE:$PATH" "${REWRITE[@]}" "${MSG[@]}" github publish --owner acme --name empty1 --no-workflows --yes --path "$GHN" 2>&1 || true)"
[[ "$GHN_TAKEN" == *"acme/follow ya existe en GitHub y tiene contenido"* && "$GHN_PLAN" == *"acme/empty1  ← la carpeta del sistema"*"ya existe en GitHub, vacío: se sube ahí"* ]] \
  && [[ "$GHN_OUT" != *"creado y subido"* && "$GHN_OUT" != *"main protegida"* ]] && git -C "$REMOTES/acme/empty1.git" rev-parse -q --verify main >/dev/null \
  && [[ ! -e "$GHN/.github" ]] && grep -q '"repository": "acme/empty1"' "$GHN/stratum.workspace.json" \
  && pass "github publish: an empty repository of that name is used (not created), one with content is refused" \
  || { echo "$GHN_TAKEN"; echo "$GHN_PLAN"; echo "$GHN_OUT"; fail "github publish reusing"; }
GHL="$WORK/gh-link"; rm -rf "$GHL"; cp -r "$FW" "$GHL"; rm -f "$GHL/stratum.workspace.json"; rm -rf "$GHL/.github"
git init -q --bare -b main "$REMOTES/acme/empty2.git"
GHL_REPOS="$(PATH="$FAKE:$PATH" "${MSG[@]}" github repos 2>&1 || true)"
GHL_FULL="$(PATH="$FAKE:$PATH" "${MSG[@]}" github link acme/follow --path "$GHL" 2>&1 || true)"
GHL_OUT="$(PATH="$FAKE:$PATH" "${REWRITE[@]}" "${MSG[@]}" github link acme/empty2 --path "$GHL" 2>&1 || true)"
GHL_EMPTY="$WORK/gh-brought"; rm -rf "$GHL_EMPTY"; mkdir -p "$GHL_EMPTY"
GHL_BRING="$(PATH="$FAKE:$PATH" "${MSG[@]}" github link acme/empty2 --path "$GHL_EMPTY" 2>&1 || true)"
[[ "$GHL_REPOS" == *"acme/empty-one"*"vacío"*"acme/follow"*"privado"*"2 repositorio(s)"* && "$GHL_FULL" == *"ya tiene contenido y esta carpeta también"* ]] \
  && [[ "$GHL_OUT" == *"subido a acme/empty2"* ]] && git -C "$REMOTES/acme/empty2.git" rev-parse -q --verify main >/dev/null \
  && grep -q '"repository": "acme/empty2"' "$GHL/stratum.workspace.json" && [[ -e "$GHL/.github/workflows/store.yml" ]] \
  && [[ "$GHL_BRING" == *"traído a"* && -d "$GHL_EMPTY/store" ]] && grep -q '"repository": "acme/empty2"' "$GHL_EMPTY/stratum.workspace.json" \
  && pass "github: the account's repositories; link puts the system in an empty one, or brings one with content into an empty folder" \
  || { echo "$GHL_REPOS"; echo "$GHL_FULL"; echo "$GHL_OUT"; echo "$GHL_BRING"; fail "github repos / link"; }
rm -rf "$GHX" "$GHN" "$GHL" "$GHL_EMPTY"
# Worker (stratum new --worker): no public API; it reacts to events, keeps replicas and runs scheduled jobs.
"${MSG[@]}" new Mailer -o "$SYS/mailer" --worker --package-source "$PKGS" >/dev/null
"${MSG[@]}" messaging on --broker kafka --path "$SYS/mailer" >/dev/null
"${MSG[@]}" subscribe "$SYS/orders" Order.Created --path "$SYS/mailer" >/dev/null
"${MSG[@]}" job add SendDigest --every 1h30m --path "$SYS/mailer" >/dev/null
WK="$SYS/mailer/src/Mailer.Api"
grep -q '"kind": "worker"' "$SYS/mailer/stratum.json" && grep -q '"provider": "postgres"' "$SYS/mailer/stratum.json" \
  && [[ ! -f "$WK/Endpoints/PingEndpoints.cs" && ! -f "$WK/Mailer.Api.http" && -f "$WK/Events/Orders/OrderCreatedHandler.cs" ]] \
  && ! grep -q 'MapGroup' "$WK/Program.cs" && ! grep -q 'MapScalarApiReference' "$WK/StratumWiring.g.cs" \
  && grep -q 'UseEntityFramework<MailerDbContext>' "$WK/StratumWiring.g.cs" && grep -q 'builder.Services.AddScheduledJobs();' "$WK/StratumWiring.g.cs" \
  && grep -q 'services.AddScheduledJob<SendDigestJob>("SendDigest", TimeSpan.FromSeconds(5400));' "$WK/Jobs/ScheduledJobs.g.cs" \
  && grep -q 'public sealed class SendDigestJob' "$WK/Jobs/SendDigestJob.cs" \
  && pass "worker: no API (no ping, no OpenAPI), its database for the inbox, a handler and a scheduled job" || fail "worker"
! "${MSG[@]}" add entity Mail --props "To:string" --path "$SYS/mailer" >/dev/null 2>&1 \
  && ! "${MSG[@]}" feature on openApi --path "$SYS/mailer" >/dev/null 2>&1 \
  && ! "${MSG[@]}" new Bad -o "$WORK/bad-worker" --worker --architecture clean-ddd >/dev/null 2>&1 \
  && pass "worker: entities, OpenAPI and clean-ddd refused" || fail "worker rules"
sed -i 's|// TODO: what SendDigest does.|// mine|' "$WK/Jobs/SendDigestJob.cs"
"${MSG[@]}" job remove SendDigest --path "$SYS/mailer" >/dev/null
[[ -f "$WK/Jobs/SendDigestJob.cs" && ! -f "$WK/Jobs/ScheduledJobs.g.cs" ]] && ! grep -q 'AddScheduledJobs' "$WK/StratumWiring.g.cs" \
  && "${MSG[@]}" job add SendDigest --every 1h --path "$SYS/mailer" >/dev/null \
  && grep -q 'TimeSpan.FromSeconds(3600)' "$WK/Jobs/ScheduledJobs.g.cs" && grep -q '// mine' "$WK/Jobs/SendDigestJob.cs" \
  && "${MSG[@]}" job list --path "$SYS/mailer" | grep -q 'SendDigest  cada 1h' \
  && pass "job remove/add: the registration goes and comes back; your job file stays" || fail "job remove/add"
! "${MSG[@]}" job add Bad --every 1s --path "$SYS/mailer" >/dev/null 2>&1 && ! "${MSG[@]}" job add Bad --every soon --path "$SYS/mailer" >/dev/null 2>&1 \
  && pass "job: intervals too short or unreadable are refused" || fail "job intervals"
"${MSG[@]}" aspire --path "$SYS" --name Shop >/dev/null
grep -q 'AddProject<Projects.Mailer_Api>("mailer")' "$SYS/Shop.AppHost/StratumServices.g.cs" && grep -q 'mailer-db' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && pass "AppHost: the worker with its database and Kafka" || fail "AppHost worker"
# Gateway (stratum gateway): one door for the frontend (YARP), proxy or BFF.
GW="$SYS/Shop.Gateway"
"${MSG[@]}" gateway on bff --path "$SYS" >/dev/null
grep -q '<StratumGateway>bff</StratumGateway>' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && grep -q 'Shop.Gateway.csproj' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && grep -q 'builder.AddProject<Projects.Shop_Gateway>("gateway")' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && grep -q '.WithExternalHttpEndpoints()' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && grep -q '("orders", "orders"),' "$GW/GatewayRoutes.g.cs" && grep -q '\["billing"\] = "https+http://billing",' "$GW/GatewayRoutes.g.cs" \
  && grep -q 'Microsoft.AspNetCore.Authentication.OpenIdConnect' "$GW/Shop.Gateway.csproj" && grep -q 'AddOpenIdConnect' "$GW/GatewayWiring.g.cs" \
  && grep -q 'public const string CookiePrefix = "shop";' "$GW/GatewayWiring.g.cs" \
  && grep -q 'options.CorrelationCookie.Name = CookiePrefix + ".correlation.";' "$GW/GatewayWiring.g.cs" \
  && grep -q 'public sealed class GatewaySessionStore(IDistributedCache cache, IDataProtectionProvider protection) : ITicketStore' "$GW/GatewayWiring.g.cs" \
  && grep -q '"Oidc"' "$GW/appsettings.json" && grep -q 'using Shop.Gateway;' "$GW/Program.cs" \
  && grep -q 'Shop.Gateway/Shop.Gateway.csproj' "$SYS/Shop.slnx" \
  && "${MSG[@]}" gateway --path "$SYS" | grep -q '/api/v1/orders' \
  && pass "gateway (BFF): YARP project, routes per entity and per service, OpenID Connect session (kept here, cookies named per system), in the AppHost" || fail "gateway bff"
echo "// mine" >> "$GW/Program.cs"
"${MSG[@]}" gateway on proxy --path "$SYS" >/dev/null
! grep -q 'OpenIdConnect' "$GW/Shop.Gateway.csproj" && ! grep -q 'OpenIdConnect' "$GW/GatewayWiring.g.cs" \
  && grep -q '<StratumGateway>proxy</StratumGateway>' "$SYS/Shop.AppHost/Shop.AppHost.csproj" && grep -q '// mine' "$GW/Program.cs" \
  && "${MSG[@]}" gateway off --path "$SYS" >/dev/null \
  && ! grep -q 'Shop_Gateway' "$SYS/Shop.AppHost/StratumServices.g.cs" && ! grep -q 'Gateway' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && [[ -f "$GW/Program.cs" ]] \
  && pass "gateway: proxy mode drops OpenID Connect, off takes it out of the AppHost; your Program.cs stays" || fail "gateway proxy/off"
"${MSG[@]}" gateway on bff --path "$SYS" >/dev/null   # stays on: the Studio and the AppHost build (online) use it
! grep -q 'mailer' "$GW/GatewayRoutes.g.cs" && ! grep -q 'mailer' "$GW/GatewayWiring.g.cs" \
  && pass "gateway: workers stay out (no public API)" || fail "gateway worker"
# Local identity provider (stratum identity keycloak): Keycloak in aspire run, wired to the BFF gateway.
"${MSG[@]}" identity keycloak --path "$SYS" >/dev/null
REALM="$SYS/Shop.AppHost/Realms/shop.json"
grep -q '<StratumIdentity>keycloak</StratumIdentity>' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && grep -q 'Aspire.Hosting.Keycloak' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && grep -q 'builder.AddKeycloak("keycloak", 8180).WithRealmImport("Realms");' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && grep -q '"Gateway__Oidc__ClientId", "shop-gateway"' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && grep -q '"clientId": "shop-gateway"' "$REALM" && grep -q '"audience-orders"' "$REALM" && grep -q '"username": "demo"' "$REALM" \
  && pass "identity: Keycloak realm (gateway client, audiences, demo user) wired to the BFF in aspire run" || fail "identity keycloak"
sed -i 's/"username": "demo"/"username": "mine"/' "$REALM"
SECRET="$(grep -o '"secret": "[^"]*"' "$REALM")"
"${MSG[@]}" aspire --path "$SYS" --name Shop >/dev/null
grep -q '"username": "mine"' "$REALM" && [[ "$(grep -o '"secret": "[^"]*"' "$REALM")" == "$SECRET" ]] \
  && grep -A14 '"username": "mine"' "$REALM" | grep -q '"offline_access"' \
  && "${MSG[@]}" identity --path "$SYS" | grep -q 'demo / demo' \
  && pass "identity: the realm is yours (users kept, same secret; offline_access for the gateway's sign-in)" || fail "identity realm kept"
grep -q '"clientId": "shop-scenarios"' "$REALM" && grep -A12 '"clientId": "shop-scenarios"' "$REALM" | grep -q '"directAccessGrantsEnabled": true' \
  && pass "identity: the realm has the scenarios' client (password grant, for \"as\" in scenario requests)" || fail "identity scenarios client"
# Backoffice (stratum backoffice): React + TypeScript + Vite from the services' stratum.json, served by the gateway at
# /backoffice/ (BFF: it signs in through the gateway). Stays on: the online AppHost build compiles it (AddViteApp).
BO_OUT="$("${MSG[@]}" backoffice on --path "$SYS" 2>&1)"
BO="$SYS/Shop.Backoffice"
BO_ENTITY="$("${MSG[@]}" backoffice entity Order --display Number --columns "Number, Total, CreatedAt" --label "Number=Nº" --path "$SYS" 2>&1)"
BO_BAD="$("${MSG[@]}" backoffice entity Order --hide Number --path "$SYS" 2>&1 || true)"
BO_GW="$("${MSG[@]}" gateway off --path "$SYS" 2>&1 || true)"
[[ "$BO_OUT" == *"backoffice Shop.Backoffice"*"BFF"* && "$BO_ENTITY" == *"columnas: Number, Total, CreatedAt"* && "$BO_BAD" == *"no puede ocultarla"* && "$BO_GW" == *"stratum backoffice off"* ]] \
  && grep -q '<StratumBackoffice>true</StratumBackoffice>' "$SYS/Shop.AppHost/Shop.AppHost.csproj" && grep -q 'Aspire.Hosting.JavaScript' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && grep -q 'builder.AddViteApp("backoffice", "../Shop.Backoffice")' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && grep -q 'systemGateway.WithEnvironment("Gateway__Backoffice__Url", systemBackoffice.GetEndpoint("http"))' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && grep -q 'systemBackoffice.WithEnvironment("VITE_GATEWAY_URL", systemGateway.GetEndpoint("http"))' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && grep -q 'context.SetEndpoint(null);' "$SYS/Shop.Gateway/GatewayWiring.g.cs" \
  && grep -q 'app.Use(BackofficeBase)' "$SYS/Shop.Gateway/GatewayWiring.g.cs" && ! grep -q 'MapGet(BackofficePrefix' "$SYS/Shop.Gateway/GatewayWiring.g.cs" \
  && grep -q '"key": "orders.Order"' "$BO/src/stratum/model.g.ts" && grep -q '"label": "Nº"' "$BO/src/stratum/model.g.ts" && grep -q '"login": true' "$BO/src/stratum/model.g.ts" \
  && grep -q 'export interface OrderRequest' "$BO/src/stratum/api/orders.g.ts" && grep -q 'export \* as billing' "$BO/src/stratum/api/index.g.ts" \
  && [[ -f "$BO/package.json" && -f "$BO/vite.config.ts" && -f "$BO/src/custom/index.tsx" && -f "$BO/.gitignore" && -f "$BO/src/stratum/Backoffice.g.tsx" ]] \
  && grep -q '"display": "Number"' "$SYS/orders/stratum.json" \
  && pass "backoffice: React + Vite app from the model (typed client, AppHost with Vite, gateway at /backoffice/), entity settings" \
  || { echo "$BO_OUT"; echo "$BO_ENTITY"; echo "$BO_BAD"; echo "$BO_GW"; fail "backoffice"; }
if command -v npm >/dev/null 2>&1 && (cd "$BO" && npm install --no-audit --no-fund >"$WORK/npm.log" 2>&1); then
  (cd "$BO" && npm run build >"$WORK/backoffice-build.log" 2>&1) && [[ -f "$SYS/Shop.Gateway/wwwroot/backoffice/index.html" ]] \
    && grep -q '/backoffice/assets/' "$SYS/Shop.Gateway/wwwroot/backoffice/index.html" \
    && pass "backoffice: npm run build (TypeScript checks the generated model and client) into the gateway's wwwroot/backoffice" \
    || { tail -30 "$WORK/backoffice-build.log"; fail "backoffice build"; }
  # What the forms send: numbers as JSON numbers at every level (a number input gives text; the API can't read "12.5").
  cp "$ROOT/scripts/backoffice-request-check.ts" "$BO/request-check.ts"
  RC_OUT="$(cd "$BO" && npx --no-install vite build --ssr request-check.ts --outDir .request-check --emptyOutDir --logLevel error 2>&1 \
    && node .request-check/request-check.js 2>&1)" && RC_OK=1 || RC_OK=0
  rm -rf "$BO/request-check.ts" "$BO/.request-check"
  [[ $RC_OK == 1 ]] && pass "backoffice: the forms send numbers as numbers, inside value objects, items and lists too ($RC_OUT)" \
    || { echo "$RC_OUT"; fail "backoffice request bodies"; }
  # The e2e's browser test (it runs against the real system there): at least it parses.
  node --check "$ROOT/scripts/e2e-backoffice.mjs" && node --check "$ROOT/scripts/e2e-publish-check.mjs" \
    && pass "backoffice: the e2e's browser test and its check of the server's publish (scripts/e2e-*.mjs) parse" \
    || fail "scripts/e2e-backoffice.mjs or scripts/e2e-publish-check.mjs doesn't parse"
else
  echo "  – backoffice build skipped (npm, or the npm registry, not available)"
fi
DB_LIST="$("${MSG[@]}" database --path "$SYS" 2>&1)"; DB_DROP="$("${MSG[@]}" database drop orders-db --path "$SYS" 2>&1)"
[[ "$DB_LIST" != *Exception* && "$DB_DROP" == *"Repite con --yes"* ]] \
  && pass "stratum database: lists the system's databases; drop asks for --yes" || fail "stratum database: $DB_LIST / $DB_DROP"
# Which container is the system's (a fake docker): the AppHost labels its server; stopped leftovers of earlier runs
# (after restarting Docker or the machine) and other systems' containers don't confuse it.
grep -q 'WithContainerRuntimeArgs("--label", "stratum.apphost=Shop.AppHost")' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  || fail "AppHost: the database server carries the stratum.apphost label"
FD="$WORK/fake-docker"; mkdir -p "$FD"
cat > "$FD/docker" <<'DOCKER'
#!/usr/bin/env bash
case "$1" in
  version) echo 27.3.1 ;;
  # As Docker does: the end of the --format template after each container, and labels as Aspire 13.6 puts them (its
  # usvc-dev.env label lists the variables one per line, before stratum.apphost).
  ps) end=""; [[ "$5" == *'<|stratum|>' ]] && end='<|stratum|>'
      printf "%s$end\n" \
      $'old1\tpostgres-old1\tpostgres:18\texited\t2026-11-20 09:00:00 +0100 CET\tstratum.apphost=Shop.AppHost\tshop.apphost-1-postgres-data' \
      $'cur2\tpostgres-cur2\tpostgres:18\t'"${FAKE_STATE:-running}"$'\t2026-12-04 10:47:15 +0100 CET\tx=1,usvc-dev.env=POSTGRES_HOST_AUTH_METHOD\nPOSTGRES_USER\nPOSTGRES_PASSWORD,stratum.apphost=Shop.AppHost\tshop.apphost-1-postgres-data' \
      $'oth3\tpostgres-oth3\tpostgres:18\trunning\t2026-12-04 11:00:00 +0100 CET\tusvc-dev.env=A\nB,stratum.apphost=Other.AppHost\tother.apphost-2-postgres-data' ;;
  inspect) [[ "$4" == cur2 && "${FAKE_STATE:-running}" == running ]] && echo true || echo false ;;
  exec) [[ "$2" == cur2 ]] && printf 'orders-db\t9000000\n' || { echo "wrong container $2" >&2; exit 1; } ;;
esac
DOCKER
chmod +x "$FD/docker"
FD_RUNNING="$(PATH="$FD:$PATH" DOTNET_ASPIRE_CONTAINER_RUNTIME=docker "${MSG[@]}" database --path "$SYS" 2>&1)"
FD_STOPPED="$(PATH="$FD:$PATH" DOTNET_ASPIRE_CONTAINER_RUNTIME=docker FAKE_STATE=exited "${MSG[@]}" database --path "$SYS" 2>&1)"
[[ "$FD_RUNNING" == *"orders-db"*"postgres-cur2"* && "$FD_STOPPED" == *"orders-db"*"postgres-cur2"* ]] \
  && pass "database container: the system's by its label (also with labels of several lines), the running or newest of its own (not a leftover, not another system's)" \
  || fail "database container: $FD_RUNNING / $FD_STOPPED"
sed -i 's/\(Include="StratumKit.ServiceDefaults" Version="\)[^"]*"/\10.1.0"/' "$GW/Shop.Gateway.csproj"
"${MSG[@]}" aspire --path "$SYS" --name Shop >/dev/null
grep -Eq 'Include="StratumKit.ServiceDefaults" Version="[0-9][^" ]*" />' "$GW/Shop.Gateway.csproj" && ! grep -q 'Version="0.1.0"' "$GW/Shop.Gateway.csproj" \
  && pass "gateway: an older StratumKit version is brought up to this one (well-formed)" || fail "gateway package version"
grep -q '\["RequestHeader"\] = "X-Forwarded-Prefix"' "$GW/GatewayWiring.g.cs" \
  && grep -q 'app.UseForwardedHeaders();' "$SYS/orders/src/Orders.Api/StratumWiring.g.cs" \
  && grep -q 'ForwardedHeaders.XForwardedPrefix' "$SYS/orders/src/Orders.Api/StratumWiring.g.cs" \
  && pass "gateway: services learn its address and prefix (Scalar through the gateway calls the gateway)" || fail "gateway forwarded prefix"
# A schema per service (0.52): its tables in it, in its own database or in the monolith's shared one.
grep -q '"schema": "orders"' "$SYS/orders/stratum.json" && grep -q '"schema": "billing"' "$SYS/billing/stratum.json" \
  && grep -q 'builder.Metadata.Model.SetDefaultSchema("orders");' "$SYS/orders/src/Orders.Api/Features/Orders/OrderConfiguration.g.cs" \
  && grep -q 'builder.Metadata.Model.SetDefaultSchema("billing");' "$SYS/billing/src/Billing.Infrastructure/Persistence/Invoices/InvoiceConfiguration.g.cs" \
  && grep -q 'SetDefaultSchema("orders")' "$SYS/orders/src/Orders.Api/Data/MessagingConfiguration.g.cs" \
  && grep -q 'CreateTablesAsync' "$SYS/orders/src/Orders.Api/Data/DatabaseMigrator.cs" \
  && pass "schema per service: its tables (entities, outbox, inbox) in the orders / billing schema" || fail "schema per service"
"${MSG[@]}" new Legacy -o "$WORK/legacy-schema" --package-source "$PKGS" >/dev/null
"${MSG[@]}" add entity Thing --props "Name:string" --path "$WORK/legacy-schema" >/dev/null
sed -i '/"schema": "legacy"/d; s/"provider": "postgres",/"provider": "postgres"/' "$WORK/legacy-schema/stratum.json"
"${MSG[@]}" feature off ci --path "$WORK/legacy-schema" >/dev/null   # regenerates: its tables back in the default schema
! grep -q 'SetDefaultSchema' "$WORK/legacy-schema/src/Legacy.Api/Features/Things/ThingConfiguration.g.cs" || fail "legacy service without schema"
"${MSG[@]}" workspace add "$WORK/legacy-schema" --path "$SYS" >/dev/null
SCHEMA_OUT="$("${MSG[@]}" database schema Legacy --path "$SYS" 2>&1)"
grep -q '"schema": "legacy"' "$WORK/legacy-schema/stratum.json" && grep -q 'SetDefaultSchema("legacy")' "$WORK/legacy-schema/src/Legacy.Api/Features/Things/ThingConfiguration.g.cs" \
  && [[ "$SCHEMA_OUT" == *"MoveToSchema"* ]] && "${MSG[@]}" database schema Legacy --path "$SYS" | grep -q "ya tiene sus tablas en el esquema legacy" \
  && pass "database schema: a service from before 0.52 moves its tables to its schema (with a migration)" || fail "database schema: $SCHEMA_OUT"
"${MSG[@]}" workspace remove "$WORK/legacy-schema" --path "$SYS" >/dev/null
# Modular monolith (stratum monolith): every service runs inside the gateway's process; events in the process.
"${MSG[@]}" monolith on --path "$SYS" >/dev/null
HC="$SYS/Shop.AppHost/StratumServices.g.cs"
grep -q '<StratumMonolith>true</StratumMonolith>' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && grep -q 'new("orders", () => typeof(global::Orders.Api.ServiceOptions).Assembly, ' "$GW/GatewayModules.g.cs" \
  && grep -q 'new("mailer", () => typeof(global::Mailer.Api.ServiceOptions).Assembly, ' "$GW/GatewayModules.g.cs" \
  && grep -q 'new("payments", ' "$GW/GatewayModules.g.cs" && grep -q 'builder.AddModules();' "$GW/GatewayWiring.g.cs" \
  && grep -q 'Include="..\\orders\\src\\Orders.Api\\Orders.Api.csproj"' "$GW/StratumModules.g.targets" \
  && grep -q 'Link="modules\\orders\\%(Filename)%(Extension)"' "$GW/StratumModules.g.targets" \
  && grep -q '<Import Project="StratumModules.g.targets"' "$GW/Shop.Gateway.csproj" \
  && ! grep -q 'AddProject<Projects.Orders_Api>' "$HC" && ! grep -q 'AddKafka' "$HC" && ! grep -q 'AddAzureServiceBus' "$HC" \
  && grep -q 'var systemDb = postgres.AddDatabase("shop-db");' "$HC" && grep -q 'sqlserver.AddDatabase("shop-sqlserver-db")' "$HC" \
  && grep -q '.WithReference(systemDb)' "$HC" && grep -q '.WithReference(systemSqlServerDb)' "$HC" && grep -q 'Orders = systemGateway,' "$HC" \
  && grep -q 'new("orders", () => typeof(global::Orders.Api.ServiceOptions).Assembly, [0-9]*, "shop-db"),' "$GW/GatewayModules.g.cs" \
  && grep -q 'new("billing", () => typeof(global::Billing.Api.ServiceOptions).Assembly, [0-9]*, "shop-sqlserver-db"),' "$GW/GatewayModules.g.cs" \
  && grep -q 'UseBroker(builder.Configuration, broker => broker' "$SYS/orders/src/Orders.Api/StratumWiring.g.cs" \
  && [[ -z "$("${MSG[@]}" aspire --path "$SYS" --name Shop | grep '^  [+~]')" ]] \
  && pass "monolith: the services as modules of the gateway, one database per server with a schema per module (no Kafka/Service Bus); idempotent" || fail "monolith on"
! "${MSG[@]}" gateway off --path "$SYS" >/dev/null 2>&1 && "${MSG[@]}" monolith --path "$SYS" | grep -q 'Monolito modular' \
  && pass "monolith: the gateway can't go while it holds the services" || fail "monolith gateway"
# One module out of the monolith (stratum monolith extract): a microservice next to it, the broker back for every module.
EXTRACT_PLAN="$("${MSG[@]}" monolith extract Orders --move-data --path "$SYS" 2>&1)"
[[ "$EXTRACT_PLAN" == *"Orders: esquema orders, shop-db → orders-db"* && "$EXTRACT_PLAN" == *"Repite con --yes"* ]] && ! grep -q 'StratumExtracted' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  || fail "monolith extract --move-data plan: $EXTRACT_PLAN"
"${MSG[@]}" monolith extract Orders --path "$SYS" >/dev/null
grep -q '<StratumExtracted>orders</StratumExtracted>' "$SYS/Shop.AppHost/Shop.AppHost.csproj" && ! grep -q 'new("orders", ' "$GW/GatewayModules.g.cs" \
  && grep -q 'new("mailer", ' "$GW/GatewayModules.g.cs" && grep -q 'InProcessEvents = false;' "$GW/GatewayModules.g.cs" \
  && ! grep -q 'Orders.Api.csproj' "$GW/StratumModules.g.targets" && grep -q 'AddProject<Projects.Orders_Api>("orders")' "$HC" \
  && grep -q 'postgres.AddDatabase("orders-db")' "$HC" && grep -q 'AddKafka' "$HC" && grep -q '.WithReference(orders)' "$HC" \
  && "${MSG[@]}" monolith --path "$SYS" | grep -q 'Fuera, como microservicios: orders' \
  && [[ -z "$("${MSG[@]}" aspire --path "$SYS" --name Shop | grep '^  [+~]')" ]] \
  && pass "monolith extract: one service out as a microservice (own project and database), the broker back for the modules; idempotent" || fail "monolith extract"
"${MSG[@]}" monolith include orders --path "$SYS" >/dev/null
! grep -q 'StratumExtracted' "$SYS/Shop.AppHost/Shop.AppHost.csproj" && grep -q 'new("orders", ' "$GW/GatewayModules.g.cs" && grep -q 'InProcessEvents = true;' "$GW/GatewayModules.g.cs" \
  && ! grep -q 'AddProject<Projects.Orders_Api>' "$HC" && ! grep -q 'AddKafka' "$HC" \
  && pass "monolith include: the service back in as a module (events in the process again)" || fail "monolith include"
MOVE_PLAN="$("${MSG[@]}" monolith off --move-data --path "$SYS" 2>&1)"
[[ "$MOVE_PLAN" == *"Orders: esquema orders, shop-db → orders-db"* && "$MOVE_PLAN" == *"Billing: SQL Server"* && "$MOVE_PLAN" == *"Repite con --yes"* ]] \
  && grep -q '<StratumMonolith>true</StratumMonolith>' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && pass "monolith off --move-data: shows which schemas move where (nothing changes without --yes)" || fail "move-data plan: $MOVE_PLAN"
OFF_OUT="$("${MSG[@]}" monolith off --path "$SYS" 2>&1)"
[[ "$OFF_OUT" == *"no se han movido"*"--move-data"* ]] || fail "monolith off: no hint about the data: $OFF_OUT"
grep -q 'AddProject<Projects.Orders_Api>("orders")' "$HC" && grep -q 'AddKafka' "$HC" && [[ ! -f "$GW/GatewayModules.g.cs" && ! -f "$GW/StratumModules.g.targets" ]] \
  && ! grep -q 'StratumMonolith' "$SYS/Shop.AppHost/Shop.AppHost.csproj" && ! grep -q 'AddModules' "$GW/GatewayWiring.g.cs" \
  && pass "monolith off: back to microservices (one project per service, Kafka back)" || fail "monolith off"
# Deployment (stratum deploy): optional targets in the AppHost, for "aspire deploy".
DSYS="$WORK/system-docker"; mkdir -p "$DSYS"; cp -r "$SYS/orders" "$SYS/billing" "$DSYS/"
"${MSG[@]}" aspire --path "$DSYS" --name Store >/dev/null
"${MSG[@]}" deploy add docker --path "$DSYS" >/dev/null
"${MSG[@]}" gateway on --path "$DSYS" >/dev/null       # proxy: the online AppHost build compiles that mode too
"${MSG[@]}" deploy add azure --path "$SYS" >/dev/null
grep -q '<StratumDeploy>docker</StratumDeploy>' "$DSYS/Store.AppHost/Store.AppHost.csproj" \
  && grep -q 'Aspire.Hosting.Docker' "$DSYS/Store.AppHost/Store.AppHost.csproj" \
  && grep -q 'AddDockerComposeEnvironment("compose")' "$DSYS/Store.AppHost/StratumServices.g.cs" \
  && grep -q '<StratumDeploy>azure</StratumDeploy>' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && grep -q 'Aspire.Hosting.Azure.AppContainers' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && grep -q 'Aspire.Hosting.Azure.PostgreSQL' "$SYS/Shop.AppHost/Shop.AppHost.csproj" && grep -q 'Aspire.Hosting.Azure.Sql' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && grep -q 'AddAzureContainerAppEnvironment("aca")' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && grep -q 'AddAzurePostgresFlexibleServer("postgres").WithPasswordAuthentication()' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && grep -q 'AddAzureSqlServer("sqlserver")' "$SYS/Shop.AppHost/StratumServices.g.cs" \
  && ! "${MSG[@]}" deploy add docker --path "$SYS" >/dev/null 2>&1 \
  && "${MSG[@]}" deploy --path "$SYS" | grep -q "Azure Container Apps" \
  && "${MSG[@]}" aspire --path "$SYS" --name Shop >/dev/null && grep -q '<StratumDeploy>azure</StratumDeploy>' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && "${MSG[@]}" deploy remove docker --path "$DSYS" >/dev/null && ! grep -q 'StratumDeploy\|Aspire.Hosting.Docker' "$DSYS/Store.AppHost/Store.AppHost.csproj" "$DSYS/Store.AppHost/StratumServices.g.cs" \
  && "${MSG[@]}" deploy add docker --path "$DSYS" >/dev/null \
  && pass "deploy: Docker Compose and Azure Container Apps as optional targets of the AppHost (Service Bus only to Azure)" || fail "deploy targets"
# On a server of yours (stratum deploy add docker --public-url): Caddy with HTTPS in front of the gateway, every other
# port only on the server, Keycloak at /auth and the backoffice's build in the gateway's image.
SRV_IP="$("${MSG[@]}" deploy url https://203.0.113.7 --path "$DSYS" 2>&1 || true)"
SRV_PORT="$("${MSG[@]}" deploy url https://shop.example.com:8443 --path "$DSYS" 2>&1 || true)"
SRV_AZ="$("${MSG[@]}" deploy url https://shop.example.com --path "$SYS" 2>&1 || true)"
SRV_OUT="$("${MSG[@]}" deploy add docker --public-url https://1-2-3-4.sslip.io --path "$DSYS" 2>&1)"
DHC="$DSYS/Store.AppHost/StratumServices.g.cs"
[[ "$SRV_IP" == *"https://203-0-113-7.sslip.io"* && "$SRV_PORT" == *"lleva puerto"* && "$SRV_AZ" == *"con Docker"* ]] \
  && [[ "$SRV_OUT" == *"servidor: https://1-2-3-4.sslip.io"*"aspire deploy"*"Store.AppHost/.deploy/secrets.json"* ]] \
  && grep -q '<StratumPublicUrl>https://1-2-3-4.sslip.io</StratumPublicUrl>' "$DSYS/Store.AppHost/Store.AppHost.csproj" \
  && grep -q '{\$STRATUM_PUBLIC_HOST} {' "$DSYS/Store.AppHost/Deploy/Caddyfile" && grep -q 'reverse_proxy {\$GATEWAY_URL}' "$DSYS/Store.AppHost/Deploy/Caddyfile" \
  && grep -q 'server = new StratumServer(builder, "https://1-2-3-4.sslip.io");' "$DHC" \
  && grep -q '.WithDashboard(dashboard => dashboard.WithHostPort(18888))' "$DHC" && grep -q '.ConfigureComposeFile(server.Lockdown);' "$DHC" \
  && grep -q 'builder.AddContainer("caddy", "caddy", "2")' "$DHC" && grep -q '.WithHttpsEndpoint(port: 443, targetPort: 443, name: "https")' "$DHC" \
  && grep -q '"KEYCLOAK_URL", systemGateway.GetEndpoint("http")' "$DHC" && ! grep -q 'serverKeycloak' "$DHC" \
  && grep -q 'systemGateway.WithEnvironment("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "true");' "$DHC" \
  && grep -q 'public void Lockdown(global::Aspire.Hosting.Docker.Resources.ComposeFile compose)' "$DHC" \
  && "${MSG[@]}" aspire --path "$DSYS" --name Store >/dev/null && grep -q '<StratumPublicUrl>https://1-2-3-4.sslip.io</StratumPublicUrl>' "$DSYS/Store.AppHost/Store.AppHost.csproj" \
  && "${MSG[@]}" deploy url none --path "$DSYS" >/dev/null && ! grep -q 'StratumPublicUrl' "$DSYS/Store.AppHost/Store.AppHost.csproj" && ! grep -q 'StratumServer' "$DHC" \
  && "${MSG[@]}" deploy url https://1-2-3-4.sslip.io --path "$DSYS" >/dev/null && grep -q 'StratumServer' "$DHC" \
  && pass "deploy on a server: Caddy (HTTPS) in front of the gateway, the other ports closed; the address is kept, changed or taken out" \
  || { echo "$SRV_IP"; echo "$SRV_PORT"; echo "$SRV_AZ"; echo "$SRV_OUT"; fail "deploy on a server"; }
# With Keycloak and the backoffice (a copy: the system above keeps its proxy gateway for the online AppHost build).
KSRV="$WORK/system-server"; rm -rf "$KSRV"; cp -r "$DSYS" "$KSRV"
"${MSG[@]}" gateway on bff --path "$KSRV" >/dev/null
"${MSG[@]}" identity keycloak --path "$KSRV" >/dev/null
"${MSG[@]}" backoffice on --path "$KSRV" >/dev/null
KHC="$KSRV/Store.AppHost/StratumServices.g.cs"
grep -q 'var serverKeycloak = builder.AddKeycloak("keycloak", adminPassword: builder.AddParameter("keycloak-admin-password", server.Secret("keycloak-admin"), secret: true))' "$KHC" \
  && grep -q '.WithRealmImport(server.Realm("Realms/store.json", "store-gateway", "store-spa", "store-scenarios"))' "$KHC" \
  && grep -q '.WithEnvironment("KC_HOSTNAME", server.Url + "/auth")' "$KHC" && grep -q '.WithEnvironment("KC_PROXY_HEADERS", "xforwarded")' "$KHC" \
  && grep -q '.WithEnvironment("Gateway__Oidc__ClientSecret", server.Secret("gateway-client"));' "$KHC" \
  && grep -q '"KEYCLOAK_URL", serverKeycloak.GetEndpoint("http")' "$KHC" \
  && grep -q 'StratumDeploy.BuildBackoffice(builder, "../Store.Backoffice");' "$KHC" && grep -q 'public static void BuildBackoffice' "$KHC" \
  && pass "deploy on a server: Keycloak at /auth with the server's realm and passwords; the backoffice built when deploying" || fail "deploy on a server with Keycloak"
# Monitoring on the server (stratum deploy monitoring on): Grafana behind Caddy at /grafana, the telemetry to its collector.
MON_NOURL="$("${MSG[@]}" deploy monitoring on --path "$SYS" 2>&1 || true)"
MON_ON="$("${MSG[@]}" deploy monitoring on --path "$DSYS" 2>&1)"
MON_LIST="$("${MSG[@]}" deploy --path "$DSYS" 2>&1)"
[[ "$MON_NOURL" == *"primero stratum deploy add docker --public-url"* && "$MON_ON" == *"Grafana en https://1-2-3-4.sslip.io/grafana"* && "$MON_LIST" == *"Monitorización: Grafana"* ]] \
  && grep -q '<StratumMonitoring>true</StratumMonitoring>' "$DSYS/Store.AppHost/Store.AppHost.csproj" \
  && grep -q 'builder.AddContainer("grafana", "grafana/otel-lgtm", "0.43.0")' "$DHC" && grep -q 'server.Collector = "http://grafana:4317";' "$DHC" \
  && grep -q '.WithEnvironment("GF_AUTH_ANONYMOUS_ENABLED", "false")' "$DHC" && grep -q '"GRAFANA_URL", grafana.GetEndpoint("http")' "$DHC" \
  && grep -q 'reverse_proxy {\$GRAFANA_URL}' "$DSYS/Store.AppHost/Deploy/Caddyfile" \
  && grep -q '"uid": "stratum-services"' "$DSYS/Store.AppHost/Deploy/grafana/dashboards/services.g.json" \
  && python3 -c "import json,sys; d=json.load(open(sys.argv[1])); sys.exit(0 if len(d['panels']) == 6 else 1)" "$DSYS/Store.AppHost/Deploy/grafana/dashboards/services.g.json" \
  && grep -q 'path: /otel-lgtm/grafana/conf/provisioning/dashboards/stratum' "$DSYS/Store.AppHost/Deploy/grafana/stratum.g.yaml" \
  && "${MSG[@]}" deploy monitoring off --path "$DSYS" >/dev/null && ! grep -q 'StratumMonitoring' "$DSYS/Store.AppHost/Store.AppHost.csproj" \
  && ! grep -q 'AddContainer("grafana"' "$DHC" && grep -q '"GRAFANA_URL", systemGateway.GetEndpoint("http")' "$DHC" \
  && "${MSG[@]}" deploy monitoring on --path "$DSYS" >/dev/null && grep -q 'AddContainer("grafana"' "$DHC" \
  && pass "deploy on a server: Grafana at /grafana (dashboards of the system, its password, no anonymous access), the services' telemetry to it" \
  || { echo "$MON_NOURL"; echo "$MON_ON"; echo "$MON_LIST"; fail "deploy on a server: monitoring"; }
"${MSG[@]}" deploy backups on --copy-to fuera:copias/store --path "$DSYS" >/dev/null   # stays on: the online AppHost build compiles it
# A Caddyfile of yours without Grafana's route: left as it is, with a note of what to add.
printf '{$STRATUM_PUBLIC_HOST} {\n\treverse_proxy {$GATEWAY_URL}\n}\n' > "$KSRV/Store.AppHost/Deploy/Caddyfile"
MON_NOTE="$("${MSG[@]}" deploy monitoring on --path "$KSRV" 2>&1)"
[[ "$MON_NOTE" == *"no tiene la ruta de Grafana"* ]] && ! grep -q 'GRAFANA_URL' "$KSRV/Store.AppHost/Deploy/Caddyfile" \
  && pass "deploy on a server: a Caddyfile of yours stays yours (a note says how to add Grafana's route)" \
  || { echo "$MON_NOTE"; fail "deploy on a server: Caddyfile of yours"; }
# The generated StratumServer and StratumDeploy, compiled and run (stand-ins for Aspire): realm, passwords, ports.
SDC="$WORK/server-deploy-check"; rm -rf "$SDC"; cp -r "$ROOT/scripts/server-deploy-check" "$SDC"
{ echo "#nullable enable"; awk '/^\/\/\/ Where "aspire publish" and "aspire deploy"/{p=1; print "/// <summary>"} p' "$KHC"; } > "$SDC/Generated.cs"
SDC_APP="$WORK/server-deploy-apphost"; rm -rf "$SDC_APP"; mkdir -p "$SDC_APP"; cp -r "$KSRV/Store.AppHost/Realms" "$SDC_APP/"
SDC_OUT="$(dotnet run --project "$SDC" -v q -- "$SDC_APP" Realms/store.json store-gateway store-spa store-scenarios 2>&1)" \
  && pass "deploy on a server: the generated helpers run (realm with the public address, passwords kept and private, only Caddy public)" \
  || { echo "$SDC_OUT"; fail "deploy on a server: the generated helpers"; }
"${MSG[@]}" events asyncapi --path "$SYS" >/dev/null
grep -q 'asyncapi: "3.1.0"' "$SYS/asyncapi.yaml" && grep -q "address: orders.order-created" "$SYS/asyncapi.yaml" \
  && grep -q "action: receive" "$SYS/asyncapi.yaml" \
  && pass "AsyncAPI 3.1 exported from the event map" || fail "AsyncAPI export"
MCP_OUT=$(printf '%s\n' \
  '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"smoke","version":"1"}}}' \
  '{"jsonrpc":"2.0","method":"notifications/initialized"}' \
  '{"jsonrpc":"2.0","id":2,"method":"tools/list"}' \
  '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"add_entity","arguments":{"service":"Orders","name":"Coupon","properties":"Code:string"}}}' \
  '{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"list_services","arguments":{}}}' \
  '{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"add_relation","arguments":{"service":"Orders","entity":"Order","property":"ParentId","target":"Order","optional":true}}}' \
  | "${MSG[@]}" mcp --path "$SYS" 2>/dev/null)
[ "$(echo "$MCP_OUT" | wc -l)" -eq 5 ] && grep -q '"protocolVersion":"2025-11-25"' <<<"$MCP_OUT" \
  && grep -q '"name":"subscribe"' <<<"$MCP_OUT" && grep -q '"name":"add_relation"' <<<"$MCP_OUT" && grep -q '"name":"scenario_run"' <<<"$MCP_OUT" && grep -q '"name":"resolve_merge"' <<<"$MCP_OUT" && grep -q '"name":"verify_generated"' <<<"$MCP_OUT" && grep -q '"name":"set_lifecycle"' <<<"$MCP_OUT" && grep -q '"name":"change_plan"' <<<"$MCP_OUT" && grep -q '"name":"set_owners"' <<<"$MCP_OUT" && grep -q '"name":"set_audit"' <<<"$MCP_OUT" \
  && [ "$(echo "$MCP_OUT" | grep -c 'no se ha escrito nada')" -eq 2 ] && ! grep -q ParentId "$SYS/orders/stratum.json" \
  && [ ! -e "$SYS/orders/src/Orders.Api/Features/Coupons" ] && grep -q '"structuredContent":{"root"' <<<"$MCP_OUT" \
  && pass "MCP server: handshake, tools, plan without writing" || fail "MCP server"
"${MSG[@]}" new Legacy -o "$SYS/legacy" --package-source "$PKGS" >/dev/null
"${MSG[@]}" aspire --path "$SYS" --name Shop >/dev/null
"${MSG[@]}" service remove "$SYS/legacy" --path "$SYS" | grep -q "No se ha tocado nada" && [[ -d "$SYS/legacy" ]] \
  && "${MSG[@]}" service remove "$SYS/legacy" --path "$SYS" --yes >/dev/null && [[ ! -d "$SYS/legacy" ]] \
  && ! grep -q "Legacy" "$SYS/Shop.AppHost/Shop.AppHost.csproj" "$SYS/Shop.AppHost/StratumServices.g.cs" "$SYS/Shop.slnx" \
  && pass "service remove: dry run first, then folder and AppHost references gone" || fail "service remove"
"${MSG[@]}" service remove "$SYS/orders" --path "$SYS" | grep -q "La base de datos orders-db (postgres) se conserva" \
  && "${MSG[@]}" service remove "$SYS/orders" --path "$SYS" --drop-database | grep -q "base de datos orders-db" \
  && [[ -d "$SYS/orders" ]] \
  && pass "service remove --drop-database: its database goes from the server's container (Docker or Podman), the rest stays" || fail "service remove --drop-database"
grep -q 'Notifications_Api' "$SYS/Shop.AppHost/StratumServices.g.cs" && grep -q 'Notifications.Api.csproj' "$SYS/Shop.AppHost/Shop.AppHost.csproj" \
  && pass "a new service is added to the AppHost" || fail "new service not added"

echo "▶ stratum adopt (a system that wasn't made with Stratum)"
OLD="$WORK/legacy-system"; ADW="$WORK/adopt-ws"; rm -rf "$OLD" "$ADW"; cp -r "$ROOT/scripts/legacy-system" "$OLD"; mkdir -p "$ADW"
AD_BEFORE="$(cd "$OLD" && find . -type f -exec cksum {} + | sort)"
AD="$("${MSG[@]}" adopt "$OLD" 2>&1 || true)"
[[ "$AD" == *"3 servicios"* && "$AD" == *"Gateway (puerta de entrada)"* && "$AD" == *"1 de tests"* ]] \
  && [[ "$AD" == *"Sales espera Currency en ProductPriceChanged, pero Catalog no lo envía"* && "$AD" == *"Sales escucha ProductRetired, pero nadie lo publica"* ]] \
  && [[ "$AD" == *"ProductsApi.cs:33"* && "$AD" == *"Clients.cs:12"* && "$AD" == *"3 de 4 "* ]] \
  && pass "adopt: reads services, API, data and events, and says what doesn't fit, with file and line" || { echo "$AD"; fail "adopt: the summary"; }
AD="$("${MSG[@]}" adopt "$OLD" --service Sales 2>&1 || true)"
[[ "$AD" == *"POST /api/Orders/{id:int}/ship"* && "$AD" == *"Catalog: HTTP GET /api/products/…"* && "$AD" == *"se identifican con int"* ]] \
  && pass "adopt: the detail of a service" || { echo "$AD"; fail "adopt: the detail"; }
"${MSG[@]}" adopt "$OLD" --save --name Store --path "$ADW" >/dev/null
AD_IN="$("${MSG[@]}" adopt "$OLD" --save --path "$OLD" 2>&1 || true)"
[[ "$AD_IN" == *"Stratum no escribe nada en él"* && "$(cd "$OLD" && find . -type f -exec cksum {} + | sort)" == "$AD_BEFORE" ]] \
  && grep -q '^\*$' "$ADW/adopted/.gitignore" && ! grep -q "not-a-secret" "$ADW/adopted/Store.json" && [[ "$("${MSG[@]}" adopt list --path "$ADW")" == *"Store  3 servicios"* ]] \
  && pass "adopt --save: it stays in Stratum's system, out of git and without passwords; nothing is written in the one that was read" || { echo "$AD_IN"; fail "adopt --save"; }
AD_MCP="$(printf '%s\n' \
  '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"smoke","version":"1"}}}' \
  '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"adopt_system","arguments":{"system":"Store"}}}' \
  '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"adopt_suggest","arguments":{"system":"Store","service":"Sales","kind":"call","name":"POST /pickups","detail":"Catalog","file":"src/Store.Sales.API/Clients.cs","line":12,"code":"http.PostAsync(invented)","why":"x"}}}' \
  '{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"adopt_suggest","arguments":{"system":"Store","service":"Sales","kind":"call","name":"POST /pickups","detail":"Catalog","file":"src/Store.Sales.API/Clients.cs","line":12,"code":"public Task Collect(int order) =>","why":"x"}}}' \
  | "${MSG[@]}" mcp --path "$ADW" 2>/dev/null)"
AD_ASK="$("${MSG[@]}" adopt show Store --path "$ADW")"
"${MSG[@]}" adopt accept Store IA-1 --path "$ADW" >/dev/null
AD_YES="$("${MSG[@]}" adopt show Store --service Sales --path "$ADW")"
"${MSG[@]}" adopt refresh Store --path "$ADW" >/dev/null
[[ "$AD_MCP" == *"no está esa línea"* && "$AD_MCP" == *"IA-1 anotada"* && "$AD_MCP" != *'settings['* && "$AD_ASK" == *"sin aceptar (1)"* && "$AD_YES" == *"POST /pickups  [lo dice la IA]"* && "$AD_YES" != *"No lo he entendido"* ]] \
  && [[ "$("${MSG[@]}" adopt show Store --service Sales --path "$ADW")" == *"[lo dice la IA]"* ]] \
  && pass "adopt with an AI: an invented line isn't accepted; a real one waits for a yes, and stays after reading again" || { echo "$AD_MCP"; echo "$AD_ASK"; echo "$AD_YES"; fail "adopt with an AI"; }
"${MSG[@]}" adopt remove Store --path "$ADW" >/dev/null; [[ ! -e "$ADW/adopted/Store.json" && -d "$OLD/src" ]] && pass "adopt remove: only the reading goes" || fail "adopt remove"

echo "▶ stratum adopt copy (a service of that system, made again with Stratum)"
CPW="$WORK/copy-ws"; rm -rf "$CPW"; mkdir -p "$CPW"
"${MSG[@]}" adopt "$OLD" --save --name Store --path "$CPW" >/dev/null
CP="$("${MSG[@]}" adopt copy Store Catalog --path "$CPW")"
[[ "$CP" == *"PUT /api/products/{id:guid}/price  →  POST /api/v1/products/{id}/change-price"* && "$CP" == *"3 hechos, 1 con la puerta hecha"* && "$CP" == *"Weight:decimal"* && "$CP" == *"CategoryId:Category"* && "$CP" == *"No se ha escrito nada"* && ! -e "$CPW/catalog" ]] \
  && pass "adopt copy: how a service would be, what changes and what's left by hand, without writing" || { echo "$CP"; fail "adopt copy: the plan"; }
"${MSG[@]}" adopt copy Store Catalog --path "$CPW" --package-source "$PKGS" --apply >/dev/null
"${MSG[@]}" adopt copy Store Sales --architecture vertical-slice --path "$CPW" --package-source "$PKGS" --apply >/dev/null
CP_T="$("${MSG[@]}" adopt tasks Store Catalog --task T1 --path "$CPW")"
"${MSG[@]}" adopt tasks Store Catalog --done T1 --path "$CPW" >/dev/null
CP_L="$("${MSG[@]}" adopt tasks Store Catalog --path "$CPW")"
CP_2="$("${MSG[@]}" adopt copy Store Catalog --path "$CPW" --apply 2>&1 || true)"
[[ "$CP_T" == *"private static async Task<IResult> ChangePrice"* && "$CP_T" == *"price > 0 ? price : throw"* && "$CP_L" == *"1 de 1 tareas hechas"* && "$CP_2" == *"ya tiene su copia en catalog"* ]] \
  && grep -q '"event": "ProductPriceChanged"' "$CPW/catalog/stratum.json" && [[ -f "$CPW/sales/src/Sales.Api/Features/Orders/OrderEndpoints.g.cs" ]] \
  && [[ "$(cd "$OLD" && find . -type f -exec cksum {} + | sort)" == "$AD_BEFORE" ]] \
  && pass "adopt copy --apply: two services, their tasks with the original code (and the rule it calls), and the original as it was" || { echo "$CP_T"; echo "$CP_L"; echo "$CP_2"; fail "adopt copy --apply"; }
"${MSG[@]}" verify --path "$CPW" >/dev/null && pass "adopt copy: the copies are services of Stratum like any other" || fail "adopt copy: verify"

echo "▶ stratum process (several steps, a time limit and what is undone; and services that sign in to read others)"
FL="$WORK/flows"; FLM="$WORK/flows-mongo"; rm -rf "$FL" "$FLM"; mkdir -p "$FL" "$FLM"
for s in "Payments $FL/payments" "Orders $FL/orders" "Tickets $FLM/tickets"; do
  "${MSG[@]}" new "${s%% *}" -o "${s#* }" --architecture clean-ddd --auth --package-source "$PKGS" >/dev/null
done
"${MSG[@]}" add entity Payment --path "$FL/payments" --props "OrderId:guid, Total:decimal" >/dev/null
"${MSG[@]}" entity operation add Payment Capture --path "$FL/payments" >/dev/null
"${MSG[@]}" entity operation add Payment Fail --params "Reason:string" --path "$FL/payments" >/dev/null
"${MSG[@]}" messaging on --broker kafka --path "$FL/payments" >/dev/null
"${MSG[@]}" events on Payment --path "$FL/payments" >/dev/null
for o in Capture Fail; do "${MSG[@]}" entity operation publish Payment $o --path "$FL/payments" >/dev/null; done
for s in "$FL/orders" "$FLM/tickets"; do
  FL_E=Order; FL_DB=postgres; [[ "$s" == */tickets ]] && { FL_E=Ticket; FL_DB=mongodb; }
  "${MSG[@]}" enum add ${FL_E}Status --values "Draft, Paid, Shipped, Cancelled" --path "$s" >/dev/null
  "${MSG[@]}" add entity $FL_E --props "Customer:string, Total:decimal, Status:${FL_E}Status" --db $FL_DB --path "$s" >/dev/null
  for o in Confirm Ship; do "${MSG[@]}" entity operation add $FL_E $o --path "$s" >/dev/null; done
  "${MSG[@]}" entity operation add $FL_E Cancel --params "Reason:string" --path "$s" >/dev/null
  "${MSG[@]}" entity lifecycle $FL_E --state Status --transition "Confirm: Draft -> Paid" --transition "Ship: Paid -> Shipped" --transition "Cancel: Draft, Paid -> Cancelled" --path "$s" >/dev/null
done
FL_ARGS=(--entity Order --step "Payment: 15m -> Cancel(Reason=Not paid in time)" --step "Delivery: 2d" --on "Payment: Payments.PaymentCaptured / Confirm -> Delivery"
  --on "Payment: Payments.PaymentFailed / Cancel(Reason=Payment: {Reason}) -> cancelled" --on "Delivery: Ship -> completed" --on "Delivery: Cancel -> cancelled")
FL_NO="$("${MSG[@]}" process set OrderFlow --path "$FL/orders" --entity Order --step "Payment: 15m -> Cancel" --on "Payment: Payments.PaymentLost -> completed" 2>&1 || true)"
FL_NO2="$("${MSG[@]}" process set OrderFlow --path "$FL/orders" --entity Order --step "Payment: 15m -> Cancel" --on "Payment: Confirm -> completed" 2>&1 || true)"
FL_SET="$("${MSG[@]}" process set OrderFlow --path "$FL/orders" "${FL_ARGS[@]}")"
FL_AGAIN="$("${MSG[@]}" process set OrderFlow --path "$FL/orders" "${FL_ARGS[@]}")"
FL_CODE="$FL/orders/src/Orders.Application/Processes/OrderFlowProcess.g.cs"
[[ "$FL_NO" == *"no publica PaymentLost"* && "$FL_NO2" == *"Cancel necesita Reason"* && "$FL_SET" == *"Cancel no se publica"* && "$FL_AGAIN" == *"Nada que cambiar"* ]] \
  && grep -q '"handler": false' "$FL/orders/stratum.json" && grep -q 'new("Payment", TimeSpan.FromSeconds(900)),   // 15m' "$FL_CODE" \
  && grep -q '("Delivery", "Ship") => "completed",' "$FL_CODE" && grep -q 'public sealed class OrderFlowOnPaymentFailed' "$FL_CODE" \
  && grep -q 'MessagingModel.ConfigureProcesses(builder);' "$FL/orders/src/Orders.Infrastructure/Persistence/MessagingConfiguration.g.cs" \
  && [[ ! -e "$FL/orders/src/Orders.Application/Events" ]] \
  && pass "process set: its steps, time limits and the handlers of its events; what's missing is said before writing" \
  || { echo "$FL_NO"; echo "$FL_NO2"; echo "$FL_SET"; echo "$FL_AGAIN"; fail "process set"; }
"${MSG[@]}" process set TicketPayment --entity Ticket --path "$FLM/tickets" --step "Payment: 1h -> Cancel(Reason=Late)" --on "Payment: Confirm -> completed" >/dev/null
"${MSG[@]}" spec --path "$FL/orders" >/dev/null
FL_OP="$("${MSG[@]}" entity operation remove Order Ship --path "$FL/orders" 2>&1 || true)"
FL_SHOW="$("${MSG[@]}" process show OrderFlow --path "$FL/orders")"
FL_RUN="$("${MSG[@]}" process running --path "$FL")"
FL_MCP="$(printf '%s\n' \
  '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"smoke","version":"1"}}}' \
  '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"set_process","arguments":{"service":"tickets","name":"TicketPayment","entity":"Ticket","steps":["Payment: 2h -> Cancel(Reason=Late)"],"moves":["Payment: Confirm -> completed"]}}}' \
  | "${MSG[@]}" mcp --path "$FLM" 2>/dev/null)"
[[ "$FL_OP" == *"la usa el proceso OrderFlow"* && "$FL_SHOW" == *"si pasan 15m: Cancel(Reason=Not paid in time) → cancelado"* && "$FL_RUN" == *"Orders  http://localhost:"* && "$FL_MCP" == *"si pasan 2h"* ]] \
  && grep -rq "## Procesos" "$FL/orders/docs" \
  && "${MSG[@]}" verify --path "$FL" >/dev/null && "${MSG[@]}" verify --path "$FLM" >/dev/null \
  && pass "process: in the specification, for the assistants, and an operation it uses can't be removed" || { echo "$FL_OP"; echo "$FL_SHOW"; echo "$FL_RUN"; echo "$FL_MCP"; fail "process: around it"; }
# A copy of a service that asks to sign in: the one that reads it has its own client in the system's Keycloak.
"${MSG[@]}" replica add "$FL/payments" Payment --fields "OrderId, Total" --path "$FL/orders" >/dev/null
"${MSG[@]}" aspire --name Flow --path "$FL" >/dev/null
"${MSG[@]}" gateway on bff --path "$FL" >/dev/null
"${MSG[@]}" identity keycloak --path "$FL" >/dev/null
"${MSG[@]}" deploy add docker --public-url https://1-2-3-4.sslip.io --path "$FL" >/dev/null
FL_AH="$FL/Flow.AppHost/StratumServices.g.cs"
grep -q '.WithEnvironment("ServiceIdentity__ClientId", "flow-service-orders")' "$FL_AH" && grep -q 'server.Secret("flow-service-orders")' "$FL_AH" \
  && ! grep -q 'flow-service-payments' "$FL_AH" && grep -q '"serviceAccountsEnabled": true' "$FL/Flow.AppHost/Realms/flow.json" \
  && grep -q 'AddHttpClient(ReplicaLoading.HttpClientName).AddServiceIdentity()' "$FL/orders/src/Orders.Api/StratumWiring.g.cs" \
  && pass "a copy of a service with sign-in: its reader has its own client in Keycloak, only for that service" || fail "services that sign in to read others"
FLC="$WORK/flows-deploy-check"; FLA="$WORK/flows-deploy-apphost"; rm -rf "$FLC" "$FLA"; cp -r "$ROOT/scripts/server-deploy-check" "$FLC"; mkdir -p "$FLA"; cp -r "$FL/Flow.AppHost/Realms" "$FLA/"
{ echo "#nullable enable"; awk '/^\/\/\/ Where "aspire publish" and "aspire deploy"/{p=1; print "/// <summary>"} p' "$FL_AH"; } > "$FLC/Generated.cs"
FL_OUT="$(dotnet run --project "$FLC" -v q -- "$FLA" Realms/flow.json flow-gateway flow-spa flow-scenarios 2>&1)" && [[ "$FL_OUT" == *"services (1)"* ]] && bash -n "$FLA/.deploy/clients.sh" \
  && pass "on the server: the services' clients with its secrets, and the script that makes them in a Keycloak already running" || { echo "$FL_OUT"; fail "on the server: the services' clients"; }

echo "▶ stratum access (who can do what: by roles, only with their own, without signing in)"
AC="$WORK/access"; rm -rf "$AC"; mkdir -p "$AC"
"${MSG[@]}" new Players -o "$AC/players" --architecture vertical-slice --auth --package-source "$PKGS" >/dev/null
"${MSG[@]}" new Bookings -o "$AC/bookings" --architecture clean-ddd --package-source "$PKGS" >/dev/null
"${MSG[@]}" add entity Player --props "Name:string, Email:string, Level:int?" --path "$AC/players" >/dev/null
"${MSG[@]}" messaging on --broker kafka --path "$AC/players" >/dev/null
"${MSG[@]}" events on Player --path "$AC/players" >/dev/null
"${MSG[@]}" add entity Court --props "Name:string" --path "$AC/bookings" >/dev/null
"${MSG[@]}" replica add "$AC/players" Player --fields Name --path "$AC/bookings" >/dev/null
"${MSG[@]}" add entity Booking --props "Reference:string, Price:decimal, CourtId:Court, PlayerId:Player" --path "$AC/bookings" >/dev/null
for o in Cancel Refund; do "${MSG[@]}" entity operation add Booking $o --path "$AC/bookings" >/dev/null; done
# Like a service from before 1.2: a CreateAuthenticatedClient of its own in ApiFactory.cs, that has to keep doing everything.
python3 - "$AC/bookings/tests/Bookings.Api.Tests/ApiFactory.cs" <<'PY'
import sys
path = sys.argv[1]
text = open(path, encoding="utf-8").read()
own = '    public HttpClient CreateAuthenticatedClient(string user = "test-user") { var client = CreateClient(); client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, user); return client; }\n\n'
open(path, "w", encoding="utf-8").write(text.replace("    protected override void ConfigureWebHost", own + "    protected override void ConfigureWebHost"))
PY
"${MSG[@]}" aspire --name Padel --path "$AC" >/dev/null
"${MSG[@]}" gateway on bff --path "$AC" >/dev/null
"${MSG[@]}" identity keycloak --path "$AC" >/dev/null
"${MSG[@]}" backoffice on --path "$AC" >/dev/null
AC_NO="$("${MSG[@]}" access set Booking read --own customer --path "$AC/bookings" 2>&1 || true)"
AC_NO2="$("${MSG[@]}" access set Booking create --public --path "$AC/bookings" 2>&1 || true)"
AC_NO3="$("${MSG[@]}" access owner Booking CourtId --path "$AC/bookings" 2>&1 || true)"
AC_OWNER="$("${MSG[@]}" access owner Booking --path "$AC/bookings")"
"${MSG[@]}" access set Booking all --roles employee --path "$AC/bookings" >/dev/null
AC_SET="$("${MSG[@]}" access set Booking read,create,Cancel --roles employee --own customer --owner PlayerId.Email --path "$AC/bookings")"
AC_AGAIN="$("${MSG[@]}" access set Booking read,create,Cancel --roles employee --own customer --path "$AC/bookings")"
"${MSG[@]}" access set Court read --public --path "$AC/bookings" >/dev/null
"${MSG[@]}" access set Court create,update,delete --roles employee --path "$AC/bookings" >/dev/null
"${MSG[@]}" access owner Player Email --path "$AC/players" >/dev/null
"${MSG[@]}" access set Player all --roles employee --path "$AC/players" >/dev/null
"${MSG[@]}" access set Player read,create,update --roles employee --own customer --path "$AC/players" >/dev/null
AC_CODE="$AC/bookings/src/Bookings.Api/Features"
[[ "$AC_NO" == *"falta decir de quién es cada Booking"* && "$AC_NO2" == *"sin iniciar sesión solo se puede leer"* && "$AC_NO3" == *"no puede decir de quién es"* && "$AC_OWNER" == *"PlayerId.Email (email)"* ]] \
  && [[ "$AC_SET" == *"La copia de Player (Players) trae ahora"* && "$AC_SET" == *"customer (solo lo suyo)"* && "$AC_SET" == *"también Price"* && "$AC_AGAIN" == *"Nada que cambiar"* ]] \
  && pass "access set: what's missing is said before writing, and the copy of another service brings the address of its person" \
  || { echo "$AC_NO"; echo "$AC_NO2"; echo "$AC_NO3"; echo "$AC_OWNER"; echo "$AC_SET"; echo "$AC_AGAIN"; fail "access set"; }
grep -q 'CanCancel { get; } = new() { All = \["employee"\], Own = \["customer"\] };' "$AC_CODE/Bookings/BookingAccess.g.cs" && grep -q 'PlayerReplicas.Where(r => r.Email.ToLower() == value)' "$AC_CODE/Bookings/BookingAccess.g.cs" \
  && grep -q '.AllowList(BookingAccess.Read, BookingAccess.Owner)' "$AC_CODE/Bookings/BookingEndpoints.g.cs" && grep -q '.AllowByDefault(BookingAccess.Update.OnlyAll())' "$AC_CODE/Bookings/BookingEndpoints.g.cs" \
  && grep -q 'Refund).WithName("RefundBooking").Allow(BookingAccess.CanRefund);' "$AC_CODE/Bookings/BookingOperationEndpoints.g.cs" \
  && grep -q 'mine.Contains(e.PlayerId)' "$AC/bookings/src/Bookings.Infrastructure/Persistence/Bookings/BookingLister.g.cs" \
  && grep -q 'Read { get; } = new() { Public = true };' "$AC_CODE/Courts/CourtAccess.g.cs" && grep -q '"auth": true' "$AC/bookings/stratum.json" \
  && grep -q 'EachOneOnlySeesTheirs' "$AC/bookings/tests/Bookings.Api.Tests/Features/BookingEndpointsTests.Access.g.cs" && grep -q 'AnyoneCanReadThem' "$AC/bookings/tests/Bookings.Api.Tests/Features/CourtEndpointsTests.Access.g.cs" \
  && pass "access: checked before each endpoint's code, in its lists too, with their tests; a public read needs no session" || fail "access: the generated code"
AC_BO="$("${MSG[@]}" access backoffice employee --path "$AC")"
AC_AUTH="$("${MSG[@]}" feature off auth --path "$AC/bookings" 2>&1 || true)"
"${MSG[@]}" entity operation remove Booking Refund --path "$AC/bookings" >/dev/null
AC_REALM="$AC/Padel.AppHost/Realms/padel.json"; AC_GW="$AC/Padel.Gateway/GatewayWiring.g.cs"
[[ "$AC_BO" == *"entra solo: employee"* && "$AC_AUTH" == *"tiene permisos"* ]] && ! grep -q 'Refund' "$AC/bookings/stratum.json" \
  && grep -q 'BackofficeRoles = \["employee"\];' "$AC_GW" && grep -q 'FrontendCookies(' "$AC_GW" && grep -q '"history": \[' "$AC/Padel.Backoffice/src/stratum/model.g.ts" \
  && { ! command -v node >/dev/null || node -e 'const r=JSON.parse(require("fs").readFileSync(process.argv[1],"utf8"));const u=Object.fromEntries(r.users.map(x=>[x.username,x.realmRoles]));const s=r.clients.find(c=>c.clientId==="padel-service-bookings");process.exit(r.roles.realm.map(x=>x.name).join()==="customer,employee"&&u.demo.includes("employee")&&!u.demo.includes("customer")&&u.customer.includes("customer")&&s.protocolMappers.some(m=>m.config["claim.name"]==="stratum_service")?0:1)' "$AC_REALM"; } \
  && pass "access: the backoffice only for its roles, the roles in Keycloak with someone to try each one, and an operation that goes takes its own" \
  || { echo "$AC_BO"; echo "$AC_AUTH"; fail "access: around the services"; }
"${MSG[@]}" aspire --name Padel --path "$AC" >/dev/null   # the backoffice's pages follow the services
"${MSG[@]}" spec --path "$AC/bookings" >/dev/null
AC_LIST="$("${MSG[@]}" access --path "$AC")"
AC_MCP="$(printf '%s\n' \
  '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"smoke","version":"1"}}}' \
  '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"set_access","arguments":{"service":"bookings","entity":"Booking","actions":"delete","roles":"admin"}}}' \
  | "${MSG[@]}" mcp --path "$AC" 2>/dev/null)"
[[ "$AC_LIST" == *"ver: cualquiera, sin iniciar sesión"* && "$AC_LIST" == *"Backoffice: employee"* && "$AC_MCP" == *"borrar: admin"* ]] && ! grep -q '"admin"' "$AC/bookings/stratum.json" \
  && grep -rq "### Permisos" "$AC/bookings/docs" && "${MSG[@]}" verify --path "$AC" >/dev/null \
  && pass "access: in the specification and for the assistants (a plan first)" || { echo "$AC_LIST"; echo "$AC_MCP"; fail "access: around it"; }

echo "▶ stratum web (the public web, designed with Lienzo; and customers that register)"
# A stand-in for Lienzo: what matters here is when Stratum asks for the code. The real one builds the web below (it needs nuget.org).
WB="$WORK/web"; WBL="$WORK/web-lienzo"; rm -rf "$WB" "$WBL"; mkdir -p "$WBL/code"; cp -r "$AC" "$WB"
printf '#!/usr/bin/env bash\nhere="$(cd "$(dirname "$0")" && pwd)"\nif [[ "$1" == --version ]]; then cat "$here/version.txt"; exit 0; fi\n[[ "$1" == --web ]] || exit 1\nif [[ "$3" == --paginas ]]; then cat "$here/pages.json"; exit 0; fi\nif [[ "$3" == --crear ]]; then cp "$4" "$here/plan.json"; cp "$here/after.json" "$here/pages.json"; exit 0; fi\n[[ "$3" == --generar ]] || exit 1\nmkdir -p "$2/Lienzo"; cp "$here"/code/* "$2/Lienzo/"; cp "$2/diseno/datos.json" "$here/last.json"\n' > "$WBL/lienzo"; chmod +x "$WBL/lienzo"
WB_HOME='{"id":"p1","nombre":"Padel","titulo":"Padel","ruta":"/","soloSesion":false,"enMenu":true,"datos":[],"avisos":["Texto de ejemplo"]}'
printf '{"version":1,"paginas":[%s]}' "$WB_HOME" > "$WBL/pages.json"
printf '{"version":1,"paginas":[%s,{"id":"p2","nombre":"Mis reservas","titulo":"Mis reservas","ruta":"/mis-reservas","soloSesion":true,"enMenu":true,"datos":[{"datos":"Bookings.Booking","uso":"lista"}],"avisos":[]}]}' "$WB_HOME" > "$WBL/after.json"
printf '<Project />\n' > "$WBL/code/Lienzo.props"; printf 'Lienzo/Arranque.cs\nLienzo/Lienzo.props\n' > "$WBL/code/archivos.txt"
printf 'namespace Padel.Web.Lienzo;\n\npublic static class Arranque\n{\n    public static WebApplicationBuilder AddLienzo(this WebApplicationBuilder builder) => builder;\n\n    public static WebApplication UseLienzo(this WebApplication app) { app.MapGet("/", () => "web"); return app; }\n}\n' > "$WBL/code/Arranque.cs"
web() { PATH="$WBL:$PATH" "${MSG[@]}" "$@" --path "$WB"; }
echo 0.2.0 > "$WBL/version.txt"; WB_NO="$(web web on 2>&1 || true)"
[[ "$WB_NO" == *"Hace falta Lienzo 0.3.0"* && ! -e "$WB/Padel.Web" ]] && ! grep -q StratumWeb "$WB/Padel.AppHost/Padel.AppHost.csproj" \
  && pass "web: without a Lienzo that can, it says what to install and nothing is written" || { echo "$WB_NO"; fail "web: without Lienzo"; }
echo 0.3.0 > "$WBL/version.txt"; WB_ON="$(web web on)"; WB_DATA="$WB/Padel.Web/diseno/datos.json"; WB_AH="$WB/Padel.AppHost/StratumServices.g.cs"
[[ "$WB_ON" == *"web Padel.Web, servida por el gateway"* && "$(web web)" == *"puede usar 3 entidad(es) de 2 servicio(s)"* ]] && [[ -f "$WB/Padel.Web/Lienzo/Arranque.cs" ]] \
  && grep -q 'WithEnvironment("Services__Bookings", bookings.GetEndpoint("http"))' "$WB_AH" && grep -q 'systemGateway.WithEnvironment("Gateway__Frontend__Url", systemWeb.GetEndpoint("http"));' "$WB_AH" \
  && grep -q 'systemWeb.WaitFor(localKeycloak)' "$WB_AH" && grep -q 'Padel.Web/Padel.Web.csproj' "$WB/Padel.slnx" \
  && { ! command -v node >/dev/null || node -e 'const d=JSON.parse(require("fs").readFileSync(process.argv[1],"utf8"));const e=Object.fromEntries(d.servicios.flatMap(s=>s.entidades.map(x=>[x.nombre,x])));const f=(x,n)=>x.campos.find(c=>c.nombre===n);process.exit(d.sesion==="gateway"&&e.Court.publica&&e.Court.roles.crear.join()==="employee"&&!e.Booking.publica&&e.Booking.roles.Cancel.join()==="employee,customer"&&e.Booking.operaciones.map(o=>o.ruta).join()==="cancel"&&f(e.Booking,"playerId").referencia==="Players.Player"&&f(e.Booking,"courtId").referencia==="Bookings.Court"&&f(e.Player,"email").deSesion==="email"&&f(e.Player,"level").tipo==="entero"?0:1)' "$WB_DATA"; } \
  && pass "web: its data say what there is and who can do what, and the gateway serves it with the rest of the system" || { echo "$WB_ON"; cat "$WB_DATA"; fail "web: on"; }
WB_NO="$(web identity registration on --role employee 2>&1 || true)"; WB_REG="$(web identity registration on)"; WB_REALM="$WB/Padel.AppHost/Realms/padel.json"
[[ "$WB_NO" == *"no se le puede dar a quien se registre"* && "$WB_REG" == *"abierto, con el rol customer"* ]] && grep -q '"registrationAllowed": true' "$WB_REALM" && grep -q '"verifyEmail": true' "$WB_REALM" \
  && grep -q 'AddContainer("mail", "axllent/mailpit"' "$WB_AH" \
  && { ! command -v node >/dev/null || node -e 'const r=JSON.parse(require("fs").readFileSync(process.argv[1],"utf8"));const d=r.roles.realm.find(x=>x.name==="default-roles-padel");process.exit(r.defaultRole.name===d.name&&d.composites.realm.includes("customer")&&!d.composites.realm.includes("employee")&&r.smtpServer.host==="mail"?0:1)' "$WB_REALM"; } \
  && pass "registration: customers make their account with a role that only sees what's theirs, once their address is checked" || { echo "$WB_NO"; echo "$WB_REG"; fail "registration"; }
"${MSG[@]}" add entity Note --props "Text:string" --path "$WB/bookings" >/dev/null; "${MSG[@]}" rule set Note.Text --max-length 1000 --path "$WB/bookings" >/dev/null; WB_NOTE="$(web aspire)"
WB_CLOSE="$(web identity registration off)"; WB_NO="$(web identity registration on 2>&1 || true)"
[[ "$WB_NOTE" == *"El registro está abierto y Bookings.Note no tiene permisos"* && "$WB_CLOSE" == *"registro de clientes cerrado"* && "$WB_NO" == *"lo que no tiene permisos: Bookings.Note"* ]] \
  && grep -q '"registrationAllowed": false' "$WB_REALM" && ! grep -q '"mail"' "$WB_AH" && ! grep -q smtpServer "$WB_REALM" && grep -q '"nombre": "Note"' "$WBL/last.json" && grep -q '"tipo": "textoLargo"' "$WB_DATA" \
  && pass "registration: not while something has no permissions; and the web's code follows the services" || { echo "$WB_NOTE"; echo "$WB_CLOSE"; echo "$WB_NO"; fail "registration with something open"; }
"${MSG[@]}" access set Note all --roles employee --path "$WB/bookings" >/dev/null; web identity registration on >/dev/null
# 1.9: the pages it needs, proposed from the permissions; Lienzo is asked for them with names in Spanish.
WB_PAGES="$(web web pages)"; WB_NO="$(web web pages add Nada 2>&1 || true)"; WB_ADD="$(web web pages add Booking --title "Reserva tu pista")"
[[ "$WB_PAGES" == *"Texto de ejemplo"*"Bookings.Court: «Pistas»"*"Bookings.Booking: «Mis reservas», «Reservar»  (cada cliente, lo suyo)"*"Players.Player: «Mis datos»"*"No se proponen"*"Bookings.Note"*"solo employee"* ]] \
  && [[ "$WB_NO" == *"No hay ninguna entidad 'Nada'"* && "$WB_ADD" == *"1 página(s) nueva(s)"*"Nombres en español para Bookings"* && "$(web web pages)" != *"Bookings.Booking:"* ]] \
  && { ! command -v node >/dev/null || node -e 'const r=f=>JSON.parse(require("fs").readFileSync(f,"utf8"));const p=r(process.argv[1]),g=p.grupos[0];const l=r(process.argv[2]).entities.find(e=>e.name==="Booking").backoffice.labels;const b=r(process.argv[3]).servicios.flatMap(s=>s.entidades).find(e=>e.nombre==="Booking");process.exit(p.inicio.titulo==="Reserva tu pista"&&p.inicio.boton==="Bookings.Booking"&&p.grupos.length===1&&g.titulo==="Mis reservas"&&g.crear==="Reservar"&&!g.cambiar&&g.operaciones.join()==="Cancel"&&g.antes==="Players.Player"&&g.ocultos.includes("createdAt")&&l.Booking==="Reserva"&&l.CourtId==="Pista"&&l.Cancel==="Cancelar"&&b.plural==="Reservas"&&b.operaciones[0].etiqueta==="Cancelar"&&b.campos.find(c=>c.nombre==="playerId").obligatorio?0:1)' "$WBL/plan.json" "$WB/bookings/stratum.json" "$WB_DATA"; } \
  && pass "web pages: proposed from who can do what, made by Lienzo, and named in Spanish" || { echo "$WB_PAGES"; echo "$WB_NO"; echo "$WB_ADD"; cat "$WBL/plan.json"; fail "web pages"; }
WB_NO="$("${MSG[@]}" backoffice entity Booking --label "Nada.Uno=Dos" --path "$WB" 2>&1 || true)"; web backoffice entity Booking --label "Cancel=Anular" >/dev/null
[[ "$WB_NO" == *"es para los valores de una enumeraci"* ]] && grep -q '"etiqueta": "Anular"' "$WB_DATA" && grep -q '"label": "Anular"' "$WB/Padel.Backoffice/src/stratum/model.g.ts" \
  && pass "web pages: an operation is called what you say, on the web and in the backoffice" || { echo "$WB_NO"; fail "labels of operations"; }
web deploy add docker --public-url https://1-2-3-4.sslip.io >/dev/null
WBC="$WORK/web-deploy-check"; WBA="$WORK/web-deploy-apphost"; rm -rf "$WBC" "$WBA"; cp -r "$ROOT/scripts/server-deploy-check" "$WBC"; mkdir -p "$WBA"; cp -r "$WB/Padel.AppHost/Realms" "$WBA/"
{ echo "#nullable enable"; awk '/^\/\/\/ Where "aspire publish" and "aspire deploy"/{p=1; print "/// <summary>"} p' "$WB_AH"; } > "$WBC/Generated.cs"
WB_OUT="$(dotnet run --project "$WBC" -v q -- "$WBA" Realms/padel.json padel-gateway padel-spa padel-scenarios 2>&1)" && [[ "$WB_OUT" == *"customers (on)"* && "$WB_OUT" == *"keeps the keys of its forms in a volume"* && "$(cat "$WBA/.deploy/registration.txt")" == "on customer" ]] && bash -n "$WBA/.deploy/clients.sh" \
  && pass "web on the server: its keys out of the container, and the registration closed until Keycloak can send emails" || { echo "$WB_OUT"; fail "web on the server"; }
web verify >/dev/null && sed -i.bak 's/"Courts"/"Pistas"/' "$WB_DATA" && rm "$WB_DATA.bak" && WB_NO="$(web verify 2>&1 || true)" && web web update >/dev/null && web verify >/dev/null \
  && [[ "$WB_NO" == *"Padel.Web/diseno/datos.json: no corresponde"* ]] && web web off >/dev/null && ! grep -q "Padel_Web" "$WB_AH" && ! grep -q "Padel.Web" "$WB/Padel.slnx" "$WB/Padel.AppHost/Padel.AppHost.csproj" && [[ -f "$WB_DATA" ]] \
  && web web on >/dev/null && grep -q "Padel_Web" "$WB_AH" \
  && pass "web: verify checks its data, off keeps your design, and on brings it back" || { echo "$WB_NO"; fail "web: verify, off and on"; }
WB_MCP="$(printf '%s\n' \
  '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"smoke","version":"1"}}}' \
  '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"set_web","arguments":{"on":false}}}' \
  '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"set_registration","arguments":{}}}' \
  '{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"web_pages","arguments":{"add":["Court"]}}}' \
  | web mcp 2>/dev/null)"
[[ "$WB_MCP" == *"Se quitaría la web"* && "$WB_MCP" == *"recibe el rol customer"* && "$WB_MCP" == *"Mis reservas"*"Se harían las páginas pedidas"* ]] && grep -q "Padel_Web" "$WB_AH" && pass "web: for the assistants, a plan first" || { echo "$WB_MCP"; fail "web: the assistants"; }

echo "▶ Teams: stratum merge (two branches changing the same system)"
MRG="$WORK/merge"; mkdir -p "$MRG"
GIT=(git -C "$MRG" -c user.email=smoke@stratum -c user.name=smoke -c init.defaultBranch=main -c core.autocrlf=false)
"${MSG[@]}" new Orders -o "$MRG/orders" --architecture clean-ddd --package-source "$PKGS" >/dev/null
"${MSG[@]}" add entity Order --path "$MRG/orders" --props "Number:string, Total:decimal" >/dev/null
"${MSG[@]}" new Catalog -o "$MRG/catalog" --package-source "$PKGS" >/dev/null
"${MSG[@]}" add entity Item --path "$MRG/catalog" --props "Name:string" >/dev/null
"${MSG[@]}" aspire --path "$MRG" --name Shop >/dev/null
"${GIT[@]}" init -q && "${GIT[@]}" add -A && "${GIT[@]}" commit -qm base
# Ana and Luis, in parallel: compatible changes to the same service (and a new service each).
ana()  { "${MSG[@]}" add entity Product --path "$1/orders" --props "Name:string, Price:decimal" >/dev/null
         "${MSG[@]}" entity update Order --path "$1/orders" --props "${2:-Number:string, Total:decimal, Notes:string?}" >/dev/null
         "${MSG[@]}" enum add OrderStatus --values "Draft, Confirmed" --path "$1/orders" >/dev/null
         "${MSG[@]}" new Payments -o "$1/payments" --package-source "$PKGS" >/dev/null
         "${MSG[@]}" aspire --path "$1" --name Shop >/dev/null; }
luis() { "${MSG[@]}" add entity Shipment --path "$1/orders" --props "Carrier:string" >/dev/null
         "${MSG[@]}" entity update Order --path "$1/orders" --props "${2:-Code:string, Total:decimal, Priority:int}" --rename Number=Code >/dev/null
         "${MSG[@]}" entity operation add Order Cancel --params "Reason:string" --path "$1/orders" >/dev/null
         "${MSG[@]}" enum add Carrier --values "Ups, Dhl" --path "$1/orders" >/dev/null
         "${MSG[@]}" new Shipping -o "$1/shipping" --package-source "$PKGS" >/dev/null
         "${MSG[@]}" aspire --path "$1" --name Shop >/dev/null; }
"${GIT[@]}" checkout -qb ana && ana "$MRG" && "${GIT[@]}" add -A && "${GIT[@]}" commit -qm ana
"${GIT[@]}" checkout -q main && "${GIT[@]}" checkout -qb luis && luis "$MRG" && "${GIT[@]}" add -A && "${GIT[@]}" commit -qm luis
"${GIT[@]}" checkout -q ana
"${GIT[@]}" merge -q luis -m "merge luis" >/dev/null 2>&1 && fail "merge: expected git conflicts"
MRG_CONFLICTS=$("${GIT[@]}" diff --name-only --diff-filter=U | wc -l)
MRG_OUT=$("${MSG[@]}" merge --path "$MRG") && MRG_CODE=0 || MRG_CODE=$?
# What both changes give applied one after the other: the merge has to be exactly that.
TRUTH="$WORK/merge-truth"; mkdir -p "$TRUTH"; "${GIT[@]}" archive main | tar -x -C "$TRUTH"
ana "$TRUTH" && luis "$TRUTH" "Code:string, Total:decimal, Notes:string?, Priority:int"
[[ $MRG_CONFLICTS -gt 10 && $MRG_CODE == 0 ]] && [[ -z "$("${GIT[@]}" diff --name-only --diff-filter=U)" ]] \
  && ! grep -rIlE '^(<<<<<<<|>>>>>>>) ' --exclude-dir=.git "$MRG" >/dev/null \
  && diff -rq -x .git "$TRUTH" "$MRG" >/dev/null \
  && grep -q "sistema regenerado con 4 servicio" <<<"$MRG_OUT" \
  && "${GIT[@]}" commit -qm "merge luis" \
  && pass "merge: $MRG_CONFLICTS files in conflict (models, generated code, AppHost, .slnx) resolved, the same as both changes one after the other" \
  || { echo "$MRG_OUT" | tail -20; diff -rq -x .git "$TRUTH" "$MRG" | head; fail "stratum merge"; }
# The same thing changed differently: it stops and says what to decide; --prefer decides.
"${GIT[@]}" checkout -qb p1 && "${MSG[@]}" entity update Product --path "$MRG/orders" --props "Name:string, Price:int" >/dev/null && "${GIT[@]}" commit -qam p1
"${GIT[@]}" checkout -q ana && "${GIT[@]}" checkout -qb p2 && "${MSG[@]}" entity update Product --path "$MRG/orders" --props "Name:string, Price:long" >/dev/null && "${GIT[@]}" commit -qam p2
"${GIT[@]}" checkout -q p1 && { "${GIT[@]}" merge -q p2 -m p2 >/dev/null 2>&1 || true; }
MRG_OUT=$("${MSG[@]}" merge --path "$MRG") && MRG_CODE=0 || MRG_CODE=$?
[[ $MRG_CODE == 1 ]] && grep -q 'entities\[Product\].properties\[Price\].type: HEAD "int" · lo que entra "long"' <<<"$MRG_OUT" \
  && [[ -n "$("${GIT[@]}" diff --name-only --diff-filter=U)" ]] \
  && "${MSG[@]}" merge --prefer theirs --path "$MRG" >/dev/null && [[ -z "$("${GIT[@]}" diff --name-only --diff-filter=U)" ]] \
  && grep -A2 '"name": "Price"' "$MRG/orders/stratum.json" | grep -q '"type": "long"' \
  && grep -q 'public long Price' "$MRG/orders/src/Orders.Domain/Products/Product.g.cs" \
  && "${GIT[@]}" commit -qm p2 \
  && pass "merge: the same property changed differently in both branches stops with what to decide; --prefer theirs decides" \
  || { echo "$MRG_OUT" | tail -12; fail "stratum merge with a model conflict"; }
"${GIT[@]}" checkout -q ana

echo "▶ stratum verify (the generated code is what the models generate)"
VF="$WORK/verify"; mkdir -p "$VF"
"${MSG[@]}" new Orders -o "$VF/orders" --architecture clean-ddd --package-source "$PKGS" >/dev/null
"${MSG[@]}" add entity Order --path "$VF/orders" --props "Number:string, Total:decimal" >/dev/null
"${MSG[@]}" new Catalog -o "$VF/catalog" --package-source "$PKGS" >/dev/null
"${MSG[@]}" add entity Item --path "$VF/catalog" --props "Name:string" >/dev/null
"${MSG[@]}" aspire --path "$VF" --name Shop >/dev/null
"${MSG[@]}" backoffice on --path "$VF" >/dev/null
VF_CLEAN=$("${MSG[@]}" verify --path "$VF") && VF_CODE=0 || VF_CODE=$?
[[ $VF_CODE == 0 && $(grep -c "✔" <<<"$VF_CLEAN") == 3 ]] \
  && grep -q "linguist-generated=true" "$VF/.gitattributes" && grep -q '^\*\.g\.cs ' "$VF/orders/.gitattributes" \
  && grep -q '"$RUNNER_TEMP/stratum/stratum" verify' "$VF/orders/.github/workflows/ci.yml" \
  && grep -q 'jq -r .stratumVersion stratum.json' "$VF/orders/.github/workflows/ci.yml" \
  && python3 -c 'import sys,yaml; yaml.safe_load(open(sys.argv[1]))' "$VF/orders/.github/workflows/ci.yml" \
  && pass "verify: a system just generated matches its models (services, AppHost, gateway, backoffice); .gitattributes folds the generated; the CI runs verify" \
  || { echo "$VF_CLEAN"; fail "stratum verify on a clean system"; }
ORDER_G="$VF/orders/src/Orders.Domain/Orders/Order.g.cs"
sed -i '0,/public /s//public \/* a mano *\/ /' "$ORDER_G"
cp "$ORDER_G" "$VF/orders/src/Orders.Domain/Orders/Old.g.cs"
python3 - "$VF/catalog/stratum.json" <<'PY'
import json, sys
d = json.load(open(sys.argv[1])); d["entities"][0]["properties"].append({"name": "Code", "type": "string"}); json.dump(d, open(sys.argv[1], "w"), indent=2)
PY
VF_OUT=$("${MSG[@]}" verify --path "$VF") && VF_CODE=0 || VF_CODE=$?
VF_FIX=$("${MSG[@]}" verify --fix --path "$VF") && VF_FIXED=0 || VF_FIXED=$?
[[ $VF_CODE == 1 && $VF_FIXED == 0 ]] \
  && grep -q "Order.g.cs: editado a mano" <<<"$VF_OUT" && grep -q "Old.g.cs: sobra" <<<"$VF_OUT" \
  && grep -q "Item.g.cs: no corresponde al modelo" <<<"$VF_OUT" && grep -q "model.g.ts: no corresponde a los servicios" <<<"$VF_OUT" \
  && [[ ! -e "$VF/orders/src/Orders.Domain/Orders/Old.g.cs" ]] && ! grep -q "a mano" "$ORDER_G" && grep -q "Code" "$VF/catalog/src/Catalog.Api/Features/Items/Item.g.cs" \
  && "${MSG[@]}" verify --path "$VF" >/dev/null \
  && pass "verify: a .g.cs edited by hand, a model changed without regenerating, what's left over and the system out of date (code 1); --fix regenerates" \
  || { echo "$VF_OUT"; echo "$VF_FIX"; fail "stratum verify finds and fixes"; }
sed -i 's/"stratumVersion": "[^"]*"/"stratumVersion": "0.1.0"/' "$VF/catalog/stratum.json"
VF_OUT=$("${MSG[@]}" verify --path "$VF/catalog") && VF_CODE=0 || VF_CODE=$?
[[ $VF_CODE == 2 ]] && grep -q "generado con Stratum 0.1.0" <<<"$VF_OUT" && grep -q "con la versión de Stratum que lo generó" <<<"$VF_OUT" \
  && pass "verify: a service of another Stratum version asks to verify it with that version (code 2: the git hooks let it pass, the CI fails)" \
  || { echo "$VF_OUT"; fail "stratum verify with another version"; }

echo "▶ Teams: owners (CODEOWNERS) and the plan of the change (stratum diff)"
PD="$WORK/plan"; mkdir -p "$PD"
PGIT=(git -C "$PD" -c user.email=smoke@stratum -c user.name=smoke -c init.defaultBranch=main -c core.autocrlf=false)
"${MSG[@]}" new Orders -o "$PD/orders" --architecture clean-ddd --package-source "$PKGS" >/dev/null
"${MSG[@]}" enum add OrderStatus --values "Draft, Confirmed, Cancelled" --path "$PD/orders" >/dev/null
"${MSG[@]}" add entity Order --path "$PD/orders" --props "Number:string, Status:OrderStatus" >/dev/null
"${MSG[@]}" entity operation add Order Confirm --path "$PD/orders" >/dev/null
"${MSG[@]}" new Catalog -o "$PD/catalog" --package-source "$PKGS" >/dev/null
"${MSG[@]}" add entity Product --path "$PD/catalog" --props "Name:string, Price:decimal, Sku:string?" >/dev/null
"${MSG[@]}" aspire --path "$PD" --name Shop >/dev/null
mkdir -p "$PD/orders/src/Orders.Infrastructure/Migrations" && echo "// snapshot" > "$PD/orders/src/Orders.Infrastructure/Migrations/OrdersDbContextModelSnapshot.cs"
echo "/docs/ @acme/docs" > "$PD/.github-CODEOWNERS.mine"
"${PGIT[@]}" init -q && "${PGIT[@]}" add -A && "${PGIT[@]}" commit -qm base && "${PGIT[@]}" checkout -qb feature
OW_SET=$("${MSG[@]}" owners set @acme/pedidos ana@acme.com --path "$PD/orders")
"${MSG[@]}" owners set @acme/plataforma --system --path "$PD" >/dev/null
mkdir -p "$PD/.github" && cat "$PD/.github-CODEOWNERS.mine" >> "$PD/.github/CODEOWNERS"
"${MSG[@]}" owners set @acme/pedidos @luis --path "$PD/orders" >/dev/null   # again: the block is rewritten, your line stays
OW_BAD=$("${MSG[@]}" owners set "no vale" --path "$PD/orders" 2>&1 || true)
OW_LIST=$("${MSG[@]}" owners --path "$PD")
"${MSG[@]}" entity update Product --path "$PD/catalog" --props "Name:string, Price:int, Stock:int" >/dev/null
"${MSG[@]}" entity update Order --path "$PD/orders" --props "Number:string, Status:OrderStatus, Notes:string?" >/dev/null
"${MSG[@]}" entity operation add Order Cancel --params "Reason:string" --path "$PD/orders" >/dev/null
"${MSG[@]}" entity lifecycle Order --state Status --transition "Confirm: Draft -> Confirmed" --transition "Cancel: Draft, Confirmed -> Cancelled" --path "$PD/orders" >/dev/null
PD_TEXT=$("${MSG[@]}" diff --base main --path "$PD")
PD_MD=$("${MSG[@]}" diff --base main --markdown --path "$PD")
"${MSG[@]}" diff --base main --fail-on-breaking --path "$PD" >/dev/null && PD_FAIL=0 || PD_FAIL=$?
echo "// migration" > "$PD/orders/src/Orders.Infrastructure/Migrations/20261213000000_Notes.cs"
PD_MIG=$("${MSG[@]}" diff --base main --path "$PD")
PD_SVC=$("${MSG[@]}" diff --base main --path "$PD/orders")
[[ "$OW_SET" == *"Responsables de Orders: @acme/pedidos ana@acme.com"* ]] && grep -q "no es un responsable válido" <<<"$OW_BAD" \
  && grep -qx "\* @acme/plataforma" "$PD/.github/CODEOWNERS" && grep -qx "/orders/ @acme/pedidos @luis" "$PD/.github/CODEOWNERS" \
  && grep -qx "/docs/ @acme/docs" "$PD/.github/CODEOWNERS" && [[ $(grep -c "stratum: responsables" "$PD/.github/CODEOWNERS") == 1 ]] \
  && grep -qx "\* @acme/pedidos @luis" "$PD/orders/.github/CODEOWNERS" && grep -q '"owners": \[' "$PD/orders/stratum.json" \
  && grep -q '"owners": \[' "$PD/stratum.workspace.json" && grep -q "Catalog (catalog): los del sistema" <<<"$OW_LIST" \
  && pass "owners: each service's and the system's in .github/CODEOWNERS (Stratum's block; your lines stay), checked" \
  || { echo "$OW_SET"; echo "$OW_LIST"; cat "$PD/.github/CODEOWNERS"; fail "stratum owners"; }
grep -q "cambia Product.Price:decimal → Price:int  (rompe la API)" <<<"$PD_TEXT" && grep -q "quita la propiedad Product.Sku  (rompe la API)" <<<"$PD_TEXT" \
  && grep -q "añade la propiedad Product.Stock:int  \[base de datos\]" <<<"$PD_TEXT" \
  && grep -q "añade la operación Order.Cancel(Reason:string)" <<<"$PD_TEXT" && grep -q "ciclo de vida de Order: Status" <<<"$PD_TEXT" \
  && grep -q "Orders: cambia la base de datos y el PR no trae migración" <<<"$PD_TEXT" && grep -q "revisan @acme/pedidos @luis" <<<"$PD_TEXT" \
  && grep -q "Catalog (catalog)  · revisan @acme/plataforma" <<<"$PD_TEXT" && [[ $PD_FAIL == 1 ]] \
  && head -1 <<<"$PD_MD" | grep -q "<!-- stratum:plan -->" && grep -q "^#### Orders (\`orders\`)" <<<"$PD_MD" && grep -q "💥 \*rompe la API\*" <<<"$PD_MD" \
  && ! grep -q "no trae migración" <<<"$PD_MIG" && grep -q "trae una migración de EF Core" <<<"$PD_MIG" \
  && grep -q "^Orders (.)" <<<"$PD_SVC" && ! grep -q Catalog <<<"$PD_SVC" \
  && pass "diff: the plan of the change against main (what breaks the API, the database without migration, who reviews; markdown for the PR)" \
  || { echo "$PD_TEXT"; echo "$PD_MIG"; echo "$PD_SVC"; fail "stratum diff"; }
grep -q 'diff --base "$BASE" --markdown' "$PD/orders/.github/workflows/ci.yml" && grep -q "pull-requests: write" "$PD/orders/.github/workflows/ci.yml" \
  && python3 -c 'import sys,yaml; d=yaml.safe_load(open(sys.argv[1])); assert d["jobs"]["plan"]["if"]' "$PD/orders/.github/workflows/ci.yml" \
  && pass "the CI comments the plan of the change on each pull request (stratum diff)" || fail "plan job in the CI"

echo "▶ Optimistic concurrency (row version, ETag, If-Match → 412)"
CC="$WORK/concurrency"; mkdir -p "$CC"
"${MSG[@]}" new Shop -o "$CC/shop" --package-source "$PKGS" >/dev/null
"${MSG[@]}" add entity Item --path "$CC/shop" --props "Name:string" --db sqlserver >/dev/null
"${MSG[@]}" new Sales -o "$CC/sales" --architecture clean-ddd --package-source "$PKGS" >/dev/null
"${MSG[@]}" add entity Sale --path "$CC/sales" --props "Number:string" >/dev/null
CC_RESERVED="$("${MSG[@]}" add entity Doc --path "$CC/shop" --props "RowVersion:int" 2>&1 || true)"
SHOP_I="$CC/shop/src/Shop.Api/Features/Items"; SALES="$CC/sales/src"
grep -q 'public byte\[\] RowVersion' "$SHOP_I/Item.g.cs" && grep -q 'RowVersion).IsRowVersion()' "$SHOP_I/ItemConfiguration.g.cs" \
  && grep -q 'public uint RowVersion { get; private set; }' "$SALES/Sales.Domain/Sales/Sale.g.cs" \
  && grep -q 'RowVersion).IsRowVersion()' "$SALES/Sales.Infrastructure/Persistence/Sales/SaleConfiguration.g.cs" \
  && grep -q 'AddEndpointFilter(Concurrency.Filter)' "$SHOP_I/ItemEndpoints.g.cs" && grep -q 'AddEndpointFilter(Concurrency.Filter)' "$SALES/Sales.Api/Features/Sales/SaleEndpoints.g.cs" \
  && grep -q 'ToDelete(db, id).ExecuteDeleteAsync' "$SHOP_I/ItemEndpoints.g.cs" && grep -q ': IRowVersioned' "$SHOP_I/ItemContracts.g.cs" \
  && grep -q 'RowVersion = entity.RowVersion,' "$SALES/Sales.Api/Features/Sales/SaleContracts.g.cs" \
  && grep -q 'RowVersion = entity.RowVersion.ToString' "$SALES/Sales.Application/Sales/SaleQueries.g.cs" \
  && grep -q 'Convert.FromHexString' "$CC/shop/src/Shop.Api/Data/RowVersions.g.cs" && grep -q 'uint.TryParse' "$SALES/Sales.Infrastructure/Persistence/RowVersions.g.cs" \
  && grep -q 'db.RowVersions.Expect(target, expected)' "$CC/shop/src/Shop.Api/Features/Concurrency.g.cs" \
  && grep -q 'ReplaceService<IModelCustomizer, SqliteModelCustomizer>' "$CC/shop/tests/Shop.Api.Tests/ApiFactory.g.cs" \
  && [[ "$CC_RESERVED" == *RowVersion* ]] && [[ ! -d "$CC/shop/src/Shop.Api/Features/Docs" ]] \
  && grep -q '"If-Match"' "$BO/src/stratum/http.g.ts" && grep -q 'status === 412' "$BO/src/stratum/ui.g.tsx" \
  && "${MSG[@]}" verify --path "$CC/shop" >/dev/null && "${MSG[@]}" verify --path "$CC/sales" >/dev/null \
  && pass "concurrency: row version (xmin / rowversion) in both architectures, ETag and If-Match in the endpoints (412), RowVersion reserved; the backoffice sends it" \
  || { echo "$CC_RESERVED"; fail "optimistic concurrency"; }

echo "▶ stratum studio"
STUDIO_PORT=5988
# A fake of Claude's API (streaming and tools, scripted by the message) for the assistant's checks.
FAKE_PORT=5995
cat > "$WORK/fake-claude.py" <<'PY'
"""A fake of Claude's Messages API (streaming + tools) for Stratum's tests. Scripted by the user's last text."""
import json, sys, re
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

LOG = sys.argv[2] if len(sys.argv) > 2 else None

def sse(events):
    out = []
    for e in events:
        out.append(f"event: {e['type']}\ndata: {json.dumps(e)}\n\n")
    return "".join(out).encode()

def text_blocks(index, text):
    ev = [{"type": "content_block_start", "index": index, "content_block": {"type": "text", "text": ""}}]
    for i in range(0, len(text), 12):
        ev.append({"type": "content_block_delta", "index": index, "delta": {"type": "text_delta", "text": text[i:i+12]}})
    ev.append({"type": "content_block_stop", "index": index})
    return ev

def tool_block(index, name, args, n):
    raw = json.dumps(args)
    ev = [{"type": "content_block_start", "index": index, "content_block": {"type": "tool_use", "id": f"toolu_{n}_{name}", "name": name, "input": {}}},
          {"type": "content_block_delta", "index": index, "delta": {"type": "input_json_delta", "partial_json": ""}}]
    for i in range(0, len(raw), 7):
        ev.append({"type": "content_block_delta", "index": index, "delta": {"type": "input_json_delta", "partial_json": raw[i:i+7]}})
    ev.append({"type": "content_block_stop", "index": index})
    return ev

class Handler(BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if LOG:
            with open(LOG, "a") as f: f.write(json.dumps({"headers": dict(self.headers), "body": body}) + "\n")
        if self.headers.get("x-api-key") != "test-key":
            self.send_response(401); self.send_header("Content-Type", "application/json"); self.end_headers()
            self.wfile.write(json.dumps({"type": "error", "error": {"type": "authentication_error", "message": "invalid x-api-key"}}).encode()); return
        last = body["messages"][-1]
        blocks = last["content"] if isinstance(last["content"], list) else [{"type": "text", "text": last["content"]}]
        events = [{"type": "message_start", "message": {"id": "msg_1", "type": "message", "role": "assistant", "model": body["model"], "content": [], "stop_reason": None, "usage": {"input_tokens": 120, "output_tokens": 1, "cache_read_input_tokens": 0}}}]
        stop = "end_turn"
        n = len(body["messages"])
        if any(b.get("type") == "tool_result" for b in blocks):
            results = [b for b in blocks if b.get("type") == "tool_result"]
            first = results[0]["content"] if isinstance(results[0]["content"], str) else json.dumps(results[0]["content"])
            summary = first.strip().splitlines()[0][:80] if first.strip() else "(vacío)"
            events += text_blocks(0, f"Hecho. **Resultado**: `{summary}`")
        else:
            text = "\n".join(b.get("text", "") for b in blocks if b.get("type") == "text")
            ask = text.split("</contexto>")[-1].split("</context>")[-1].strip().lower()
            if "servicios" in ask:
                events += text_blocks(0, "Miro los servicios del sistema.")
                events += tool_block(1, "list_services", {}, n); stop = "tool_use"
            elif "entidad" in ask:
                m = re.search(r"servicio (\w+)", ask)
                events += text_blocks(0, "Preparo el plan.")
                events += tool_block(1, "add_entity", {"service": m.group(1) if m else "orders", "name": "Invoice", "properties": "Number:string, Total:decimal"}, n); stop = "tool_use"
            elif "archivo" in ask:
                events += tool_block(0, "read_file", {"path": re.search(r"archivo (\S+)", ask).group(1)}, n); stop = "tool_use"
            elif "contexto" in ask:
                events += text_blocks(0, "Contexto recibido: " + ("SI" if "<contexto>" in text else "NO") + (" con archivo" if "```" in text else ""))
            else:
                events += text_blocks(0, "Hola, soy un **Claude simulado**.\n\n- uno\n- dos\n\n```csharp\nvar x = 1;\n```")
        events += [{"type": "message_delta", "delta": {"stop_reason": stop, "stop_sequence": None}, "usage": {"output_tokens": 42}}, {"type": "message_stop"}]
        self.send_response(200); self.send_header("Content-Type", "text/event-stream"); self.end_headers()
        self.wfile.write(sse(events))

ThreadingHTTPServer(("127.0.0.1", int(sys.argv[1])), Handler).serve_forever()
PY
python3 "$WORK/fake-claude.py" $FAKE_PORT "$WORK/fake-claude.log" >/dev/null 2>&1 &
FAKE_PID=$!
# The assistant with Copilot is checked when there's a Copilot CLI here (copilot, or STRATUM_COPILOT_CLI), with the
# same fake as its model (STRATUM_COPILOT_TEST_PROVIDER: no GitHub sign-in).
COPILOT_CLI="${STRATUM_COPILOT_CLI:-$(command -v copilot 2>/dev/null || true)}"
env -u ANTHROPIC_API_KEY ANTHROPIC_BASE_URL="http://127.0.0.1:$FAKE_PORT" \
  STRATUM_COPILOT_CLI="$COPILOT_CLI" STRATUM_COPILOT_TEST_PROVIDER="anthropic|http://127.0.0.1:$FAKE_PORT|test-key" COPILOT_HOME="$WORK/copilot-home" \
  STRATUM_HOME="$WORK/home" STRATUM_STUDIO_LANGUAGE=es "${MSG[@]}" studio --path "$SYS" --port $STUDIO_PORT --no-browser >"$WORK/studio.log" 2>&1 &
PID=$!
for _ in $(seq 1 50); do curl -sf "http://127.0.0.1:$STUDIO_PORT/" >/dev/null 2>&1 && break; sleep 0.2; done
HOME_HTML="$(curl -s "http://127.0.0.1:$STUDIO_PORT/")"
for s in Orders Billing Notifications; do
  grep -q ">$s<" <<<"$HOME_HTML" || fail "studio: $s missing on the system page"
done
pass "studio lists the services of the system"
# The layout's CSS doesn't leak into Monaco's widgets (a bare .main hid the names in the suggestions).
grep -q '\.app > \.main {' <<<"$HOME_HTML" && ! grep -qE '^\s*\.main \{' <<<"$HOME_HTML" \
  && pass "studio: the layout's styles don't reach the editor's suggestions" || fail "studio: a bare .main rule (it hides the names in the editor's suggestions)"
for p in services events stories changes spec run access web system/files system/databases templates service entities service/data service/messaging service/files service/code service/build service/spec service/remove apply; do
  [[ "$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$STUDIO_PORT/$p")" == 200 ]] || fail "studio: /$p"
done
pass "studio pages render"
CW="$(curl -s "http://127.0.0.1:$STUDIO_PORT/window/code")"
RUN_HTML="$(curl -s "http://127.0.0.1:$STUDIO_PORT/run?tab=gateway")"   # 0.84: Run in tabs; the gateway's, by link
[[ "$CW" == *'data-stratum-files'* && "$CW" == *'data-fill="true"'* && "$CW" == *'class="cw-bar"'* && "$CW" == *'data-code-window="'* && "$CW" == *'stratumCodeWindow'* && "$CW" != *'class="sidebar"'* ]] \
  || { grep -o 'data-stratum-files[^>]*\|class="cw-bar"\|class="sidebar"\|<title>[^<]*' <<<"$CW" | head -5; tail -5 "$WORK/studio.log"; fail "studio: the code window"; }
[[ "$RUN_HTML" == *'Backoffice (React '* && "$RUN_HTML" == *'Shop.Backoffice'* ]] \
  || { grep -o 'Backoffice[^<]\{0,60\}' <<<"$RUN_HTML" | head -5; fail "studio: the backoffice in Run"; }
pass "studio: the code in a window of its own (no menu) and the backoffice in Run"
# 0.84: Run and Services in tabs, the status bar of Run, the event map's table scrolling, the menu's search.
RUN_TABS="$(curl -s "http://127.0.0.1:$STUDIO_PORT/run")"; SERVICES_HTML="$(curl -s "http://127.0.0.1:$STUDIO_PORT/services")"; EVENTS_HTML="$(curl -s "http://127.0.0.1:$STUDIO_PORT/events")"
[[ "$RUN_TABS" == *'class="run-bar"'* && "$RUN_TABS" == *'role="tablist"'* && "$RUN_TABS" == *'id="tab-run"'* && "$RUN_TABS" != *'id="tab-gateway"'* \
   && "$RUN_HTML" == *'id="tab-gateway"'* && "$SERVICES_HTML" == *'id="tab-list"'* && "$EVENTS_HTML" == *'table scroll-rows'* \
   && "$HOME_HTML" == *'id="nav-search"'* && "$HOME_HTML" == *'class="group-toggle"'* ]] \
  && pass "studio: Run and Services in tabs (?tab= opens one), the event map scrolls, the menu searches and folds" \
  || fail "studio: tabs, scrolling table or menu"
for p in vs/loader.js vs/editor/editor.main.js vs/editor/editor.main.css vs/basic-languages/csharp/csharp.js worker.js; do
  [[ "$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$STUDIO_PORT/_studio/monaco/$p")" == 200 ]] || fail "studio: code editor file $p"
done
grep -q "workerMain.js" <(curl -s "http://127.0.0.1:$STUDIO_PORT/_studio/monaco/worker.js") || fail "studio: editor worker bootstrap"
[[ "$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$STUDIO_PORT/_studio/monaco/vs/nope.js")" == 404 ]] || fail "studio: unknown editor file is not 404"
pass "studio serves the code editor (Monaco, embedded)"
# IntelliSense (Roslyn, in the Studio): a small project of the system (no packages: it restores offline too). The
# requests carry no text: the file on disk is what's compiled.
CC="$SYS/code-check"; mkdir -p "$CC"
cat > "$CC/CodeCheck.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings>
    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
  </PropertyGroup>
</Project>
XML
cat > "$CC/Program.cs" <<'CS'
var order = new Order { Quantity = 2 };
var when = DateTime.Now.AddDays(order.Quantity);
Console.WriteLine(missing);

/// <summary>An order of the shop.</summary>
public sealed class Order
{
    /// <summary>How many units.</summary>
    public int Quantity { get; set; }
}
CS
code_ask() { curl -s --max-time 180 -X POST "http://127.0.0.1:$STUDIO_PORT/_studio/code/$1" -H 'Content-Type: application/json' -d "{\"file\":\"$CC/Program.cs\",\"line\":$2,\"column\":$3}"; }
CC_PROBLEMS="$(code_ask problems 1 1)"
CC_COMPLETE="$(code_ask complete 2 25)"
CC_HOVER="$(code_ask hover 1 26)"
CC_SIGNATURE="$(code_ask signature 2 33)"
# What the editor has (not saved): "order." on a line of its own, with a declaration below (it parses as a type).
CC_NEXT="$(curl -s --max-time 60 -X POST "http://127.0.0.1:$STUDIO_PORT/_studio/code/complete" -H 'Content-Type: application/json' \
  -d '{"file":"'"$CC"'/Program.cs","text":"var order = new Order { Quantity = 2 };\norder.\nvar when = DateTime.Now;\npublic sealed class Order { public int Quantity { get; set; } }","line":2,"column":7}')"
[[ "$CC_PROBLEMS" == *'"ready":true'* && "$CC_PROBLEMS" == *'"line":3,"column":19'*'"code":"CS0103"'* && "$(grep -o '"error":true' <<<"$CC_PROBLEMS" | wc -l)" -eq 1 ]] \
  && [[ "$CC_COMPLETE" == *'"label":"AddDays"'* && "$CC_COMPLETE" != *'"label":"MaxValue"'* ]] \
  && [[ "$CC_HOVER" == *'int Order.Quantity { get; set; }'* && "$CC_HOVER" == *'How many units.'* ]] \
  && [[ "$CC_SIGNATURE" == *'DateTime.AddDays(double value)'* && "$CC_NEXT" == *'"label":"Quantity"'* ]] \
  && pass "studio IntelliSense: errors while typing, members after \".\", hover with the docs, signature help" \
  || fail "studio IntelliSense: $CC_PROBLEMS | ${CC_COMPLETE:0:300} | $CC_HOVER | ${CC_SIGNATURE:0:300} | ${CC_NEXT:0:300}"
# The explorer of "Your code" (Editor/files.js + /_studio/files): the tree with Stratum's files marked, the file
# operations with their guards, and a build that tells each file's errors.
F="http://127.0.0.1:$STUDIO_PORT/_studio/files"
fpost() { curl -s --max-time 180 -X POST "$F/$1" -H 'Content-Type: application/json' -d "$2"; }
FILES_PAGE="$(curl -s "http://127.0.0.1:$STUDIO_PORT/service/files?open=orders")"
FTREE="$(curl -s "$F/tree?root=$SYS/orders")"
FPAIR="$(python3 -c 'import json,sys; d=json.load(sys.stdin); print(next(f["path"] for f in d["files"] if f["pair"]))' <<<"$FTREE" 2>/dev/null)"
[[ "$FILES_PAGE" == *'data-stratum-files data-root="'"$SYS/orders"'"'* && "$HOME_HTML" == *'<script src="/_studio/files.js">'* ]] \
  && grep -q "window.stratumFiles" <(curl -s "http://127.0.0.1:$STUDIO_PORT/_studio/files.js") \
  && [[ "$FTREE" == *'"path":"stratum.json"'*'"kind":"model"'* && "$FTREE" == *'.g.cs","length":'*'"kind":"generated"'* && -n "$FPAIR" ]] \
  && pass "studio explorer: page, script and tree (projects, Stratum's files read-only, *.g.cs paired with their half)" \
  || fail "studio explorer tree: ${FTREE:0:400} | pair=$FPAIR"
FX="src/Orders.Api/Features/Explorer"
FOLDER="$(fpost folder '{"root":"'"$SYS/orders"'","path":"'"$FX"'"}')"
FNEW="$(fpost create '{"root":"'"$SYS/orders"'","path":"'"$FX"'/PriceRules.cs","template":"Record"}')"
FDUP="$(fpost duplicate '{"root":"'"$SYS/orders"'","path":"'"$FX"'/PriceRules.cs"}')"
FREN="$(fpost rename '{"root":"'"$SYS/orders"'","path":"'"$FX"'/PriceRulesCopy.cs","newPath":"'"$FX"'/Sub/Discounts.cs"}')"
[[ "$FOLDER" == *'"path":"'"$FX"'"'* && "$FNEW" == *'namespace Orders.Api.Features.Explorer;'*'public sealed record PriceRules();'* ]] \
  && grep -q "public sealed record PriceRulesCopy();" "$SYS/orders/$FX/Sub/Discounts.cs" && [[ "$FDUP" == *PriceRulesCopy.cs* && "$FREN" == *Sub/Discounts.cs* ]] \
  && pass "studio explorer: new folder, new file from a template (namespace of its folder), duplicate, move" \
  || fail "studio explorer operations: $FOLDER | $FNEW | $FDUP | $FREN"
G_GEN="$(fpost delete '{"root":"'"$SYS/orders"'","path":"src/Orders.Api/StratumWiring.g.cs"}')"
G_MODEL="$(fpost rename '{"root":"'"$SYS/orders"'","path":"stratum.json","newPath":"x.json"}')"
G_PROJECT="$(fpost rename '{"root":"'"$SYS/orders"'","path":"src/Orders.Api","newPath":"src/Api"}')"
G_PAIR="$(fpost delete '{"root":"'"$SYS/orders"'","path":"'"$FPAIR"'"}')"
G_OUT="$(fpost delete '{"root":"'"$SYS/orders"'","path":"../billing/stratum.json"}')"
G_ROOT="$(fpost delete '{"root":"'"$WORK"'","path":"x"}')"
G_ORIGIN="$(curl -s -o /dev/null -w '%{http_code}' -X POST "$F/delete" -H 'Content-Type: application/json' -H 'Origin: http://evil.example' -d '{"root":"'"$SYS/orders"'","path":"'"$FX"'"}')"
[[ "$G_GEN" == *'es de Stratum'* && "$G_MODEL" == *'es el modelo del servicio'* && "$G_PROJECT" == *'tiene archivos de Stratum'* \
   && "$G_PAIR" == *'es tu mitad de'* && "$G_OUT" == *'fuera de la carpeta'* && "$G_ROOT" == *'no es del sistema'* && "$G_ORIGIN" == 403 ]] \
  && [[ -f "$SYS/orders/src/Orders.Api/StratumWiring.g.cs" && -f "$SYS/orders/$FPAIR" && -d "$SYS/orders/$FX" ]] \
  && pass "studio explorer guards: Stratum's files, the model, projects, a generated class's half, outside the folder, other sites" \
  || fail "studio explorer guards: $G_GEN | $G_MODEL | $G_PROJECT | $G_PAIR | $G_OUT | $G_ROOT | $G_ORIGIN"
FDEL="$(fpost delete '{"root":"'"$SYS/orders"'","path":"'"$FX"'"}')"
FBUILD="$(fpost build '{"root":"'"$CC"'"}')"
FISSUES="$(curl -s "$F/issues?root=$CC")"
[[ "$FDEL" == *'"path"'* && ! -e "$SYS/orders/$FX" ]] \
  && [[ "$FBUILD" == *'"ok":false'* && "$FBUILD" == *'"file":"Program.cs","line":3'*'"code":"CS0103"'* && "$FISSUES" == *'"code":"CS0103"'* ]] \
  && pass "studio explorer: delete a folder; build tells each file's errors (and keeps them for the page)" \
  || fail "studio explorer delete/build: $FDEL | ${FBUILD:0:500} | ${FISSUES:0:200}"
rm -rf "$CC"
RUN_HTML="$(curl -s "http://127.0.0.1:$STUDIO_PORT/run?tab=gateway")"   # 0.84: the cache server and the gateway, in their tab
[[ "$RUN_HTML" == *'Servidor de cach'*'Valkey'*'arranca en un contenedor para'*'Orders'* ]] \
  && pass "studio: the system's cache server (Redis, Valkey or Garnet) and who uses it" || fail "studio: cache server"
[[ "$RUN_HTML" == *'Gateway (BFF)'* && "$RUN_HTML" == *'/api/v1/orders'* && "$RUN_HTML" == *'Shop.Gateway'* ]] \
  && pass "studio: gateway section (mode and routes)" || fail "studio: gateway section"
[[ "$RUN_HTML" == *'Sin migraciones:'*'Orders'*'crea antes su migración'* ]] \
  && pass "studio: run warns about services without migrations (and creates their Initial first)" || fail "studio: no-migrations warning"
ENT="$(curl -s "http://127.0.0.1:$STUDIO_PORT/entities?open=orders&dialog=property:Total")"
ENUM_DLG="$(curl -s "http://127.0.0.1:$STUDIO_PORT/entities?open=orders&dialog=enum")"
[[ "$ENT" == *'class="modal-backdrop"'* && "$ENT" == *'Propiedad Total'* && "$ENT" == *'Guardar y cerrar'* && "$ENUM_DLG" == *'Nuevo enumerado'* ]] \
  && pass "studio entity dialogs: property and enumeration open in floating windows" || fail "studio: entity dialogs"
WORKER_ENT="$(curl -s "http://127.0.0.1:$STUDIO_PORT/entities?open=mailer")"
WORKER_GEN="$(curl -s "http://127.0.0.1:$STUDIO_PORT/service?open=mailer")"
SERVICES_HTML="$(curl -s "http://127.0.0.1:$STUDIO_PORT/services")"
[[ "$WORKER_ENT" == *'es un worker'* && "$WORKER_GEN" == *'Tareas programadas'* && "$WORKER_GEN" == *'value="SendDigest"'* \
   && "$WORKER_GEN" != *'OpenAPI + Scalar'* && "$SERVICES_HTML" == *'>Worker<'* ]] \
  && pass "studio: the worker (no entities, its scheduled jobs, no API features)" || fail "studio: worker"
D="http://127.0.0.1:$STUDIO_PORT/designer"
grep -q "Diseñador de eventos" <(curl -s "$D") && grep -q '"name":"Billing"' <(curl -s "$D/api/model") \
  && pass "events designer: page and model" || fail "designer page/model"
CONNECT='{"changes":[{"kind":"connect","publisher":"Billing","entity":"Invoice","event":"Created","consumer":"Orders"}],"layout":{"orders":{"x":40,"y":40},"billing":{"x":480,"y":40}}}'
BEFORE="$(cat "$SYS/billing/stratum.json")"
PREVIEW="$(curl -s -X POST "$D/api/preview" -H 'Content-Type: application/json' -d "$CONNECT")"
[[ "$PREVIEW" == *'"saved":false'* && "$PREVIEW" == *"Mensajería activada en Billing"* && "$(cat "$SYS/billing/stratum.json")" == "$BEFORE" ]] \
  && pass "designer preview: plan for both services, nothing written" || fail "designer preview: $PREVIEW"
SAVED="$(curl -s -X POST "$D/api/save" -H 'Content-Type: application/json' -d "$CONNECT")"
[[ "$SAVED" == *'"saved":true'* ]] && grep -q '"publishedEvents"' "$SYS/billing/stratum.json" \
  && grep -q 'record InvoiceCreated' "$SYS/billing/src/Billing.Application/IntegrationEvents/InvoiceIntegrationEvents.g.cs" \
  && ! grep -q 'record InvoiceUpdated' "$SYS/billing/src/Billing.Application/IntegrationEvents/InvoiceIntegrationEvents.g.cs" \
  && grep -q '"service": "Billing"' "$SYS/orders/stratum.json" && [[ -f "$SYS/stratum.designer.json" ]] \
  && pass "designer save: publishes only Invoice.Created, Orders subscribes, layout kept" || fail "designer save: $SAVED"
DISCONNECT='{"changes":[{"kind":"disconnect","publisher":"Billing","entity":"Invoice","event":"Created","consumer":"Orders"},{"kind":"connect","publisher":"Orders","entity":"Order","event":"Created","consumer":"Orders"}]}'
[[ "$(curl -s -X POST "$D/api/save" -H 'Content-Type: application/json' -d "$DISCONNECT")" == *'"saved":false'* ]] \
  && grep -q '"service": "Billing"' "$SYS/orders/stratum.json" \
  && pass "designer: a batch with an error writes nothing" || fail "designer error batch"
curl -s -X POST "$D/api/save" -H 'Content-Type: application/json' -d '{"changes":[{"kind":"disconnect","publisher":"Billing","entity":"Invoice","event":"Created","consumer":"Orders"}]}' >/dev/null
! grep -q '"service": "Billing"' "$SYS/orders/stratum.json" && pass "designer: disconnect removes the subscription" || fail "designer disconnect"
curl -s -X POST "$D/api/save" -H 'Content-Type: application/json' -d '{"changes":[],"layout":{}}' >/dev/null
grep -q '"layout":{}' <(curl -s "$D/api/model") && pass "designer: a canvas left empty stays empty" || fail "designer empty canvas"
EVENTS_HTML="$(curl -s "http://127.0.0.1:$STUDIO_PORT/events")"
[[ "$(grep -o 'class="ev-mini' <<<"$EVENTS_HTML" | wc -l)" -ge 3 && "$EVENTS_HTML" == *'orders.order-created'* && "$EVENTS_HTML" == *'href="/designer"'* ]] \
  && pass "studio event map: compact summary of services and events, link to the designer" || fail "studio: event map"
ED="http://127.0.0.1:$STUDIO_PORT/entity-designer"
RELATE='{"service":"orders","changes":[{"kind":"entity","entity":"Customer","properties":"Name:string"},{"kind":"relation","entity":"Order","property":"CustomerId","target":"Customer","optional":true,"onDelete":"setNull"}],"layout":{"Customer":{"x":40,"y":300}}}'
ED_PREVIEW="$(curl -s -X POST "$ED/api/preview" -H 'Content-Type: application/json' -d "$RELATE")"
ED_SAVED="$(curl -s -X POST "$ED/api/save" -H 'Content-Type: application/json' -d "$RELATE")"
grep -q "ador de entidades" <(curl -s "$ED?service=orders") && grep -q '"name":"Order"' <(curl -s "$ED/api/model?service=orders") \
  && [[ "$ED_PREVIEW" == *'"saved":false'* && "$ED_SAVED" == *'"saved":true'* && "$ED_SAVED" == *'"needsMigration":true'* ]] \
  && grep -q 'OnDelete(DeleteBehavior.SetNull)' "$SYS/orders/src/Orders.Api/Features/Orders/OrderConfiguration.g.cs" \
  && grep -q '"Customer"' "$SYS/stratum.designer.json" \
  && pass "entity designer: page, model, preview and save (new entity + optional relation, set null)" || fail "entity designer: $ED_SAVED"
# Positions and view are saved as they change (no "Save"): the positions in the system, the view per person.
curl -s -o /dev/null -X POST "$D/api/layout" -H 'Content-Type: application/json' -d '{"layout":{"orders":{"x":321,"y":45}},"view":{"x":-120,"y":30,"z":0.75}}'
curl -s -o /dev/null -X POST "$ED/api/layout" -H 'Content-Type: application/json' -d '{"service":"orders","layout":{"Order":{"x":640,"y":80}},"view":{"x":15,"y":-60,"z":1.5}}'
D_MODEL="$(curl -s "$D/api/model")"; ED_MODEL="$(curl -s "$ED/api/model?service=orders")"
[[ "$D_MODEL" == *'"orders":{"x":321,"y":45}'* && "$D_MODEL" == *'"view":{"x":-120,"y":30,"z":0.75}'* \
   && "$ED_MODEL" == *'"Order":{"x":640,"y":80}'* && "$ED_MODEL" == *'"view":{"x":15,"y":-60,"z":1.5}'* ]] \
  && grep -q '"entities:orders"' "$WORK/home/designer-views.json" && ! grep -q '"view"\|"z"' "$SYS/stratum.designer.json" \
  && grep -q 'restoreView(model.view)' <(curl -s "$D") && grep -q 'restoreView(model.view)' <(curl -s "$ED?service=orders") \
  && pass "designers: positions (system) and pan/zoom (per person) saved as they change, restored on open" || fail "designers layout/view: $D_MODEL"
TRACES="$(curl -s "http://127.0.0.1:$STUDIO_PORT/traces/api/report?minutes=15")"
grep -q "Trazas de eventos" <(curl -s "http://127.0.0.1:$STUDIO_PORT/traces") \
  && [[ "$TRACES" == *'"name":"Orders"'* && "$TRACES" == *'"state":"offline"'* && "$TRACES" == *'"events":[]'* && "$TRACES" == *'"dashboard":"http://localhost:'* ]] \
  && pass "event traces: window and report (services not running: offline, no events)" || fail "event traces: $TRACES"
# Scenarios (stratum scenario + /_studio/scenarios): written against the model, run against a running system (here a
# stand-in, scripts/fake-system.py, on the services' Development ports) with each step's result and a JUnit report.
port_of() { grep -o '"applicationUrl": "http://localhost:[0-9]*' "$1"/src/*.Api/Properties/launchSettings.json | head -1 | grep -o '[0-9]*$'; }
mkdir -p "$SYS/scenarios"
cat > "$SYS/scenarios/pedido-creado.scenario.json" <<'JSON'
{
  "name": "Pedido creado",
  "steps": [
    { "request": "POST orders /api/v1/orders", "body": { "number": "A-{{$run}}", "total": 12.5 }, "expect": 201, "capture": { "orderId": "$.id" } },
    { "event": "orders.order-created", "payload": { "id": "{{orderId}}" }, "handledBy": ["notifications"], "within": "5s" },
    { "request": "GET orders /api/v1/orders/{{orderId}}", "expect": 200, "response": { "total": 12.5 } }
  ]
}
JSON
cat > "$SYS/scenarios/fallos.scenario.json" <<'JSON'
{ "name": "Fallos", "steps": [ { "publish": "orders.order-created", "payload": { "id": "{{$guid}}", "number": "boom" } }, { "event": "orders.order-created", "handledBy": ["notifications"], "within": "4s" } ] }
JSON
SC_CHECK="$("${MSG[@]}" scenario check --path "$SYS" 2>&1)" && SC_CHECK_OK=yes || SC_CHECK_OK=no
echo '{ "name": "Mal", "steps": [ { "request": "POST nadie /x" }, { "event": "orders.order-created", "handledBy": ["billing"] }, { "wait": "x" } ] }' > "$SYS/scenarios/mal.scenario.json"
SC_BAD="$("${MSG[@]}" scenario check mal --path "$SYS" 2>&1)" && SC_BAD_CODE=0 || SC_BAD_CODE=$?
rm "$SYS/scenarios/mal.scenario.json"
SC_NEW="$("${MSG[@]}" scenario new "Pedido nuevo" --path "$SYS" 2>&1 || true)"
[[ $SC_CHECK_OK == yes && $SC_BAD_CODE == 1 && "$SC_BAD" == *"paso 1: No hay ningún servicio 'nadie'"* && "$SC_BAD" == *"paso 2: billing no escucha orders.order-created"* \
   && "$SC_BAD" == *'paso 3: "wait" es una pausa'* && -f "$SYS/scenarios/pedido-nuevo.scenario.json" && "$SC_NEW" == *"stratum scenario run pedido-nuevo"* ]] \
  && grep -q '"request": "POST orders /api/v1/orders"' "$SYS/scenarios/pedido-nuevo.scenario.json" \
  && pass "scenario: new (a first request of the system) and check against the model (step-numbered problems)" \
  || { echo "$SC_CHECK"; echo "$SC_BAD"; echo "$SC_NEW"; fail "scenario new / check"; }
rm "$SYS/scenarios/pedido-nuevo.scenario.json"
ORDERS_PORT="$(port_of "$SYS/orders")"; NOTIF_PORT="$(port_of "$SYS/notifications")"
python3 "$ROOT/scripts/fake-system.py" --publish "Orders:$ORDERS_PORT:orders.order-created:OrderCreated:/api/v1/orders" \
  --listen "Notifications:$NOTIF_PORT" --dead-letter Notifications >"$WORK/fake-system.log" 2>&1 &
FAKE_SYSTEM=$!
for _ in $(seq 1 50); do grep -q ready "$WORK/fake-system.log" 2>/dev/null && break; sleep 0.1; done
SC_RUN="$("${MSG[@]}" scenario run --report "$WORK/scenarios.xml" --path "$SYS" 2>&1)" && SC_RUN_CODE=0 || SC_RUN_CODE=$?
[[ $SC_RUN_CODE == 1 && "$SC_RUN" == *"✔ 1. POST orders /api/v1/orders"*"201 Created"* && "$SC_RUN" == *"procesado por Notifications"* \
   && "$SC_RUN" == *"✔ 3. GET orders /api/v1/orders/{{orderId}}"* && "$SC_RUN" == *"Notifications no pudo procesarlo (falló 3 veces → dead-letter)"* \
   && "$SC_RUN" == *"✕ 1 de 2 escenario(s) fallan."* ]] \
  && grep -q '<testsuite name="stratum scenarios" tests="2" failures="1"' "$WORK/scenarios.xml" \
  && pass "scenario run: request → event handled → request (variables, trace id), a dead-letter fails it, JUnit report" \
  || { echo "$SC_RUN"; fail "scenario run"; }
SCN="http://127.0.0.1:$STUDIO_PORT/_studio/scenarios"
SC_LIST="$(curl -s "$SCN/list")"
SC_SCHEMA="$(curl -s "$SCN/schema")"
SC_STREAM="$(curl -s -N --max-time 60 -X POST "$SCN/run" -H 'Content-Type: application/json' -d '{"ids":["pedido-creado"]}')"
SC_EVENT_MID="$(curl -s "http://127.0.0.1:$STUDIO_PORT/traces/api/report?minutes=15" | grep -o '"messageId":"[0-9a-f-]*","topic":"orders.order-created"' | head -1 | cut -d'"' -f4)"
SC_FROM="$(curl -s -X POST "$SCN/from-trace" -H 'Content-Type: application/json' -d "{\"name\":\"Desde la traza\",\"messageId\":\"$SC_EVENT_MID\"}")"
[[ "$SC_LIST" == *'"id":"pedido-creado"'* && "$SC_LIST" == *'"scenariosClient":true'* && "$SC_LIST" == *'"mine"'* \
   && "$SC_SCHEMA" == *'"orders.order-created"'* && "$SC_SCHEMA" == *'"defaultSnippets"'* \
   && "$SC_STREAM" == *'{"type":"start","id":"pedido-creado"'* && "$SC_STREAM" == *'"status":"ok"'* && "$SC_STREAM" == *'{"type":"end","ok":true,"total":1,"failed":0}'* \
   && "$SC_FROM" == *'"id":"desde-la-traza"'* ]] \
  && grep -q '"publish": "orders.order-created"' "$SYS/scenarios/desde-la-traza.scenario.json" && grep -q '"notifications"' "$SYS/scenarios/desde-la-traza.scenario.json" \
  && [[ "$(curl -s -o /dev/null -w '%{http_code}' -X POST "$SCN/run" -H 'Origin: http://evil.example' -H 'Content-Type: application/json' -d '{}')" == 403 ]] \
  && grep -q 'data-stratum-scenarios' <(curl -s "http://127.0.0.1:$STUDIO_PORT/system/scenarios") \
  && grep -q "window.stratumScenarios" <(curl -s "http://127.0.0.1:$STUDIO_PORT/_studio/scenarios.js") \
  && grep -q 'id="as-scenario"' <(curl -s "http://127.0.0.1:$STUDIO_PORT/traces") \
  && pass "studio scenarios: list, schema of the system, run with live progress (NDJSON), save a chain of the traces as one" \
  || { echo "$SC_LIST" | head -c 600; echo; echo "$SC_STREAM" | tail -3; echo "$SC_FROM"; fail "studio scenarios"; }
kill $FAKE_SYSTEM 2>/dev/null || true
rm -rf "$SYS/scenarios"
if [[ $ONLINE == 1 ]]; then
  [[ "$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$STUDIO_PORT/_framework/blazor.web.js")" == 200 ]] \
    && pass "studio serves blazor.web.js (interactive UI)" || fail "studio: blazor.web.js missing"
else
  echo "  – blazor.web.js check skipped (source-built SDKs don't ship Blazor's JavaScript)"
fi
# The assistant (side panel, Claude): settings, a turn with a tool, a plan that only the person applies.
AS="http://127.0.0.1:$STUDIO_PORT/_studio/assistant"
as_chat() { curl -s -N --max-time 60 -X POST "$AS/chat" -H 'Content-Type: application/json' -d "{\"conversation\":\"smoke\",\"message\":\"$1\"}"; }
AS_STATUS="$(curl -s "$AS/status")"
AS_NOKEY="$(as_chat "hola")"
curl -s -o /dev/null -X POST "$AS/settings" -H 'Content-Type: application/json' -d '{"apiKey":"test-key","model":"claude-sonnet-5-5"}'
AS_SAVED="$(curl -s "$AS/status")"
AS_HELLO="$(as_chat "hola")"
AS_TOOLS="$(as_chat "¿qué servicios hay?")"
AS_PLAN="$(as_chat "añade una entidad al servicio orders")"
AS_PLAN_ID="$(grep -o '"type":"plan","id":"[0-9a-f]*"' <<<"$AS_PLAN" | grep -o '[0-9a-f]\{32\}')"
grep -q '"Invoice"' "$SYS/orders/stratum.json" && AS_BEFORE=yes || AS_BEFORE=no
AS_APPLY="$(curl -s -X POST "$AS/apply" -H 'Content-Type: application/json' -d "{\"conversation\":\"smoke\",\"plan\":\"$AS_PLAN_ID\"}")"
grep -q '"Invoice"' "$SYS/orders/stratum.json" && AS_AFTER=yes || AS_AFTER=no
AS_AGAIN="$(curl -s -X POST "$AS/apply" -H 'Content-Type: application/json' -d "{\"conversation\":\"smoke\",\"plan\":\"$AS_PLAN_ID\"}")"
AS_FOREIGN="$(curl -s -o /dev/null -w '%{http_code}' -X POST "$AS/chat" -H 'Content-Type: application/json' -H 'Origin: http://evil.example' -d '{"conversation":"x","message":"hola"}')"
[[ "$AS_STATUS" == *'"configured":false'* && "$AS_NOKEY" == *'"settings":true'* ]] \
  && [[ "$AS_SAVED" == *'"configured":true'* && "$AS_SAVED" == *'"keySource":"saved"'* ]] && ! grep -q 'test-key' "$WORK/home/assistant.json" \
  && [[ "$AS_HELLO" == *'Claude si'* && "$AS_HELLO" == *'"type":"usage"'* && "$AS_HELLO" == *'"type":"done"'* ]] \
  && [[ "$AS_TOOLS" == *'"name":"list_services","title":"Servicios del sistema","status":"done"'* && "$AS_TOOLS" == *'Hecho.'* ]] \
  && [[ -n "$AS_PLAN_ID" && "$AS_BEFORE" == no && "$AS_APPLY" == *'"ok":true'* && "$AS_AFTER" == yes && "$AS_AGAIN" == *'"ok":false'* ]] \
  && [[ "$AS_FOREIGN" == 403 ]] \
  && grep -q '"anthropic-version": "2023-06-01"' "$WORK/fake-claude.log" && ! grep -q '"apply"' <(tail -1 "$WORK/fake-claude.log" | python3 -c 'import json,sys; print(json.dumps([t for t in json.loads(sys.stdin.read())["body"]["tools"] if t["name"]=="add_entity"]))') \
  && pass "studio assistant: key kept encrypted, streamed answers, tools, plans applied only by the person, other sites refused" \
  || fail "studio assistant: $AS_STATUS | $AS_NOKEY | $AS_SAVED | ${AS_TOOLS:0:400} | ${AS_PLAN:0:400} | $AS_APPLY | $AS_AGAIN | $AS_FOREIGN"
"${MSG[@]}" entity remove Invoice --path "$SYS/orders" --delete-own-files >/dev/null
# The same assistant with GitHub Copilot (its SDK driving the Copilot CLI): the setting, and a turn when there's a CLI.
CP_BAD="$(curl -s -o /dev/null -w '%{http_code}' -X POST "$AS/settings" -H 'Content-Type: application/json' -d '{"provider":"gemini"}')"
curl -s -o /dev/null -X POST "$AS/settings" -H 'Content-Type: application/json' -d '{"provider":"copilot","model":"test-model"}'
CP_STATUS="$(curl -s "$AS/status")"
CP_INFO="$(curl -s --max-time 90 "$AS/copilot")"
cp_chat() { curl -s -N --max-time 120 -X POST "$AS/chat" -H 'Content-Type: application/json' -d "{\"conversation\":\"smoke-copilot\",\"message\":\"$1\"}"; }
if [[ -n "$COPILOT_CLI" ]]; then
  CP_TOOLS="$(cp_chat "¿qué servicios hay?")"
  CP_PLAN="$(cp_chat "añade una entidad al servicio orders")"
  CP_FOREIGN_TOOLS="$(tail -1 "$WORK/fake-claude.log" | python3 -c 'import json,sys; names=[t["name"] for t in json.loads(sys.stdin.read())["body"]["tools"]]; print(",".join(n for n in names if n in ("bash","powershell","edit","create","view","str_replace_editor","web_fetch")) or "none")')"
  [[ "$CP_BAD" == 400 && "$CP_STATUS" == *'"provider":"copilot"'*'"model":"test-model"'* && "$CP_INFO" == *'"available":true'*'"signedIn":true'* ]] \
    && [[ "$CP_TOOLS" == *'"name":"list_services","title":"Servicios del sistema","status":"done"'* && "$CP_TOOLS" == *'Hecho.'* && "$CP_TOOLS" == *'"provider":"copilot"'* ]] \
    && [[ "$CP_PLAN" == *'"type":"plan"'* && "$CP_FOREIGN_TOOLS" == none ]] && ! grep -q '"Invoice"' "$SYS/orders/stratum.json" \
    && pass "studio assistant with Copilot: the Copilot CLI through its SDK, only Stratum's tools, plans the person applies" \
    || fail "studio assistant with Copilot: $CP_BAD | $CP_STATUS | $CP_INFO | ${CP_TOOLS:0:400} | ${CP_PLAN:0:300} | $CP_FOREIGN_TOOLS"
else
  [[ "$CP_BAD" == 400 && "$CP_STATUS" == *'"provider":"copilot"'* && "$CP_INFO" == *'"available":'* ]] \
    && pass "studio assistant with Copilot: the setting and the CLI's status (no Copilot CLI here: its turn isn't checked)" \
    || fail "studio assistant with Copilot (no CLI): $CP_BAD | $CP_STATUS | $CP_INFO"
fi
curl -s -o /dev/null -X POST "$AS/settings" -H 'Content-Type: application/json' -d '{"provider":"claude"}'
kill "$FAKE_PID" 2>/dev/null || true; FAKE_PID=""
kill "$PID"; wait "$PID" 2>/dev/null || true; PID=""
# The same Studio in English.
STRATUM_HOME="$WORK/home" STRATUM_STUDIO_LANGUAGE=en "${MSG[@]}" studio --path "$SYS" --port $STUDIO_PORT --no-browser >"$WORK/studio-en.log" 2>&1 &
PID=$!
for _ in $(seq 1 150); do curl -sf "http://127.0.0.1:$STUDIO_PORT/" 2>/dev/null | grep -q 'lang="en"' && break; sleep 0.2; done
EN_HOME="$(curl -s "http://127.0.0.1:$STUDIO_PORT/")"
EN_DIALOG="$(curl -s "http://127.0.0.1:$STUDIO_PORT/entities?open=orders&dialog=enum")"
[[ "$EN_HOME" == *"System overview"* && "$EN_HOME" == *'lang="en"'* && "$EN_DIALOG" == *"New enumeration"*"Add value"* ]] \
  && grep -q "Event designer" <(curl -s "http://127.0.0.1:$STUDIO_PORT/designer") \
  && ! grep -q "Resumen del sistema" <<<"$EN_HOME" \
  && pass "studio in English (pages, dialogs and the events designer)" || fail "studio: English"
# The designers' scripts are valid JavaScript in English too (an apostrophe in a quoted text broke the events designer).
if command -v node >/dev/null; then
  JS_BAD=""
  for page in designer "entity-designer?service=orders" traces ""; do   # "": the home page (the assistant's panel)
    curl -s "http://127.0.0.1:$STUDIO_PORT/$page" | python3 -c 'import re,sys; print(re.findall(r"<script>(.*?)</script>", sys.stdin.read(), re.S)[-1])' >"$WORK/page.js"
    node --check "$WORK/page.js" 2>/dev/null || JS_BAD="$JS_BAD $page"
  done
  [[ -z "$JS_BAD" ]] && pass "studio in English: the designers' scripts parse" || fail "studio in English: script errors in$JS_BAD"
fi
# 0.93: stratum ps shows the Studio, an MCP server ends with its input, and a killed Studio isn't shown any more.
PS_ON="$(STRATUM_HOME="$WORK/home" "${MSG[@]}" ps)"
STRATUM_HOME="$WORK/home" timeout 20 "${MSG[@]}" mcp --path "$SYS" </dev/null >/dev/null 2>&1 && MCP_CODE=0 || MCP_CODE=$?
kill "$PID"; wait "$PID" 2>/dev/null || true; PID=""
PS_OFF="$(STRATUM_HOME="$WORK/home" "${MSG[@]}" ps)"
[[ "$PS_ON" == *"Studio (http://localhost:$STUDIO_PORT)"* && "$MCP_CODE" == 0 && "$PS_OFF" == *"nada en marcha"* ]] \
  && pass "stratum ps: what is running; the MCP server ends when its input is closed; nothing is left after closing the Studio" \
  || fail "stratum ps: $PS_ON | mcp $MCP_CODE | $PS_OFF"
# The Studio used with the mouse, in a real browser (scripts/studio-clicks.mjs). In CI it can't be skipped.
clicks_skipped() { [[ -z "${CI:-}" ]] && echo "  – studio with clicks: skipped ($1)" || fail "studio with clicks: $1"; }
if [[ $ONLINE == 0 ]]; then
  echo "  – studio with clicks: skipped (needs nuget.org and npm)"
elif ! command -v node >/dev/null || ! command -v npm >/dev/null; then
  clicks_skipped "it needs Node.js 22+"
else
  CK="$WORK/clicks"; mkdir -p "$CK"
  (cd "$CK" && npm init -y >/dev/null && npm install --no-audit --no-fund playwright-core@1 >"$WORK/npm.log" 2>&1) || { tail -20 "$WORK/npm.log"; fail "npm install playwright-core"; }
  cp -r "$ROOT/scripts/studio-clicks.mjs" "$ROOT/scripts/legacy-system" "$CK/"
  CK_CODE=0
  STRATUM="$ROOT/src/Stratum.Cli/bin/Release/net10.0/stratum.dll" PACKAGES="$PKGS" BROWSER="${E2E_BROWSER:-}" node "$CK/studio-clicks.mjs" || CK_CODE=$?
  case $CK_CODE in
    0) pass "studio with clicks: pages, design forms, change mode, code editor, and closing it leaves nothing running" ;;
    3) clicks_skipped "no Chrome, Edge or Chromium; E2E_BROWSER=<executable>" ;;
    *) fail "studio with clicks (screenshots in ${TMPDIR:-/tmp}/stratum-studio-clicks)" ;;
  esac
fi

echo "▶ Full services (need nuget.org)"
if [[ $ONLINE == 1 ]]; then
  for s in full auth regen clean features imported oldnames team/services/orders system/mailer; do
    dotnet build "$WORK/$s" -c Release -v q -nologo >/dev/null && pass "$s builds"
    dotnet test  "$WORK/$s" -c Release --no-build -v q -nologo >/dev/null && pass "$s tests pass"
  done
  dotnet build "$SYS/Shop.AppHost" -c Release -v q -nologo >/dev/null && pass "Aspire AppHost builds (deploys to Azure)"
  # 1.0: what stratum eject left is an ordinary system: it builds and its tests pass without a package of Stratum.
  for s in sales notices; do
    dotnet build "$EJO/$s" -c Release -v q -nologo >/dev/null && pass "ejected: $s builds" || fail "ejected: $s doesn't build"
    dotnet test  "$EJO/$s" -c Release --no-build -v q -nologo >/dev/null && pass "ejected: $s tests pass" || fail "ejected: $s tests"
  done
  for s in orders shipping; do
    dotnet build "$SHOPO/$s" -c Release -v q -nologo >/dev/null && dotnet test "$SHOPO/$s" -c Release --no-build -v q -nologo >/dev/null \
      && pass "example: $s builds and its tests pass" || fail "example: $s"
  done
  for p in "$EJO"/*.AppHost "$EJO"/*.Gateway; do
    dotnet build "$p" -c Release -v q -nologo >/dev/null && pass "ejected: $(basename "$p") builds" || fail "ejected: $(basename "$p") doesn't build"
  done
  "${MSG[@]}" monolith on --path "$SYS" >/dev/null
  dotnet build "$SYS/Shop.AppHost" -c Release -v q -nologo >/dev/null && pass "Aspire AppHost builds as a modular monolith (the gateway with every service inside)"
  "${MSG[@]}" monolith off --path "$SYS" >/dev/null
  dotnet build "$DSYS/Store.AppHost" -c Release -v q -nologo >/dev/null && pass "Aspire AppHost builds (deploys with Docker Compose)"
  dotnet build "$MRG/orders" -c Release -v q -nologo >/dev/null && dotnet build "$MRG/Shop.AppHost" -c Release -v q -nologo >/dev/null \
    && pass "merge: the merged service and AppHost build" || fail "merge: the merged system doesn't build"
  # Migrations on both branches: stratum merge remakes the model snapshot from the merged model (dotnet ef).
  if dotnet tool install dotnet-ef --version "10.*" --tool-path "$WORK/tools" >/dev/null 2>&1; then
    EFM="$WORK/merge-ef"; mkdir -p "$EFM"
    EGIT=(git -C "$EFM" -c user.email=smoke@stratum -c user.name=smoke -c init.defaultBranch=main -c core.autocrlf=false)
    # "dotnet ef" reads the project before building it: restore first (NETSDK1004 without project.assets.json).
    ef() { (cd "$EFM/orders" && dotnet restore src/Orders.Api -nologo -v q && PATH="$WORK/tools:$PATH" dotnet ef "$@" --project src/Orders.Infrastructure --startup-project src/Orders.Api >"$WORK/ef.log" 2>&1) \
      || { tail -20 "$WORK/ef.log"; return 1; }; }
    "${MSG[@]}" new Orders -o "$EFM/orders" --architecture clean-ddd --package-source "$PKGS" >/dev/null
    "${MSG[@]}" add entity Order --path "$EFM/orders" --props "Number:string, Total:decimal" >/dev/null
    ef migrations add Initial && "${EGIT[@]}" init -q && "${EGIT[@]}" add -A && "${EGIT[@]}" commit -qm base
    "${EGIT[@]}" checkout -qb a
    "${MSG[@]}" entity update Order --path "$EFM/orders" --props "Number:string, Total:decimal, Notes:string?" >/dev/null
    "${MSG[@]}" add entity Product --path "$EFM/orders" --props "Name:string" >/dev/null
    ef migrations add AddProduct && "${EGIT[@]}" add -A && "${EGIT[@]}" commit -qm a
    "${EGIT[@]}" checkout -q main && "${EGIT[@]}" checkout -qb b
    "${MSG[@]}" entity update Order --path "$EFM/orders" --props "Number:string, Total:decimal, Priority:int" >/dev/null
    "${MSG[@]}" add entity Shipment --path "$EFM/orders" --props "Carrier:string" >/dev/null
    ef migrations add AddShipment && "${EGIT[@]}" add -A && "${EGIT[@]}" commit -qm b
    "${EGIT[@]}" checkout -q a && { "${EGIT[@]}" merge -q b -m b >/dev/null 2>&1 || true; }
    EF_SNAPSHOT=$("${EGIT[@]}" diff --name-only --diff-filter=U | grep -c ModelSnapshot || true)
    EF_OUT=$(PATH="$WORK/tools:$PATH" "${MSG[@]}" merge --path "$EFM") && EF_CODE=0 || EF_CODE=$?
    [[ $EF_CODE == 0 && -z "$("${EGIT[@]}" diff --name-only --diff-filter=U)" ]] \
      && [[ $(ls "$EFM/orders/src/Orders.Infrastructure/Migrations" | grep -c -E '_(Initial|AddProduct|AddShipment)\.cs$') == 3 ]] \
      && ! ls "$EFM/orders/src/Orders.Infrastructure/Migrations" | grep -q StratumMerge \
      && ef migrations has-pending-model-changes \
      && pass "merge: migrations on both branches ($EF_SNAPSHOT snapshot in conflict): the snapshot follows the merged model, both migrations stay, nothing pending" \
      || { echo "$EF_OUT" | tail -12; fail "stratum merge with migrations"; }
  else
    echo "  – merge with migrations skipped (dotnet-ef couldn't be installed)"
  fi
  # 1.6: processes between services, and a copy that signs in to be read, compiled and tested (one with MongoDB).
  for s in "$FL/orders" "$FL/payments" "$FLM/tickets"; do quiet dotnet test "$s" -c Release -v q -nologo && pass "process: $(basename "$s") builds and its tests pass" || fail "process: $(basename "$s") (1.6)"; done
  dotnet build "$FL/Flow.AppHost" -c Release -v q -nologo >/dev/null && pass "process: its AppHost builds, with the services' own clients" || fail "process: the AppHost (1.6)"
  # 1.7: the permissions, compiled and tested in both architectures, with their gateway.
  for s in bookings players; do quiet dotnet test "$AC/$s" -c Release -v q -nologo && pass "access: $s builds and its tests pass" || fail "access: $s (1.7)"; done
  dotnet build "$AC/Padel.Gateway" -c Release -v q -nologo >/dev/null && pass "access: its gateway builds" || fail "access: the gateway (1.7)"
  # 1.8: the web in its AppHost (with the server's part), and its code written by the real Lienzo.
  dotnet build "$WB/Padel.AppHost" -c Release -v q -nologo >/dev/null && pass "web: its AppHost builds, ready for the server" || fail "web: the AppHost (1.8)"
  if dotnet tool install Lienzo.Cli --version 0.3.0 --tool-path "$WORK/lienzo-real" >/dev/null 2>&1; then
    PATH="$WORK/lienzo-real:$PATH" "${MSG[@]}" web update --path "$WB" >/dev/null && PATH="$WORK/lienzo-real:$PATH" "${MSG[@]}" web pages add --path "$WB" >/dev/null && [[ -f "$WB/Padel.Web/Lienzo/Paginas/MisReservasPagina.razor" ]] && dotnet build "$WB/Padel.Web" -c Release -v q -nologo >/dev/null \
      && pass "web: the pages Lienzo makes from the permissions of the services build" || fail "web: with Lienzo (1.9)"
  else
    echo "  – web with the real Lienzo skipped (Lienzo.Cli 0.3.0 isn't on nuget.org)"
  fi
  # 1.5: the copies of a system that already existed, compiled and tested (one has a data called From).
  for s in catalog sales; do quiet dotnet test "$CPW/$s" -c Release -v q -nologo && pass "adopt copy: $s builds and its tests pass" || fail "adopt copy: $s (1.5)"; done
  # 1.3: the rules over a copy, compiled and tested in both architectures.
  for s in orders shop; do quiet dotnet test "$RQ/$s" -c Release -v q -nologo && pass "rules over a copy: $s builds and its tests pass" || fail "rules over a copy: $s (1.3)"; done
  # 1.2: with the sign-in on, a test of yours without a user fails with its own reason; with one, everything passes.
  NW_RED="$("${MSG[@]}" check --test --path "$NW" || true)"
  sed -i.bak 's/factory.CreateClient()/factory.CreateAuthenticatedClient()/' "$NW_T/Changes/MineTests.cs" && rm "$NW_T/Changes/MineTests.cs.bak"
  NW_GREEN="$("${MSG[@]}" check --test --path "$NW" || true)"
  [[ "$NW_RED" == *"MineTests.Mine · Assert.Equal() Failure"*"Expected: OK · Actual: Unauthorized"* && "$NW_GREEN" == *"Todo compila y sus tests pasan"* ]] \
    && pass "tests: each one that fails says its own reason; with the sign-in on, the generated tests pass" \
    || { echo "$NW_RED"; echo "$NW_GREEN"; fail "the tests with the sign-in on (1.2)"; }
  # 1.1: services with MongoDB, built and running against a real one (needs Docker and Node.js: it says so when they aren't there).
  if [[ "${STRATUM_SKIP_E2E:-0}" != 1 ]] && command -v node >/dev/null; then
    node "$ROOT/scripts/mongodb-test.mjs" --stratum "$ROOT/src/Stratum.Cli/bin/Release/net10.0/stratum.dll" --packages "$PKGS" && pass "MongoDB: see the list above" || fail "MongoDB with a real server (1.1)"
  else
    echo "  – MongoDB with a real server skipped (it needs Node.js 22+)"
  fi
  if [[ "${STRATUM_SKIP_E2E:-0}" == 1 ]]; then
    echo "  – end to end skipped (STRATUM_SKIP_E2E=1)"
  else
    bash "$ROOT/scripts/e2e-test.sh" --stratum "$ROOT/src/Stratum.Cli/bin/Release/net10.0/stratum.dll" --packages "$PKGS"
  fi
else
  echo "  – nuget.org not reachable: skipped (run this script on your machine)"
fi

echo "✅ Smoke test OK"
