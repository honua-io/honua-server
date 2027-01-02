import path from "node:path";
import { existsSync } from "node:fs";
import { pathToFileURL } from "node:url";
import { mkdir, writeFile } from "node:fs/promises";

function requireEnv(name) {
  const value = process.env[name];
  if (!value) {
    throw new Error(`Missing required environment variable '${name}'.`);
  }
  return value;
}

async function verifyAdminSurface(admin, serviceId) {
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

  return compatibility;
}

async function verifyFeatureAndOgcSurfaces(honua, config) {
  const featureLayer = await honua.open(
    `${config.baseUrl}/rest/services/${encodeURIComponent(config.serviceId)}/FeatureServer/${config.layerId}`,
  );
  const layerMeta = await featureLayer.inspect();
  if (!Array.isArray(layerMeta.fields) || layerMeta.fields.length === 0) {
    throw new Error("JS SDK v1 did not parse FeatureServer layer metadata.");
  }

  const featureQuery = await featureLayer.query();
  if (!Array.isArray(featureQuery.features) || featureQuery.features.length === 0) {
    throw new Error("JS SDK v1 FeatureServer query returned no seeded features.");
  }

  // Older SDKs in the compatibility matrix predate the service-scoped layer contract.
  if (config.serviceScopedLayers) {
    const layer = honua.layer(config.serviceId, config.layerId);
    const page = await layer.query();
    const ids = new Set(featureQuery.features.map((row) => row.id));
    if (layer.id !== featureLayer.id || layer.id !== `${config.serviceId}:${config.layerId}`
        || !Array.isArray(page.features) || page.features.length !== featureQuery.features.length
        || ids.size !== page.features.length || !page.features.every((row) => row.id != null && ids.delete(row.id))) {
      throw new Error("Default layer lookup and URL lookup disagree on service identity or seeded features.");
    }
  }

  const collectionsResponse = await fetch(`${config.baseUrl}/ogc/features/collections`);
  if (!collectionsResponse.ok) {
    throw new Error(`OGC API Features collections endpoint returned HTTP ${collectionsResponse.status}.`);
  }
  const collectionsPayload = await collectionsResponse.json();
  if (!Array.isArray(collectionsPayload.collections) || collectionsPayload.collections.length === 0) {
    throw new Error("OGC API Features collections endpoint returned no collections.");
  }

  const firstCollectionId = collectionsPayload.collections[0].id;
  const ogcCollection = await honua.open(
    `${config.baseUrl}/ogc/features/collections/${encodeURIComponent(firstCollectionId)}`,
  );
  const ogcMeta = await ogcCollection.inspect();
  if (!ogcMeta.id) {
    throw new Error("JS SDK v1 did not parse OGC API Features collection metadata.");
  }

  const ogcQuery = await ogcCollection.query({ limit: 5 });
  if (!Array.isArray(ogcQuery.features)) {
    throw new Error("JS SDK v1 OGC API Features query did not return a features array.");
  }
}

async function writeRetiredMigrationEvidence(resultsDir, surfacesJson) {
  const surfaces = JSON.parse(surfacesJson);
  if (!Array.isArray(surfaces) || surfaces.length === 0) {
    throw new Error("HONUA_SDK_MIGRATION_SURFACES must be a non-empty JSON array.");
  }

  await mkdir(resultsDir, { recursive: true });
  const reason = "Migration automation was retired from the lean @honua/sdk v1 core package (ADR-0081).";
  const retiredSurfaces = surfaces.map((surface) => ({
    surface,
    status: "not-applicable",
    passed: true,
    linked_ticket: "honua-sdk-js#3041",
    reason,
  }));
  await writeFile(
    path.join(resultsDir, "migration-surfaces.json"),
    `${JSON.stringify(retiredSurfaces, null, 2)}\n`,
    "utf8",
  );
}

async function main() {
  const sdkDir = process.cwd();
  const [{ createHonua }, { createAdminClient }] = await Promise.all([
    import(pathToFileURL(path.resolve(sdkDir, "packages/sdk/dist/index.js")).href),
    import(pathToFileURL(path.resolve(sdkDir, "packages/sdk/dist/admin/index.js")).href),
  ]);

  const config = {
    baseUrl: requireEnv("HONUA_SERVER_BASE_URL"),
    apiKey: requireEnv("HONUA_ADMIN_API_KEY"),
    serviceId: requireEnv("HONUA_SDK_SERVICE_ID"),
    serviceScopedLayers: existsSync(path.resolve(sdkDir, "packages/sdk/test/fixtures/sdk-contract/behavior.v1.json")),
    layerId: Number(requireEnv("HONUA_SDK_LAYER_ID")),
  };
  const admin = createAdminClient({ baseUrl: config.baseUrl, apiKey: config.apiKey });
  const compatibility = await verifyAdminSurface(admin, config.serviceId);

  const honua = createHonua({ baseUrl: config.baseUrl, apiKey: config.apiKey });
  try {
    await verifyFeatureAndOgcSurfaces(honua, config);
  } finally {
    await honua.dispose();
  }

  if (process.env.HONUA_SDK_MIGRATION_AUTOMATION_REQUIRED === "true") {
    await writeRetiredMigrationEvidence(
      requireEnv("HONUA_SDK_MIGRATION_JS_RESULTS_DIR"),
      requireEnv("HONUA_SDK_MIGRATION_SURFACES"),
    );
  }

  console.log(`JS SDK v1 compatibility passed for server ${compatibility.serverVersion}.`);
}

await main();
