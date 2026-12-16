#!/usr/bin/env bash

set -euo pipefail

BASE_URL="${HONUA_SERVER_BASE_URL:-http://localhost:5000}"
ADMIN_API_KEY="${HONUA_ADMIN_API_KEY:-ci-admin-password}"
SERVICE_ID="${HONUA_SDK_SERVICE_ID:-test_service}"
LAYER_ID="${HONUA_SDK_LAYER_ID:-0}"
JS_DIR="${HONUA_SDK_JS_DIR:-sdk/honua-sdk-js}"
PYTHON_DIR="${HONUA_SDK_PYTHON_DIR:-sdk/honua-sdk-python}"
DOTNET_DIR="${HONUA_SDK_DOTNET_DIR:-sdk/honua-sdk-dotnet}"
PORTAL_COMPAT_ENABLED="${HONUA_SDK_PORTAL_COMPAT_ENABLED:-false}"
PORTAL_USERNAME="${HONUA_SDK_PORTAL_USERNAME:-admin}"
PORTAL_PASSWORD="${HONUA_SDK_PORTAL_PASSWORD:-$ADMIN_API_KEY}"

ROOT_DIR="$(pwd)"
RESULTS_DIR="${SDK_COMPATIBILITY_RESULTS_DIR:-$ROOT_DIR/results}"
JS_MIGRATION_RESULTS_DIR="$RESULTS_DIR/sdk-js"
PYTHON_MIGRATION_RESULTS_DIR="$RESULTS_DIR/sdk-python"
DOTNET_MIGRATION_RESULTS_DIR="$RESULTS_DIR/sdk-dotnet"
MIGRATION_EVIDENCE_FILE="$RESULTS_DIR/migration-automation.json"
MIGRATION_SERVER_BASE_URL="${HONUA_SDK_MIGRATION_SERVER_BASE_URL:-http://localhost:5001}"
MIGRATION_GEOSERVER_URL="${HONUA_SDK_MIGRATION_GEOSERVER_URL:-http://127.0.0.1:5011/geoserver/rest}"
MIGRATION_GEOSERVER_FIXTURE="${HONUA_SDK_MIGRATION_GEOSERVER_FIXTURE:-tests/dotnet/Honua.Db.Postgres.Tests/Features/Import/Fixtures/GeoServer/CatalogApplySlice.json}"
# The JS GSR import surface must reach Completed, so its source layer must be
# one a single-layer import can migrate at full fidelity. ServiceRequest layer 0
# declares a composite relationship, which single-layer import deliberately
# reports as NeedsReview since #4834 (#4864). Wildfire layer 0 has the same
# point/Web Mercator/attachments shape and declares no relationships.
MIGRATION_ARCGIS_SERVICE_URL="${HONUA_SDK_MIGRATION_ARCGIS_SERVICE_URL:-https://sampleserver6.arcgisonline.com/arcgis/rest/services/Wildfire/FeatureServer}"
MIGRATION_AUTOMATION_REQUIRED="${HONUA_SDK_MIGRATION_AUTOMATION_REQUIRED:-true}"
MIGRATION_SERVER_IMAGE="${HONUA_SDK_MIGRATION_SERVER_IMAGE:-}"
COMPAT_SERVER_LABEL="${HONUA_SDK_COMPAT_SERVER_LABEL:-unknown-server}"
COMPAT_SDK_LABEL="${HONUA_SDK_COMPAT_SDK_LABEL:-unknown-sdk}"

OWNED_SERVER="${HONUA_SDK_OWNED_SERVER_SCRIPT:-$ROOT_DIR/scripts/ci/owned-server.py}"
if [[ "$MIGRATION_AUTOMATION_REQUIRED" == "true" ]]; then
    if [[ -z "${HONUA_SDK_MIGRATION_SERVER_BASE_URL:-}" ]]; then
        MIGRATION_SERVER_BASE_URL="http://127.0.0.1:$(python3 "$OWNED_SERVER" port --variable HONUA_SDK_MIGRATION_SERVER_PORT --ci-default 5001)"
    fi
    if [[ -z "${HONUA_SDK_MIGRATION_GEOSERVER_URL:-}" ]]; then
        MIGRATION_GEOSERVER_URL="http://127.0.0.1:$(python3 "$OWNED_SERVER" port --variable HONUA_SDK_MIGRATION_GEOSERVER_PORT --ci-default 5011)/geoserver/rest"
    fi
    MIGRATION_GRPC_PORT="$(python3 "$OWNED_SERVER" port --variable HONUA_SDK_MIGRATION_GRPC_PORT --ci-default 5002)"
else
    MIGRATION_GRPC_PORT="${HONUA_SDK_MIGRATION_GRPC_PORT:-5002}"
fi

cleanup_pids=()
cleanup_containers=()

section() {
    printf '\n== %s ==\n' "$1"
}

require_dir() {
    local dir="$1"
    local name="$2"

    if [[ ! -d "$dir" ]]; then
        echo "Missing $name checkout at $dir" >&2
        exit 1
    fi
}

url_port() {
    python - "$1" <<'PY'
import sys
from urllib.parse import urlsplit

url = urlsplit(sys.argv[1])
if url.port is not None:
    print(url.port)
elif url.scheme == "https":
    print(443)
else:
    print(80)
PY
}

is_external_fixture_url() {
    python - "$1" <<'PYTHON'
import sys
from urllib.parse import urlsplit
url = urlsplit(sys.argv[1])
sys.exit(0 if url.scheme == "https" or url.hostname not in {"localhost", "127.0.0.1", "::1"} else 1)
PYTHON
}

