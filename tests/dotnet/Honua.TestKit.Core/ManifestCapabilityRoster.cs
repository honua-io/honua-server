// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.TestKit;

// The frozen capability manifest roster (honua.capability_manifest.v1), in the exact order the manifest
// serializes it. CapabilityManifestService keeps a hand-curated list that the registry-derived path must
// reproduce, so adding a manifest capability means adding a registry descriptor and updating this roster.
public static class ManifestCapabilityRoster
{
    public static IReadOnlyList<string> Ids { get; } =
    [
        "package.metadata-v2",
        "package.release-package",
        "package.gitops-manifest",
        "package.map",
        "package.app",
        "provider.redshift",
        "provider.snowflake",
        "provider.databricks",
        "temporal.filtering",
        "temporal.extent-discovery",
        "temporal.histogram",
        "temporal.time-series-tiles",
        "temporal.animation-api",
        "serve.3d-tiles-scene",
        "serve.i3s-scene",
        "serve.3d-geovolumes",
        "serve.ogc-api-edr",
        "scene.catalog",
        "scene.bim-ingest",
        "scene.pointcloud-ingest",
        "sync.offline",
        "admin.multi-tenancy",
        "realtime.feature-streams",
        "serve.sensorthings",
        "serve.geoservices-imageserver",
        "serve.wmts",
        "serve.ogc-api-coverages",
        "alerts.geofence",
        "jobs.runner",
        "ai.spec-apply",
        "gitops.release-manifest",
        "transport.grpc",
        "transport.grpc-web",
        "transport.native-grpc",
        "transport.mcp",
        "transport.qgis",
        "security.mtls",
        "preview.file-import",
        "query.features",
        "analysis.spatial",
        "publication.metadata-release",
        "upload.file",
        "edit.features",
        "collaboration.feature-locks",
        "collaboration.feature-locks.cross-node",
        "console.content.persistent",
        "edit.geoservices-version-tokens",
        "versioning.branch",
        "operate.status",
        "identity.portal-sharing",
        "process.ogc-api-processes",
        "ops.findings",
        "operations.proposals",
        "ops.autonomy",
        "deploy.rollback",
    ];
}
