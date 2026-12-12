---
type: reference
title: "ADR-0081: Supersede Studio and App-Building MCP Interfaces"
description: "Architecture decision retiring Studio and app-building MCP tools in favor of compile-gated SDK Skills and honua_publish_map."
---
# ADR-0081: Supersede Studio and App-Building MCP Interfaces; Adopt Compile-Gated SDK Skills as the Primary Agent-Enabling Standard

## Status

Accepted (2026-12-12).

- **Supersedes:**
  - ADR-0007 (Embedded visual style editor implemented in `honua-studio`)
  - ADR-0069 (Bridge forms and analysis persistence into the Studio package lifecycle — native `IFormPackageStore` and `IAnalysisContentStore` remain intact and authoritative)
  - ADR-0077 (Studio browser AI proxy model routing default)
  - Console ADR-0002 (Realtime Studio and shared agent workspace — superseded by Companion Console ADR-0003)
- **Amends:**
  - ADR-0056, ADR-0058, and ADR-0066 — tightens the MCP surface boundary strictly to server data access, catalog discovery, publishing, geoprocessing, and operations; app/dashboard composition is removed from MCP.
  - ADR-0076 — strengthens the server compliance posture from "no inference of its own (proxy allowed)" to **"no model inference and no outbound LLM proxying at all."**

## Context

Honua previously built a visual and agent-driven application builder ("Studio") across `honua-studio`, `honua-console`, `honua-server`, `honua-sdk-js`, and `honua-sdk-dotnet`. Under that architecture, an AI agent created maps and dashboards by streaming closed-vocabulary composition operations (`honua_studio_add_layer`, `honua_studio_add_widget`, `honua_studio_bind_interaction`, `honua_create_app`, `honua_create_map`, etc.) over MCP against a server-managed draft/op-log lifecycle (`IStudioPackageStore`), rendered inside an embedded browser workspace backed by a server-hosted LLM relay (`StudioAiProxy`).

In practice, that architecture carried four structural costs:

1. **Closed-vocabulary ceiling.** Every new layout, chart, map projection, interaction rule, mobile gesture, or visual theme required coordinated schema changes across `honua-server`, `honua-studio`, `honua-console`, and SDK clients. Generated apps converged visually and hit hard walls on complex real-world requirements (3D globe relief, multi-pane synchronized comparison, offline mobile field queues, bivariate spatial statistics, STAC imagery browsers, custom what-if modeling).
2. **Severe cross-repo maintenance tax.** Studio accumulated 550+ source files across server and UI repositories plus dedicated SDK packages (`Honua.Sdk.Studio`, JS Studio/agent packages) and bespoke end-to-end browser harnesses, duplicating capabilities already better served by standard web, mobile, and data-science toolchains.
3. **Unnecessary server AI proxy surface.** `StudioAiProxy` (`POST /api/v1/studio/ai/chat`) kept provider adapters (Anthropic, Bedrock, OpenAI-compatible), transcript signing, and outbound LLM network egress inside `honua-server` solely to let a browser chat panel drive Studio.
4. **Empirical superiority of Skills + Ergonomic SDKs.** Controlled blind cold-start evaluations of the redesigned declarative JS SDK (`@honua/sdk` + `@honua/ui`) paired with concise compile-gated `skills/*.md` achieved `93-100/100` anti-mockup visual and functional fidelity across 20+ distinct spatial application archetypes, `100%` first-try TypeScript compilation, `0` runtime errors, `1.9x-2.5x` faster time-to-first-build, and `-53%` to `-80%` less glue code — while emitting standard, maintainable, unconstrained application code.

Meanwhile, server-side **data, catalog, publishing, styling, geoprocessing, and operations** capabilities remain essential: operators and coding agents still need to ingest datasets, publish layers and services, apply canonical MapLibre styles, render server-side maps, execute geoprocessing plans, and publish hosted map/content routes.

## Decision