cleanup() {
    local pid
    local container

    for container in "${cleanup_containers[@]}"; do
        docker rm -f "$container" >/dev/null 2>&1 || true
    done

    for pid in "${cleanup_pids[@]}"; do
        if kill -0 "$pid" >/dev/null 2>&1; then
            kill "$pid" >/dev/null 2>&1 || true
            wait "$pid" >/dev/null 2>&1 || true
        fi
    done
}

trap cleanup EXIT

start_geoserver_fixture() {
    local fixture_path="$MIGRATION_GEOSERVER_FIXTURE"
    local fixture_port
    local log_path="$RESULTS_DIR/geoserver-fixture.log"

    if [[ "$fixture_path" != /* ]]; then
        fixture_path="$ROOT_DIR/$fixture_path"
    fi

    if [[ "${HONUA_SDK_GEOSERVER_EXTERNAL:-false}" == true ]] || is_external_fixture_url "$MIGRATION_GEOSERVER_URL"; then
        curl -fsS --max-time 5 "$MIGRATION_GEOSERVER_URL/about/version.xml" >/dev/null
        return
    fi

    fixture_port="$(url_port "$MIGRATION_GEOSERVER_URL")"

    if [[ ! -f "$fixture_path" ]]; then
        echo "Missing GeoServer migration fixture at $fixture_path" >&2
        exit 1
    fi

    python - "$fixture_path" "$fixture_port" > "$log_path" 2>&1 <<'PY' &
import json
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlsplit

fixture_path = sys.argv[1]
port = int(sys.argv[2])

with open(fixture_path, "r", encoding="utf-8") as handle:
    responses = json.load(handle)["responses"]


class FixtureHandler(BaseHTTPRequestHandler):
    def do_GET(self) -> None:
        path = urlsplit(self.path).path
        if path not in responses:
            self.send_response(404)
            self.send_header("Content-Type", "text/plain; charset=utf-8")
            self.end_headers()
            self.wfile.write(f"No fixture response for {path}\n".encode("utf-8"))
            return

        value = responses[path]
        if isinstance(value, str):
            payload = value.encode("utf-8")
            content_type = "application/xml; charset=utf-8" if path.endswith(".xml") else "text/plain; charset=utf-8"
        else:
            payload = json.dumps(value, separators=(",", ":")).encode("utf-8")
            content_type = "application/json; charset=utf-8"

        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def log_message(self, fmt: str, *args: object) -> None:
        sys.stdout.write((fmt % args) + "\n")
        sys.stdout.flush()


ThreadingHTTPServer(("127.0.0.1", port), FixtureHandler).serve_forever()
PY
    local fixture_pid=$!
    cleanup_pids+=("$fixture_pid")
    if ! python3 "$OWNED_SERVER" wait --pid "$fixture_pid" \
        --url "$MIGRATION_GEOSERVER_URL/about/version.xml" --timeout "${HONUA_SDK_FIXTURE_READY_SECONDS:-20}"; then
        tail -n 80 "$log_path" >&2
        exit 1
    fi
}

start_migration_honua_server() {
    local log_path="$RESULTS_DIR/honua-server-sdk-migration.log"
    local migration_container=""
    if [[ "${HONUA_SDK_MIGRATION_EXTERNAL:-false}" == true ]] || is_external_fixture_url "$MIGRATION_SERVER_BASE_URL"; then
        curl -fsS --max-time 5 "$MIGRATION_SERVER_BASE_URL/healthz/ready" >/dev/null
        return
    fi


    if [[ -n "$MIGRATION_SERVER_IMAGE" ]]; then
        case "$MIGRATION_SERVER_IMAGE" in
            *@sha256:*) ;;
            *) echo "Migration server image must be immutable: $MIGRATION_SERVER_IMAGE" >&2; exit 2 ;;
        esac
        migration_container="$(docker create --rm --network host \
            --volume "$ROOT_DIR/src/Honua.Server/appsettings.Test.json:/app/appsettings.Test.json:ro" \
            --env "ConnectionStrings__DefaultConnection=Host=localhost;Database=honua_test;Username=honua;Password=honua" \
            --env "ASPNETCORE_URLS=$MIGRATION_SERVER_BASE_URL" \
            --env "Kestrel__Endpoints__Http__Url=$MIGRATION_SERVER_BASE_URL" \
            --env "Kestrel__Endpoints__Grpc__Url=http://127.0.0.1:$MIGRATION_GRPC_PORT" \
            --env "ASPNETCORE_ENVIRONMENT=Test" \
            --env "HONUA_REGISTER_TEST_INFRASTRUCTURE=true" \
            --env "HONUA_TEST_ALLOW_UNSAFE_GEOSERVER_URLS=true" \
            --env "HONUA_ADMIN_PASSWORD=$ADMIN_API_KEY" \
            --env "Licensing__DevGrantEdition=Enterprise" \
            "$MIGRATION_SERVER_IMAGE")"
        cleanup_containers+=("$migration_container")
        docker start --attach "$migration_container" > "$log_path" 2>&1 &
    else
        ConnectionStrings__DefaultConnection="Host=localhost;Database=honua_test;Username=honua;Password=honua" \
        ASPNETCORE_URLS="$MIGRATION_SERVER_BASE_URL" \
        Kestrel__Endpoints__Http__Url="$MIGRATION_SERVER_BASE_URL" \
        Kestrel__Endpoints__Grpc__Url="http://127.0.0.1:$MIGRATION_GRPC_PORT" \
        ASPNETCORE_ENVIRONMENT="Test" \
        HONUA_REGISTER_TEST_INFRASTRUCTURE="true" \
        HONUA_TEST_ALLOW_UNSAFE_GEOSERVER_URLS="true" \
        HONUA_ADMIN_PASSWORD="$ADMIN_API_KEY" \
        Licensing__DevGrantEdition="Enterprise" \
        dotnet run --project src/Honua.Server --configuration Release --no-build --no-launch-profile \
            > "$log_path" 2>&1 &
    fi
    local server_pid=$!
    cleanup_pids+=("$server_pid")
    local ownership=(--pid "$server_pid")
    if [[ -n "$migration_container" ]]; then
        ownership+=(--container "$migration_container")
    fi
    if ! python3 "$OWNED_SERVER" wait "${ownership[@]}" \
        --url "$MIGRATION_SERVER_BASE_URL/healthz/ready" --timeout "${HONUA_SDK_FIXTURE_READY_SECONDS:-80}"; then
        tail -n 80 "$log_path" >&2
        exit 1
    fi
}

write_migration_automation_summary() {
    local python_surfaces="$PYTHON_MIGRATION_RESULTS_DIR/migration-surfaces.json"
    local dotnet_surfaces="$DOTNET_MIGRATION_RESULTS_DIR/migration-surfaces.json"

    jq -n '
      [
        { surface: "migration-scan", status: "unsupported", passed: false, linked_ticket: "honua-sdk-python#49", reason: "Python SDK has no public admin migration source scan wrapper yet." },
        { surface: "arcgis-import", status: "unsupported", passed: false, linked_ticket: "honua-sdk-python#49", reason: "Python SDK has no public ArcGIS import start/poll wrapper yet." },
        { surface: "geoserver-dry-run", status: "unsupported", passed: false, linked_ticket: "honua-sdk-python#49", reason: "Python SDK has no public GeoServer dry-run start/poll wrapper yet." },
        { surface: "migration-evidence", status: "unsupported", passed: false, linked_ticket: "honua-sdk-python#49", reason: "Python SDK has no public migration artifact bundle model/API yet." }
      ]
    ' > "$python_surfaces"

    jq -n \
      --slurpfile scan "$DOTNET_MIGRATION_RESULTS_DIR/migration-scan.json" \
      '[
        {
          surface: "migration-scan",
          status: "supported",
          passed: true,
          linked_ticket: "honua-sdk-dotnet#134",
          artifact: {
            kind: "scan",
            source_kind: ($scan[0].sourceKind // "geoserver-rest"),
            artifact_path: "results/sdk-dotnet/migration-scan.json",
            resource_count: ($scan[0].summary.resourceCount // 0)
          }
        },
        { surface: "arcgis-import", status: "unsupported", passed: false, linked_ticket: "honua-sdk-dotnet#134", reason: ".NET SDK has no public ArcGIS import start/poll wrapper yet." },
        { surface: "geoserver-dry-run", status: "unsupported", passed: false, linked_ticket: "honua-sdk-dotnet#134", reason: ".NET SDK has no public GeoServer dry-run start/poll wrapper yet." },
        { surface: "migration-evidence", status: "unsupported", passed: false, linked_ticket: "honua-sdk-dotnet#134", reason: ".NET SDK has migration artifact models but no public artifactSet=all scan/evidence bundle API yet." }
      ]' > "$dotnet_surfaces"

    jq -n \
      --slurpfile js "$JS_MIGRATION_RESULTS_DIR/migration-surfaces.json" \
      --slurpfile python "$python_surfaces" \
      --slurpfile dotnet "$dotnet_surfaces" \
      '{
        migration_automation: {
          required: true,
          status: "supported",
          passed: true,
          reason: "Implemented SDK-backed migration smoke surfaces passed; remaining unsupported entries are explicit per-SDK API gaps."
        },
        migration_automation_by_sdk: {
          js: $js[0],
          python: $python[0],
          dotnet: $dotnet[0]
        }
      }' > "$MIGRATION_EVIDENCE_FILE"
}

write_migration_automation_not_applicable_summary() {
    local reason="Migration automation is additive and is not claimed by ${COMPAT_SERVER_LABEL} x ${COMPAT_SDK_LABEL}."

    jq -n --arg reason "$reason" '
      def surface($name; $ticket):
        {
          surface: $name,
          status: "not-applicable",
          passed: true,
          linked_ticket: $ticket,
          reason: $reason
        };
      {
        migration_automation: {
          required: false,
          status: "not-applicable",
          passed: true,
          reason: $reason
        },
        migration_automation_by_sdk: {
          js: [
            surface("migration-scan"; "honua-sdk-js#105"),
            surface("arcgis-import"; "honua-sdk-js#105"),
            surface("geoserver-dry-run"; "honua-sdk-js#105"),
            surface("migration-evidence"; "honua-sdk-js#105")
          ],
          python: [
            surface("migration-scan"; "honua-sdk-python#49"),
            surface("arcgis-import"; "honua-sdk-python#49"),
            surface("geoserver-dry-run"; "honua-sdk-python#49"),
            surface("migration-evidence"; "honua-sdk-python#49")
          ],
          dotnet: [
            surface("migration-scan"; "honua-sdk-dotnet#134"),
            surface("arcgis-import"; "honua-sdk-dotnet#134"),
            surface("geoserver-dry-run"; "honua-sdk-dotnet#134"),
            surface("migration-evidence"; "honua-sdk-dotnet#134")
          ]
        }
      }
    ' > "$MIGRATION_EVIDENCE_FILE"
}

mkdir -p \
    "$RESULTS_DIR" \
    "$JS_MIGRATION_RESULTS_DIR" \
    "$PYTHON_MIGRATION_RESULTS_DIR" \
    "$DOTNET_MIGRATION_RESULTS_DIR"

if [[ "${SDK_COMPATIBILITY_CLASSIFY_ONLY:-false}" == "true" ]]; then
    if [[ "$MIGRATION_AUTOMATION_REQUIRED" == "true" ]]; then
        echo "Current capability cells must execute migration automation; classify-only is invalid." >&2
        exit 3
    fi
    write_migration_automation_not_applicable_summary
    exit 0
fi

section "Honua Server readiness"
curl -fsS "$BASE_URL/healthz/ready" >/dev/null

section "SDK migration fixture readiness"
if [[ "$MIGRATION_AUTOMATION_REQUIRED" == "true" ]]; then
    start_geoserver_fixture
    start_migration_honua_server
else
    write_migration_automation_not_applicable_summary
    printf 'Migration automation not applicable for %s x %s.\n' "$COMPAT_SERVER_LABEL" "$COMPAT_SDK_LABEL"
fi

section "JavaScript SDK live compatibility"
require_dir "$JS_DIR" "honua-sdk-js"
(
    cd "$JS_DIR"
    npm ci
    npm run build --silent
    if [[ -f "./packages/sdk/dist/index.js" && -f "./packages/sdk/dist/admin/index.js" ]]; then
    HONUA_SERVER_BASE_URL="$BASE_URL" \
    HONUA_ADMIN_API_KEY="$ADMIN_API_KEY" \
    HONUA_SDK_SERVICE_ID="$SERVICE_ID" \
    HONUA_SDK_LAYER_ID="$LAYER_ID" \
    HONUA_SDK_MIGRATION_JS_RESULTS_DIR="$JS_MIGRATION_RESULTS_DIR" \
    HONUA_SDK_MIGRATION_AUTOMATION_REQUIRED="$MIGRATION_AUTOMATION_REQUIRED" \
    node --input-type=module <<'EOF'
import path from "node:path";
import { mkdir, writeFile } from "node:fs/promises";
import { createHonua } from "./packages/sdk/dist/index.js";
import { createAdminClient } from "./packages/sdk/dist/admin/index.js";

const baseUrl = process.env.HONUA_SERVER_BASE_URL;
const apiKey = process.env.HONUA_ADMIN_API_KEY;
const serviceId = process.env.HONUA_SDK_SERVICE_ID;
const layerId = Number(process.env.HONUA_SDK_LAYER_ID);
const migrationResultsDir = process.env.HONUA_SDK_MIGRATION_JS_RESULTS_DIR;
const migrationAutomationRequired = process.env.HONUA_SDK_MIGRATION_AUTOMATION_REQUIRED === "true";

const admin = createAdminClient({ baseUrl, apiKey });
const health = await admin.health();
if (!health || typeof health.status !== "string" || !health.status.trim()) {
  throw new Error("JS SDK v1 did not parse server readiness health status.");
}

const compatibility = await admin.compatibility();
if (!compatibility.serverVersion) {
  throw new Error("JS SDK v1 did not parse admin compatibility metadata.");
}

const services = await admin.listServices();
if (!Array.isArray(services) || !services.some((service) => service.name === serviceId || service.id === serviceId)) {
  throw new Error(`JS SDK v1 did not discover seeded service '${serviceId}'.`);
}

const honua = createHonua({ baseUrl, apiKey });
try {
  const featureLayer = await honua.open(
    `${baseUrl}/rest/services/${encodeURIComponent(serviceId)}/FeatureServer/${layerId}`,
  );
  const layerMeta = await featureLayer.inspect();
  if (!Array.isArray(layerMeta.fields) || layerMeta.fields.length === 0) {
    throw new Error("JS SDK v1 did not parse FeatureServer layer metadata.");
  }

  const featureQuery = await featureLayer.query();
  if (!Array.isArray(featureQuery.features) || featureQuery.features.length === 0) {
    throw new Error("JS SDK v1 FeatureServer query returned no seeded features.");
  }

  const collectionsResponse = await fetch(`${baseUrl}/ogc/features/collections`);
  if (!collectionsResponse.ok) {
    throw new Error(`OGC API Features collections endpoint returned HTTP ${collectionsResponse.status}.`);
  }
  const collectionsPayload = await collectionsResponse.json();
  if (!Array.isArray(collectionsPayload.collections) || collectionsPayload.collections.length === 0) {
    throw new Error("OGC API Features collections endpoint returned no collections.");
  }

  const firstCollectionId = collectionsPayload.collections[0].id;
  const ogcCollection = await honua.open(
    `${baseUrl}/ogc/features/collections/${encodeURIComponent(firstCollectionId)}`,
  );
  const ogcMeta = await ogcCollection.inspect();
  if (!ogcMeta.id) {
    throw new Error("JS SDK v1 did not parse OGC API Features collection metadata.");
  }

  const ogcQuery = await ogcCollection.query({ limit: 5 });
  if (!Array.isArray(ogcQuery.features)) {
    throw new Error("JS SDK v1 OGC API Features query did not return a features array.");
  }
} finally {
  await honua.dispose();
}

if (migrationAutomationRequired) {
  await mkdir(migrationResultsDir, { recursive: true });
  const reason = "Migration automation was retired from the lean @honua/sdk v1 core package (ADR-0081).";
  const retiredSurfaces = ["migration-scan", "arcgis-import", "geoserver-dry-run", "migration-evidence"].map(
    (surface) => ({
      surface,
      status: "not-applicable",
      passed: true,
      linked_ticket: "honua-sdk-js#3041",
      reason,
    }),
  );
  await writeFile(
    path.join(migrationResultsDir, "migration-surfaces.json"),
    `${JSON.stringify(retiredSurfaces, null, 2)}\n`,
    "utf8",
  );
}

console.log(`JS SDK v1 compatibility passed for server ${compatibility.serverVersion}.`);
EOF
    else
    HONUA_SERVER_BASE_URL="$BASE_URL" \
    HONUA_ADMIN_API_KEY="$ADMIN_API_KEY" \
    HONUA_SDK_SERVICE_ID="$SERVICE_ID" \
    HONUA_SDK_LAYER_ID="$LAYER_ID" \
    HONUA_SDK_MIGRATION_SERVER_BASE_URL="$MIGRATION_SERVER_BASE_URL" \
    HONUA_SDK_MIGRATION_GEOSERVER_URL="$MIGRATION_GEOSERVER_URL" \
    HONUA_SDK_MIGRATION_ARCGIS_SERVICE_URL="$MIGRATION_ARCGIS_SERVICE_URL" \
    HONUA_SDK_MIGRATION_JS_RESULTS_DIR="$JS_MIGRATION_RESULTS_DIR" \
    HONUA_SDK_MIGRATION_AUTOMATION_REQUIRED="$MIGRATION_AUTOMATION_REQUIRED" \
    HONUA_SDK_PORTAL_COMPAT_ENABLED="$PORTAL_COMPAT_ENABLED" \
    HONUA_SDK_PORTAL_USERNAME="$PORTAL_USERNAME" \
    HONUA_SDK_PORTAL_PASSWORD="$PORTAL_PASSWORD" \
    node --input-type=module <<'EOF'
import path from "node:path";
import { mkdir, writeFile } from "node:fs/promises";
import { HonuaClient } from "./dist/src/index.js";

const baseUrl = process.env.HONUA_SERVER_BASE_URL;
const apiKey = process.env.HONUA_ADMIN_API_KEY;
const serviceId = process.env.HONUA_SDK_SERVICE_ID;
const layerId = Number(process.env.HONUA_SDK_LAYER_ID);
const migrationBaseUrl = process.env.HONUA_SDK_MIGRATION_SERVER_BASE_URL;
const migrationGeoServerUrl = process.env.HONUA_SDK_MIGRATION_GEOSERVER_URL;
const migrationArcGisServiceUrl = process.env.HONUA_SDK_MIGRATION_ARCGIS_SERVICE_URL;
const migrationResultsDir = process.env.HONUA_SDK_MIGRATION_JS_RESULTS_DIR;
const migrationAutomationRequired = process.env.HONUA_SDK_MIGRATION_AUTOMATION_REQUIRED === "true";
const portalCompatEnabled = process.env.HONUA_SDK_PORTAL_COMPAT_ENABLED === "true";
const portalUsername = process.env.HONUA_SDK_PORTAL_USERNAME;
const portalPassword = process.env.HONUA_SDK_PORTAL_PASSWORD;

const client = new HonuaClient({ baseUrl, apiKey });
const compatibility = await client.getCompatibility({ refresh: true });
if (!compatibility.serverVersion) {
  throw new Error("JS SDK did not parse admin compatibility metadata.");
}

const services = await client.listServices();
if (!Array.isArray(services.services) ||
    !services.services.some((service) => service.name === serviceId || service.serviceName === serviceId)) {
  throw new Error(`JS SDK did not discover seeded service '${serviceId}'.`);
}

const layer = await client.getLayerMetadata(serviceId, layerId);
if (!Array.isArray(layer.fields) || layer.fields.length === 0) {
  throw new Error("JS SDK did not parse FeatureServer layer metadata.");
}

const query = await client.queryFeatures({
  serviceId,
  layerId,
  where: "1=1",
  outFields: ["*"],
  returnGeometry: true,
});
if (!Array.isArray(query.features) || query.features.length === 0) {
  throw new Error("JS SDK FeatureServer query returned no seeded features.");
}

const collections = await client.listOgcCollections();
if (!Array.isArray(collections.collections) || collections.collections.length === 0) {
  throw new Error("JS SDK did not parse OGC API Features collections.");
}

if (portalCompatEnabled) {
  const { PortalCompat } = await import("./dist/src/client-compat-entry.js");
  const portal = new PortalCompat({ portalUrl: baseUrl, allowInsecureHttp: true });

  const info = await portal.getInfo();
  if (info.authInfo?.isTokenBasedSecurity !== true ||
      !info.authInfo.tokenServicesUrl?.endsWith("/sharing/rest/generateToken")) {
    throw new Error("PortalCompat did not parse Portal token-service discovery metadata.");
  }

  const credential = await portal.generateToken({
    username: portalUsername,
    password: portalPassword,
    client: "requestip",
  });
  if (!credential.token || !Number.isSafeInteger(credential.expiresAtMs) || credential.expiresAtMs <= Date.now()) {
    throw new Error("PortalCompat did not preserve the generateToken Unix-millisecond expiry contract.");
  }

  const portalSelf = await portal.getPortalSelf();
  if (portalSelf.isPortal !== true || portalSelf.user?.username !== portalUsername) {
    throw new Error("PortalCompat did not carry the generated token into portals/self.");
  }

  const portalSearch = await portal.search({ num: 25 });
  const publicFeatureItem = portalSearch.results.find(
    (item) => item.type === "Feature Service" && item.url?.includes("/rest/services/portal_public/FeatureServer"),
  );
  if (!publicFeatureItem || portalSearch.start !== 1 || portalSearch.nextStart < -1) {
    throw new Error("PortalCompat did not discover the seeded Portal Feature Service item with Esri paging semantics.");
  }

  const opened = await portal.openFeatureLayer(publicFeatureItem);
  if (opened.type !== "feature-service" || opened.serviceId !== "portal_public" || opened.layerId !== 3000) {
    throw new Error("PortalCompat did not resolve the Portal item to the seeded FeatureServer layer.");
  }

  const portalQuery = await opened.layer.queryFeatures({
    where: "1=1",
    outFields: ["*"],
    returnGeometry: true,
  });
  if (!Array.isArray(portalQuery.features) || portalQuery.features.length === 0) {
    throw new Error("PortalCompat opened FeatureLayer returned no seeded features.");
  }

  console.log("JS SDK PortalCompat generateToken -> search -> openFeatureLayer compatibility passed.");
}

if (!migrationAutomationRequired) {
  console.log(`JS SDK core compatibility passed for server ${compatibility.serverVersion}; migration automation is not applicable.`);
  process.exit(0);
}

const migrationClient = new HonuaClient({ baseUrl: migrationBaseUrl, apiKey, timeoutMs: 120_000 });
await mkdir(migrationResultsDir, { recursive: true });

const terminalStatusNames = new Set(["Completed", "NeedsReview", "Failed", "Cancelled"]);
const geoServerStatusNames = {
  7: "Completed",
  8: "Failed",
  9: "Cancelled",
};
const geoServicesStatusNames = {
  8: "Completed",
  9: "NeedsReview",
  10: "Failed",
  11: "Cancelled",
};

function assertArtifact(value, kind, label) {
  if (!value || value.artifactKind !== kind) {
    throw new Error(`${label} did not return ${kind}.`);
  }
}

function statusName(value, numericNames) {
  if (typeof value === "number") {
    return numericNames[value] ?? String(value);
  }
  return String(value ?? "");
}

async function writeJson(fileName, value) {
  const filePath = path.join(migrationResultsDir, fileName);
  await writeFile(filePath, `${JSON.stringify(value, null, 2)}\n`, "utf8");
}

async function measure(fn) {
  const started = performance.now();
  const value = await fn();
  return { value, durationMs: Math.round(performance.now() - started) };
}

async function pollJob(path, numericStatusNames, label) {
  let last;
  for (let attempt = 1; attempt <= 45; attempt++) {
    last = await migrationClient.request({ path });
    const current = statusName(last.status, numericStatusNames);
    if (terminalStatusNames.has(current)) {
      if (current !== "Completed") {
        throw new Error(`${label} reached ${current}: ${last.errorMessage ?? "no error message"}`);
      }
      return { status: last, pollCount: attempt };
    }
    await new Promise((resolve) => setTimeout(resolve, 2_000));
  }

  throw new Error(`${label} did not reach a terminal status; last status was ${JSON.stringify(last)}`);
}

const migrationSurfaces = [];

const scan = await measure(() =>
  migrationClient.scanMigrationSource({
    sourceKind: "geoserver",
    sourceUrl: migrationGeoServerUrl,
    timeoutSeconds: 30,
    includeStyleContent: false,
  }),
);
assertArtifact(scan.value, "honua.migration.source-inventory", "JS migration scan");
await writeJson("migration-scan.json", scan.value);
migrationSurfaces.push({
  surface: "migration-scan",
  status: "supported",
  passed: true,
  linked_ticket: "honua-sdk-js#105",
  artifact: {
    kind: "scan",
    source_kind: scan.value.sourceKind,
    artifact_path: "results/sdk-js/migration-scan.json",
    resource_count: scan.value.summary?.resourceCount ?? 0,
    duration_ms: scan.durationMs,
  },
});

const evidence = await measure(() =>
  migrationClient.request({
    path: "/api/v1/admin/import/scan",
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      sourceKind: "geoserver",
      sourceUrl: migrationGeoServerUrl,
      timeoutSeconds: 30,
      artifactSet: "all",
      targetServiceName: "sdk-js-migration-smoke",
    }),
  }),
);
assertArtifact(evidence.value.inventory, "honua.migration.source-inventory", "JS migration evidence inventory");
assertArtifact(evidence.value.manifest, "honua.migration.manifest", "JS migration evidence manifest");
assertArtifact(evidence.value.parityEvidence, "honua.migration.parity-evidence-pack", "JS migration evidence parity");
await writeJson("migration-evidence.json", evidence.value);
migrationSurfaces.push({
  surface: "migration-evidence",
  status: "supported",
  passed: true,
  linked_ticket: "honua-sdk-js#105",
  artifact: {
    kind: "evidence-bundle",
    source_kind: evidence.value.inventory.sourceKind,
    artifact_path: "results/sdk-js/migration-evidence.json",
    manifest_kind: evidence.value.manifest.artifactKind,
    parity_kind: evidence.value.parityEvidence.artifactKind,
    duration_ms: evidence.durationMs,
  },
});

const dryRun = await measure(async () => {
  const start = await migrationClient.request({
    path: "/api/v1/admin/import/geoserver/start",
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      geoServerRestUrl: migrationGeoServerUrl,
      dryRun: true,
      importStyles: false,
      autoPublishLayers: false,
      workspaceNames: ["ops"],
      layerNames: ["ops:roads"],
      requestTimeoutSeconds: 30,
      batchSize: 1,
    }),
  });
  if (!start.jobId) {
    throw new Error("JS GeoServer dry-run did not return a job id.");
  }
  const polled = await pollJob(`/api/v1/admin/import/geoserver/jobs/${start.jobId}`, geoServerStatusNames, "JS GeoServer dry-run");
  return { start, ...polled };
});
await writeJson("geoserver-dry-run.json", dryRun.value);
migrationSurfaces.push({
  surface: "geoserver-dry-run",
  status: "supported",
  passed: true,
  linked_ticket: "honua-sdk-js#105",
  artifact: {
    kind: "dry-run-job",
    job_id: dryRun.value.start.jobId,
    terminal_status: statusName(dryRun.value.status.status, geoServerStatusNames),
    artifact_path: "results/sdk-js/geoserver-dry-run.json",
    poll_count: dryRun.value.pollCount,
    duration_ms: dryRun.durationMs,
  },
});

const arcgisImport = await measure(async () => {
  const start = await migrationClient.request({
    path: "/api/v1/admin/import/geoservices/start",
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      serviceUrl: migrationArcGisServiceUrl,
      layerId: 0,
      tableName: `sdk_migration_${Date.now().toString(36)}`,
      whereClause: "1=0",
      batchSize: 1,
      requestTimeoutSeconds: 30,
      maxRetries: 1,
      autoPublish: false,
      overwriteExisting: true,
    }),
  });
  if (!start.jobId) {
    throw new Error("JS ArcGIS import did not return a job id.");
  }
  const polled = await pollJob(`/api/v1/admin/import/geoservices/jobs/${start.jobId}`, geoServicesStatusNames, "JS ArcGIS import");
  return { start, ...polled };
});
await writeJson("arcgis-import.json", arcgisImport.value);
migrationSurfaces.push({
  surface: "arcgis-import",
  status: "supported",
  passed: true,
  linked_ticket: "honua-sdk-js#105",
  artifact: {
    kind: "import-job",
    job_id: arcgisImport.value.start.jobId,
    terminal_status: statusName(arcgisImport.value.status.status, geoServicesStatusNames),
    artifact_path: "results/sdk-js/arcgis-import.json",
    poll_count: arcgisImport.value.pollCount,
    duration_ms: arcgisImport.durationMs,
  },
});

const surfaceOrder = ["migration-scan", "arcgis-import", "geoserver-dry-run", "migration-evidence"];
migrationSurfaces.sort((left, right) => surfaceOrder.indexOf(left.surface) - surfaceOrder.indexOf(right.surface));
await writeJson("migration-surfaces.json", migrationSurfaces);

console.log(`JS SDK compatibility passed for server ${compatibility.serverVersion}.`);
EOF
    fi
)

section "Python SDK live compatibility"
require_dir "$PYTHON_DIR" "honua-sdk-python"
(
    cd "$PYTHON_DIR"
    python -m pip install -e packages/honua-sdk -e packages/honua-admin
    HONUA_SERVER_BASE_URL="$BASE_URL" \
    HONUA_ADMIN_API_KEY="$ADMIN_API_KEY" \
    HONUA_SDK_SERVICE_ID="$SERVICE_ID" \
    HONUA_SDK_LAYER_ID="$LAYER_ID" \
    python - <<'PY'
import os

from honua_admin import HonuaAdminClient
from honua_sdk import HonuaClient

base_url = os.environ["HONUA_SERVER_BASE_URL"]
api_key = os.environ["HONUA_ADMIN_API_KEY"]
service_id = os.environ["HONUA_SDK_SERVICE_ID"]
layer_id = int(os.environ["HONUA_SDK_LAYER_ID"])

with HonuaAdminClient(base_url, api_key=api_key) as admin:
    capabilities = admin.get_capabilities()
    if capabilities.compatibility is None or not capabilities.compatibility.server_version:
        raise RuntimeError("Python admin SDK did not parse compatibility metadata.")

with HonuaClient(base_url) as client:
    ready = client.readiness()
    if not isinstance(ready, dict):
        raise RuntimeError("Python SDK readiness response was not JSON.")

    services = client.list_services()
    if not any(
        service.get("name") == service_id or service.get("serviceName") == service_id
        for service in services.get("services", [])
    ):
        raise RuntimeError(f"Python SDK did not discover seeded service {service_id!r}.")

    features = client.query_features(service_id, layer_id)
    if not features.get("features"):
        raise RuntimeError("Python SDK FeatureServer query returned no seeded features.")

print("Python SDK compatibility passed.")
PY
)

section ".NET SDK live compatibility"
require_dir "$DOTNET_DIR" "honua-sdk-dotnet"
(
    case "$DOTNET_DIR" in
        /*) dotnet_admin_project="$DOTNET_DIR/src/Honua.Sdk.Admin/Honua.Sdk.Admin.csproj" ;;
        *) dotnet_admin_project="$ROOT_DIR/$DOTNET_DIR/src/Honua.Sdk.Admin/Honua.Sdk.Admin.csproj" ;;
    esac

    smoke_dir="$(mktemp -d)"
    trap 'rm -rf "$smoke_dir"' EXIT
    # The smoke app references the SDK project, so MSBuild also honours the
    # SDK checkout's global.json (exact SDK + workloadVersion since
    # honua-sdk-dotnet#444). The dotnet host resolves global.json from the
    # working directory, so build and run from a smoke dir that carries the
    # same pin; otherwise the ambient SDK evaluates the SDK project against a
    # workload set it does not have.
    case "$DOTNET_DIR" in
        /*) dotnet_global_json="$DOTNET_DIR/global.json" ;;
        *) dotnet_global_json="$ROOT_DIR/$DOTNET_DIR/global.json" ;;
    esac
    if [[ -f "$dotnet_global_json" ]]; then
        cp "$dotnet_global_json" "$smoke_dir/global.json"
    fi
    cd "$smoke_dir"
    dotnet new console --framework net11.0 --output "$smoke_dir" >/dev/null
    smoke_project="$(find "$smoke_dir" -maxdepth 1 -name '*.csproj' -print -quit)"
    dotnet add "$smoke_project" reference "$dotnet_admin_project" >/dev/null
    cat > "$smoke_dir/Program.cs" <<'CS'
using Honua.Sdk.Admin;
#if MIGRATION_AUTOMATION
using Honua.Sdk.Admin.Models;
using System.Text.Json;
#endif

var baseUrl = Environment.GetEnvironmentVariable("HONUA_SERVER_BASE_URL") ?? "http://localhost:5000";
var apiKey = Environment.GetEnvironmentVariable("HONUA_ADMIN_API_KEY") ?? "ci-admin-password";
#if MIGRATION_AUTOMATION
var migrationBaseUrl = Environment.GetEnvironmentVariable("HONUA_SDK_MIGRATION_SERVER_BASE_URL") ?? baseUrl;
var migrationGeoServerUrl = Environment.GetEnvironmentVariable("HONUA_SDK_MIGRATION_GEOSERVER_URL") ?? "http://127.0.0.1:5011/geoserver/rest";
var migrationResultsDir = Environment.GetEnvironmentVariable("HONUA_SDK_MIGRATION_DOTNET_RESULTS_DIR");
#endif

using var httpClient = new HttpClient { BaseAddress = new Uri(baseUrl) };
httpClient.DefaultRequestHeaders.TryAddWithoutValidation("X-API-Key", apiKey);

var client = new HonuaAdminClient(httpClient);
var version = await client.GetVersionAsync();
if (string.IsNullOrWhiteSpace(version.Version))
{
    throw new InvalidOperationException(".NET SDK did not parse admin version metadata.");
}

var capabilities = await client.GetCapabilitiesAsync();
if (string.IsNullOrWhiteSpace(capabilities.ServerVersion))
{
    throw new InvalidOperationException(".NET SDK did not parse admin compatibility metadata.");
}

var compatibility = await client.CheckCompatibilityAsync();
if (!compatibility.IsSupported)
{
    throw new InvalidOperationException($".NET SDK rejected the seeded server: {compatibility.UnsupportedReason}");
}

#if MIGRATION_AUTOMATION
if (!string.IsNullOrWhiteSpace(migrationResultsDir))
{
    Directory.CreateDirectory(migrationResultsDir);
    using var migrationHttpClient = new HttpClient { BaseAddress = new Uri(migrationBaseUrl) };
    migrationHttpClient.DefaultRequestHeaders.TryAddWithoutValidation("X-API-Key", apiKey);
    var migrationClient = new HonuaAdminClient(migrationHttpClient);
    var scan = await migrationClient.ScanMigrationSourceAsync(new MigrationInventoryScanRequest
    {
        SourceKind = "geoserver",
        SourceUrl = migrationGeoServerUrl,
        TimeoutSeconds = 30,
        IncludeStyleContent = false
    });

    if (!string.Equals(scan.ArtifactKind, MigrationSourceInventoryArtifact.CurrentArtifactKind, StringComparison.Ordinal))
    {
        throw new InvalidOperationException(".NET SDK did not parse the migration inventory artifact kind.");
    }

    var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
    await File.WriteAllTextAsync(
        Path.Combine(migrationResultsDir, "migration-scan.json"),
        JsonSerializer.Serialize(scan, jsonOptions) + Environment.NewLine);
}
#endif

Console.WriteLine($".NET SDK compatibility passed for server {capabilities.ServerVersion}.");
CS
    dotnet_msbuild_props=(
        -p:RunAnalyzers=false
        -p:TreatWarningsAsErrors=false
        -p:WarningsAsErrors=
        -p:CodeAnalysisTreatWarningsAsErrors=false
    )
    if [[ "$MIGRATION_AUTOMATION_REQUIRED" == "true" ]]; then
        dotnet_msbuild_props+=("-p:DefineConstants=MIGRATION_AUTOMATION")
    fi
    HONUA_SERVER_BASE_URL="$BASE_URL" \
    HONUA_ADMIN_API_KEY="$ADMIN_API_KEY" \
    HONUA_SDK_MIGRATION_AUTOMATION_REQUIRED="$MIGRATION_AUTOMATION_REQUIRED" \
    dotnet build "$smoke_project" --configuration Release "${dotnet_msbuild_props[@]}" >/dev/null
    HONUA_SERVER_BASE_URL="$BASE_URL" \
    HONUA_ADMIN_API_KEY="$ADMIN_API_KEY" \
    HONUA_SDK_MIGRATION_SERVER_BASE_URL="$MIGRATION_SERVER_BASE_URL" \
    HONUA_SDK_MIGRATION_GEOSERVER_URL="$MIGRATION_GEOSERVER_URL" \
    HONUA_SDK_MIGRATION_DOTNET_RESULTS_DIR="$DOTNET_MIGRATION_RESULTS_DIR" \
    dotnet run --project "$smoke_project" --configuration Release --no-build --no-restore
)

section "SDK migration automation evidence"
if [[ "$MIGRATION_AUTOMATION_REQUIRED" == "true" ]]; then
    write_migration_automation_summary
    jq -e '
      .migration_automation.status == "supported"
      and (
        (.migration_automation_by_sdk.js | map(select(.status == "supported")) | length == 4)
        or (.migration_automation_by_sdk.js | map(select(.status == "not-applicable" and .passed == true)) | length == 4)
      )
      and (.migration_automation_by_sdk.dotnet | map(select(.surface == "migration-scan" and .status == "supported")) | length == 1)
    ' "$MIGRATION_EVIDENCE_FILE" >/dev/null
else
    jq -e '
      .migration_automation.status == "not-applicable"
      and .migration_automation.passed == true
      and all(.migration_automation_by_sdk[][]; .status == "not-applicable" and .passed == true)
    ' "$MIGRATION_EVIDENCE_FILE" >/dev/null
fi

section "SDK compatibility complete"
