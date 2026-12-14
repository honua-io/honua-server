// Synthetic metadata for harness/consumer controls only; never candidate evidence.
export function syntheticCancellationProof(performedBy = "Official MCP TypeScript SDK") {
  return { schema: "honua.mcp-request-cancellation-proof/v1", performedBy, fixtureSourceSha: "a".repeat(40),
    seedSqlSha256: `sha256:${"d".repeat(64)}`, allocatedIdsSha256: `sha256:${"e".repeat(64)}`,
    sessionSha256: `sha256:${"f".repeat(64)}`, argumentsSha256: `sha256:${"1".repeat(64)}`,
    requestMethod: "tools/call", toolName: "honua_query_features", serviceName: "test_service", layerId: 0,
    notificationMethod: "notifications/cancelled",
    requestId: 7, notificationRequestId: 7, responseId: 7, responseCount: 1, protocolCode: -32800,
    code: "cancelled", hasResult: false, clientAbortUsed: false, originalRequestKeptOpen: true,
    wrongSession: { observedAfterMs: 601, samples: 3 }, wrongIdType: { observedAfterMs: 601, samples: 3 },
    recoveryReadMatchesFixture: true, provider: { kind: "postgres-relation-lock", tableSchema: "public", tableName: "features", blockerPid: 101, queryPid: 102,
      observedBlocked: true, ceasedBeforeBlockerRelease: true, relationLocksReleased: true,
      beforeRowsSha256: `sha256:${"2".repeat(64)}`, afterRowsSha256: `sha256:${"2".repeat(64)}` },
    cleanup: { blockerReleased: true, otherClientClosed: true, originalRequestDrained: true } };
}

export const fixture = { sourceSha: "a".repeat(40), seedSqlSha256: `sha256:${"d".repeat(64)}`,
  allocatedIdsSha256: `sha256:${"e".repeat(64)}`, serviceName: "test_service", serviceLayerIndex: 0,
  expected: [{ name: "alpha", id: 21, count: 1, coordinates: [-122.49, 37.71] },
    { name: "beta", id: 22, count: 2, coordinates: [-122.475, 37.72] }] };

export function queryResult() {
  return { structuredContent: { serviceId: "svc-test-service-feature", serviceLayerIndex: 0, returnedCount: 2, exceededTransferLimit: false,
    geojson: { type: "FeatureCollection", features: fixture.expected.map((row) => ({ type: "Feature", id: row.id,
      properties: { name: row.name, count: row.count }, geometry: { type: "Point", coordinates: row.coordinates } })) } }, content: [] };
}

// The owned observer databases are clones of a template the server's own migration runner
// built, so the fixture inserts rows into migration-owned honua tables and declares none.
export function migratedTemplateDatabase(environment) {
  const template = environment.HONUA_MCP_OBSERVER_PGTEMPLATE;
  if (typeof template !== "string" || !/^[A-Za-z0-9_]{1,63}$/.test(template)) {
    throw new Error("HONUA_MCP_OBSERVER_PGTEMPLATE must name the server-migrated template database");
  }
  return template;
}

export const fixtureRowsSql = `INSERT INTO honua.services (service_name) VALUES ('test_service');
  INSERT INTO honua.layers (layer_id, layer_name, table_schema, table_name, primary_key_column, geometry_column, geometry_type, srid)
    VALUES (0, 'Cancellation fixture', 'honua', 'features', 'objectid', 'geometry', 'Point', 4326);
  INSERT INTO honua.service_layers (service_name, layer_id, layer_order) VALUES ('test_service', 0, 0);
  INSERT INTO honua.features (objectid, layer_id, attributes, geometry) VALUES
    (21, 0, '{"name":"alpha","count":1}', ST_GeomFromText('POINT(-122.49 37.71)', 4326)),
    (22, 0, '{"name":"beta","count":2}', ST_GeomFromText('POINT(-122.475 37.72)', 4326));`;
