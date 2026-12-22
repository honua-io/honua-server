---
type: index
title: "Architecture Decision Records"
description: "Index of Honua Server Architecture Decision Records."
---
# Architecture Decision Records

| ADR | Title | Status |
|---|---|---|
| [ADR-0050](0050-routing-engine-choice-and-naserver-compat.md) | Routing engine choice and NAServer compatibility | Needs founder review |
| [ADR-0051](0051-branch-versioning-storage-model.md) | Branch-Versioning Storage Model (Overlay/Moment Over the Live Base Table) | Accepted (amended 2026-12-21) |
| [ADR-0053](0053-oauth2-client-credentials-grant.md) | OAuth2 client-credentials grant for service-to-service named clients | Accepted (amended 2026-12-21) |
| [ADR-0054](0054-evidence-based-feature-catalog.md) | Evidence-based feature catalog (generated, drift-gated capability map) | Accepted (amended 2026-12-21) |
| [ADR-0056](0056-mcp-redesign-unified-governed-surface.md) | MCP redesign — unified, client-agnostic, governed surface (sequencing plan) | Accepted in part (amended by ADR-0081, 2026-12-21) |
| [ADR-0057](0057-geoprocessing-capability-boundaries.md) | Geoprocessing capability boundaries (server-canonical engine, thin SDKs, cloud-delegated ML) | Needs founder review |
| [ADR-0058](0058-unified-capability-registry-single-source-of-truth.md) | Unified Capability Registry as Single Source of Truth | Accepted (amended by ADR-0081, 2026-12-21) |
| [ADR-0059](0059-first-release-scope-and-fix-forward-operate-model.md) | First-release scope and fix-forward operate model | Accepted (amended 2026-12-21) |
| [ADR-0060](0060-two-plane-operability-architecture.md) | Two-plane operability architecture — substrate-neutral executors over a unified catalog | Proposed (amended 2026-12-21) |
| [ADR-0061](0061-mcp-native-elicitation-mapping.md) | Map the clarification envelope onto MCP-native elicitation | Accepted |
| [ADR-0062](0062-graduated-ops-autonomy-policy.md) | Graduated autonomy policy for ops findings | Accepted |
| [ADR-0063](0063-custom-code-execution-is-aws-batch-only.md) | Custom-code (custom GP tool) execution is AWS-Batch-only | Accepted (amended 2026-12-21) |
| [ADR-0064](0064-geoprocessing-destructive-plan-approval-lane.md) | Geoprocessing Destructive-Plan Approval Lane | Accepted (amended 2026-12-21) |
| [ADR-0065](0065-imageserver-photogrammetric-analytics.md) | ImageServer Photogrammetric Tie-Point and 3D Measurement Analytics | Accepted |
| [ADR-0066](0066-mcp-evidence-vs-intelligence-boundary.md) | Evidence-vs-Intelligence Boundary for the Open MCP Surface | Accepted (amended by ADR-0081, 2026-12-21) |
| [ADR-0067](0067-plugin-data-store-and-output-format-extension-points.md) | Plugin Data-Store and Output-Format Extension Points | Accepted (amended 2026-12-21) |
| [ADR-0068](0068-optional-jwt-access-tokens-and-introspection.md) | Optional JWT access tokens + RFC 7662 introspection for the OAuth2 surface | Accepted (amended 2026-12-21) |
| [ADR-0070](0070-job-submitter-security-context-carrier.md) | Carry the submitter's claim snapshot — not a materialized predicate — onto background jobs | Accepted (amended 2026-12-21) |
| [ADR-0071](0071-raster-execution-boundary.md) | Raster execution boundary — single GDAL-worker engine, PostGIS as serving/storage plane | Needs founder review |
| [ADR-0081](0081-supersede-studio-skills-primary-agent-sdk.md) | Supersede Studio and App-Building MCP Interfaces; Adopt Compile-Gated SDK Skills as the Primary Agent-Enabling Standard | Accepted |
| [ADR-0091](0091-one-write-concurrency-model-across-protocols.md) | One write-concurrency model across protocols | Proposed |
| [ADR-0092](0092-image-layer-empty-schema-fields.md) | Keep `schemaFields` empty on `res-image-layer-*` raster resources | Accepted |
