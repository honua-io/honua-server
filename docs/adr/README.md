---
type: index
title: "Architecture Decision Records"
description: "Index of Honua Server Architecture Decision Records."
---
# Architecture Decision Records

| ADR | Title | Status |
|---|---|---|
| [ADR-0001](0001-raw-npgsql-no-orm.md) | Raw Npgsql over ORM/Dapper | Accepted (amended 2026-12-21) |
| [ADR-0002](0002-maplibre-canonical-style.md) | MapLibre as Canonical Style Format | Accepted (amended 2026-12-21) |
| [ADR-0003](0003-odata-full-crud.md) | OData v4 Full CRUD in MVP | Accepted (amended 2026-12-21) |
| [ADR-0004](0004-proxy-rate-limiting.md) | Proxy/Edge Rate Limiting | Accepted (amended 2026-12-21) |
| [ADR-0005](0005-dbup-migrations.md) | DbUp for Database Migrations | Accepted (amended 2026-12-21) |
| [ADR-0008](0008-env-var-configuration.md) | Environment Variables as Primary Configuration | Accepted (amended 2026-12-21) |
| [ADR-0009](0009-shared-filter-ast.md) | Shared Filter AST for Multi-Protocol Support | Accepted (amended 2026-12-21) |
| [ADR-0011](0011-testing-strategy.md) | Testing Strategy and API Surface Coverage | Accepted (amended 2026-12-21) |
| [ADR-0012](0012-clean-architecture-implementation.md) | Clean Architecture Implementation | Accepted (amended 2026-12-21) |
| [ADR-0013](0013-minimal-apis-vs-controllers.md) | Minimal APIs vs Controllers Decision | Accepted (amended 2026-12-21) |
| [ADR-0014](0014-dependency-injection-limits.md) | Dependency Injection Limits Rationale | Accepted (amended 2026-12-21) |
| [ADR-0015](0015-vertical-slice-architecture.md) | Vertical Slice Architecture Pattern | Accepted (amended 2026-12-21) |
| [ADR-0016](0016-performance-optimization-strategies.md) | Performance Optimization Strategies | Accepted (amended 2026-12-21) |
| [ADR-0018](0018-source-generated-json-serialization.md) | Source-Generated JSON Serialization for AOT Compatibility | Accepted (amended 2026-12-21) |
| [ADR-0019](0019-security-first-file-upload-design.md) | Security-First File Upload Design | Accepted (amended 2026-12-21) |
| [ADR-0022](0022-no-transform-on-write.md) | No Transform on Write (Except Imports) | Accepted |
| [ADR-0024](0024-open-core-edition-model.md) | Open-Core Edition Model | Accepted (amended 2026-12-21) |
| [ADR-0025](0025-multi-provider-operation-architecture.md) | Multi-Provider Operation Architecture | Accepted (amended 2026-12-21) |
| [ADR-0027](0027-deterministic-intent-clarification-workflow.md) | Deterministic Intent, Clarification, and Plan Validation Workflow | Accepted (amended 2026-12-21) |
| [ADR-0028](0028-ai-data-editing-not-allowed.md) | AI-Driven Data Editing Is Not Allowed | Accepted (amended 2026-12-21) |
| [ADR-0029](0029-geoprocess-canonical-model-mappings.md) | Geoprocess Canonical Model Mappings | Accepted (amended 2026-12-21) |
| [ADR-0031](0031-durable-job-orchestration-substrate.md) | Durable Job Orchestration Substrate | Accepted (amended 2026-12-21) |
| [ADR-0032](0032-workflow-orchestration-layer.md) | Workflow Orchestration Layer | Accepted (amended 2026-12-21) |
| [ADR-0033](0033-unified-license-format.md) | Unified License Format and Entitlement Architecture | Accepted (amended 2026-12-21) |
| [ADR-0034](0034-gdal-honua-driver-delivery-strategy.md) | GDAL/OGR honua Driver Delivery Strategy | Accepted (amended 2026-12-21) |
| [ADR-0035](0035-provider-ready-data-source-binding.md) | Provider-Ready Data Source Binding | Accepted |
| [ADR-0036](0036-mobile-sdk-language-strategy.md) | Mobile SDK Language Strategy | Accepted (amended 2026-12-21) |
| [ADR-0037](0037-unified-ci-test-tier-strategy.md) | Unified CI Test Tier Strategy | Accepted (amended 2026-12-21) |
| [ADR-0038](0038-geoetl-pipeline-architecture-and-runtime-boundary.md) | GeoETL pipeline architecture and runtime boundary | Accepted (amended 2026-12-21) |
| [ADR-0039](0039-cloud-optimized-hdf-netcdf-reader-strategy.md) | Cloud-Optimized HDF5 / NetCDF4 Reader Strategy | Accepted |
| [ADR-0040](0040-metadata-v2-canonical-graph.md) | Metadata v2 Canonical Graph Design | Accepted (amended 2026-12-21) |
| [ADR-0041](0041-core-abstractions-extraction.md) | Honua.Core.Abstractions Extraction | Accepted (amended 2026-12-21) |
| [ADR-0042](0042-per-protocol-test-project-split.md) | Per-Protocol Test Project Split (Modularization Phase 2) | Proposed (mostly implemented; amended 2026-12-21) |
| [ADR-0043](0043-modularization-ci-rework.md) | Modularization CI Rework (Modularization Phase 3) | Proposed (partially implemented; amended 2026-12-21) |
| [ADR-0044](0044-server-infrastructure-decomposition.md) | Server.Features.Infrastructure Decomposition (Audit-A1 Follow-Up) | Proposed (implemented; amended 2026-12-21) |
| [ADR-0045](0045-defer-migration-sequence-collision-renumbering.md) | Defer Renumbering of Colliding Migration Sequence Numbers | Accepted (amended 2026-12-21) |
| [ADR-0046](0046-audit-c3-database-session-progressive-migration.md) | Audit C3 — Progressive `IDatabaseSession` Migration With Coexistence | Accepted (amended 2026-12-21) |
| [ADR-0047](0047-module-dependency-policy.md) | Module Dependency Policy | Accepted (amended 2026-12-21) |
| [ADR-0048](0048-ogc-api-styles-and-cross-repo-style-coherence.md) | OGC API – Styles and Cross-Repo Style Coherence | Accepted (amended 2026-12-21) |
| [ADR-0049](0049-single-auth-identity-token-foundation.md) | Single Auth/Identity/Token Foundation Shared by OIDC SSO and GeoServices OAuth2 | Accepted (amended 2026-12-21) |
| [ADR-0051](0051-branch-versioning-storage-model.md) | Branch-Versioning Storage Model (Overlay/Moment Over the Live Base Table) | Accepted (amended 2026-12-21) |
| [ADR-0053](0053-oauth2-client-credentials-grant.md) | OAuth2 client-credentials grant for service-to-service named clients | Proposed (increments 1-4 implemented; amended 2026-12-21) |
| [ADR-0054](0054-evidence-based-feature-catalog.md) | Evidence-based feature catalog (generated, drift-gated capability map) | Accepted (amended 2026-12-21) |
| [ADR-0056](0056-mcp-redesign-unified-governed-surface.md) | MCP redesign — unified, client-agnostic, governed surface (sequencing plan) | Proposed (amended by ADR-0081, 2026-12-21) |
| [ADR-0058](0058-unified-capability-registry-single-source-of-truth.md) | Unified Capability Registry as Single Source of Truth for MCP, Spec Conformance, and Studio AI | Accepted (amended by ADR-0081, 2026-12-21) |
| [ADR-0059](0059-first-release-scope-and-fix-forward-operate-model.md) | First-release scope and fix-forward operate model | Accepted (amended 2026-12-21) |
| [ADR-0060](0060-two-plane-operability-architecture.md) | Two-plane operability architecture — substrate-neutral executors over a unified catalog | Proposed (amended 2026-12-21) |
| [ADR-0061](0061-mcp-native-elicitation-mapping.md) | Map the clarification envelope onto MCP-native elicitation | Accepted |
| [ADR-0062](0062-graduated-ops-autonomy-policy.md) | Graduated autonomy policy for ops findings | Accepted |
| [ADR-0063](0063-custom-code-execution-is-aws-batch-only.md) | Custom-code (custom GP tool) execution is AWS-Batch-only | Accepted (amended 2026-12-21) |
| [ADR-0064](0064-geoprocessing-destructive-plan-approval-lane.md) | Geoprocessing Destructive-Plan Approval Lane (Fail-Closed Classifier + Control-Plane Proposal Reuse) | Accepted (amended 2026-12-21) |
| [ADR-0065](0065-imageserver-photogrammetric-analytics.md) | ImageServer Photogrammetric Tie-Point and 3D Measurement Analytics | Accepted |
| [ADR-0066](0066-mcp-evidence-vs-intelligence-boundary.md) | Evidence-vs-Intelligence Boundary for the Open MCP Surface | Accepted (amended by ADR-0081, 2026-12-21) |
| [ADR-0067](0067-plugin-data-store-and-output-format-extension-points.md) | Plugin Data-Store and Output-Format Extension Points | Accepted (amended 2026-12-21) |
| [ADR-0068](0068-optional-jwt-access-tokens-and-introspection.md) | Optional JWT access tokens + RFC 7662 introspection for the OAuth2 surface | Accepted (amended 2026-12-21) |
| [ADR-0070](0070-job-submitter-security-context-carrier.md) | Carry the submitter's claim snapshot — not a materialized predicate — onto background jobs | Accepted (amended 2026-12-21) |
| [ADR-0074](0074-evidence-driven-ci-pipeline.md) | Evidence-driven CI pipeline | Proposed (amended 2026-12-21) |
| [ADR-0075](0075-ui5-web-components-application-chrome.md) | UI5 Web Components for Application Chrome, Vega-Lite for Charting | Accepted (amended 2026-12-21) |
| [ADR-0078](0078-3d-scene-architecture.md) | 3D Scene Architecture — Canonical 3D Tiles, I3S Projection, and Runtime Resolution | Accepted (amended 2026-12-21) |
| [ADR-0079](0079-protocol-route-scoping.md) | A protocol's route is scoped by its own addressable unit | Accepted |
| [ADR-0080](0080-fair-core-license.md) | Adopt the Fair Core License (FCL-1.0-ALv2) | Accepted (amended 2026-12-21) |
| [ADR-0081](0081-supersede-studio-skills-primary-agent-sdk.md) | Supersede Studio and App-Building MCP Interfaces; Adopt Compile-Gated SDK Skills as the Primary Agent-Enabling Standard | Accepted |
| [ADR-0082](0082-postgres-control-plane-state.md) | PostgreSQL holds all shared state; Redis is removed | Proposed (implemented; amended 2026-12-21) |
| [ADR-0083](0083-cdn-is-the-shared-cache.md) | The CDN is the shared cache | Proposed (implemented; amended 2026-12-21) |
| [ADR-0084](0084-task-first-asset-management.md) | Task-first asset management on ordinary layers | Proposed (amended 2026-12-21) |
| [ADR-0085](0085-postgres-realtime-event-log.md) | Cross-node realtime runs on a PostgreSQL event log behind one fan-out provider | Proposed (implemented; amended 2026-12-21) |
| [ADR-0086](0086-one-generation-for-configuration-and-caches.md) | One source of truth and one generation number for configuration and caches | Accepted (amended 2026-12-21) |
| [ADR-0087](0087-native-client-protocols.md) | Native client protocols are gRPC and cloud-native files; OGC API and GeoServices REST are compatibility surfaces | Proposed (amended 2026-12-21) |
| [ADR-0088](0088-explicit-datum-selection-and-observation-epochs.md) | Explicit datum selection and observation epochs | Accepted |
| [ADR-0089](0089-one-operation-definition.md) | One operation definition for governed transports and recovery | Proposed (amended 2026-12-21) |
| [ADR-0091](0091-one-write-concurrency-model-across-protocols.md) | One write-concurrency model across protocols | Proposed |
| [ADR-0092](0092-image-layer-empty-schema-fields.md) | Keep `schemaFields` empty on `res-image-layer-*` raster resources | Accepted |
| [ADR-0093](0093-two-step-schema-migrations.md) | Two-step schema migrations | Accepted |
| [ADR-0094](0094-one-first-party-field-sync-contract.md) | One first-party field sync contract | Proposed (renumbered from duplicate ADR-0088) |
| [ADR-0095](0095-unified-test-standard.md) | Unified Test Standard and Enforceable Verification Policy | Accepted |
| [ADR-0096](0096-postgres-job-substrate.md) | PostgreSQL is the durable job substrate | Proposed (implemented; renumbered from ADR-0081) |
| [ADR-0097](0097-first-upgradable-release.md) | The first upgradable release | Accepted |