1. **Retire Studio and remove all app-building MCP interfaces.**
   - Remove all `honua_studio_*` MCP tools, the draft-package MCP tools (`honua_create_app`, `honua_create_map`, `honua_preview_package`, `honua_validate_package`) and their draft resources (`honua://maps/{mapId}`, `honua://apps/{appId}`), `StudioAiProxy`, the `/api/v1/studio/*` lifecycle endpoints, `IStudioPackageStore` and its Forms/Analysis bridges, `StudioMapCollaboration`, and saved-map op-log collaboration.
   - Leave native domain stores (`IFormPackageStore`, `IAnalysisContentStore`, `IContentPublicationService`, `IFeatureLockService`) and native server publishing/styling surfaces (`/api/v1/admin/layers`, `/api/v1/admin/services`, `/ogc/styles`, `/ogc/maps`, `/api/v1/console/content`, `/api/v1/console/publications`) completely intact.
   - Drop retired `studio_*`, `saved_map_*`, `studio_map_*`, and `package_drafts` PostgreSQL tables in a single forward-only DbUp migration (`263_RetireStudioTables.sql`) without modifying historical migrations.
2. **Preserve a focused Server Control-Plane & Publishing MCP surface.**
   - `honua-server`'s MCP server (`McpDataAccessSurface`) strictly exposes **server capabilities** — catalog/layer discovery, feature queries, geocoding, routing, dataset ingestion, service/layer/result publishing (`honua_publish_service`, `honua_publish_result`, `honua_admin_layer_publish`), canonical style application & map rendering (`honua_get_style`, `honua_apply_style_preset`, `honua_render_map`), geoprocessing jobs, platform ops, and a thin `honua_publish_map` tool backed directly by `IContentPublicationService`.
   - MCP is **never** used to author frontend layouts, widgets, UI state graphs, or application code.
3. **Declare Compile-Gated SDK Skills + Eval-Driven Optimization as the primary agent-enabling standard for all Honua SDKs** (`honua-sdk-js`, `honua-sdk-dotnet`, `honua-sdk-python`, `honua-mobile`).
   Every Honua SDK MUST:
   - Ship concise, task-oriented `skills/*.md` files directly in the repository and package distribution, installable via a lightweight CLI/copy step (no app-building MCP server required).
   - Compile-gate or type-check every code snippet inside `skills/*.md` in CI so skills can never drift from the live SDK API.
   - Optimize the SDK surface itself whenever agents struggle rather than bloating prompts or adding wrapper protocols.
   - Maintain a vendor-neutral automated evaluation suite (`eval/`) measuring first-try compile rate, runtime error rate, visual/functional fidelity, time-to-first-build, and glue LOC across representative domain scenarios.
4. **Unconditional zero-LLM server posture.**
   - With `StudioAiProxy` removed, `honua-server` performs **no model inference and no outbound LLM proxying**. All agentic coding and orchestration runs in the developer's or operator's chosen agent environment against Honua SDKs and server APIs.

## Consequences

### Positive

- Eliminates the Studio app-builder, draft-package composition, and outbound LLM proxy complexity from `honua-server`.
- Removes all outbound LLM credentials, proxy adapters, and transcript-signing complexity from `honua-server`.
- Removes the closed-vocabulary ceiling: agents build arbitrary, high-craft web, mobile, backend, and analytics applications using real SDK code.
- Preserves 100% of native Forms, Analysis, Geoprocessing, OGC Styles/Maps, Service/Layer Publishing, Feature Locks, and Console Content Publications with zero data migration or data loss.
- Unifies agent-enablement across all Honua SDK ecosystems under one lightweight, CI-verified mechanism (`skills/` + `eval/`).

### Negative / Trade-offs

- Browser-only visitors without a local or external coding agent no longer have an embedded WYSIWYG/chat app builder inside `honua-console`. Console focuses squarely on **server administration, catalog/data management, layer/service/style/map publishing, content publication lifecycle, jobs, and operations**.
- Operators who previously persisted drafts exclusively in `studio_*` tables drop those tables via `263_RetireStudioTables.sql` (native `form_packages`, `analysis_content_*`, and `console_publications` are unaffected).
- SDK teams own ongoing curation of `skills/*.md` and `eval/` suites as first-class release artifacts alongside unit and integration tests.
