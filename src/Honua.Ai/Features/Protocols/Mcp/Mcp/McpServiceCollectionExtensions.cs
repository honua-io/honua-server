// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.AiBuilder;
using Honua.Ai.AiBuilder.Planning;
using Honua.Ai.Grounding;
using Honua.Ai.Protocols.Mcp.Mrtr;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Ai.Protocols.Mcp.Studio;
using Honua.Ai.Protocols.Mcp.Tools;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Reporting.Abstractions;
using Honua.Core.Features.Studio.Drafts;

namespace Honua.Ai.Protocols.Mcp;

internal static class McpServiceCollectionExtensions
{
    internal static IServiceCollection AddMcpSessionManager(this IServiceCollection services)
    {
        // Streamable-HTTP session registry. A process-wide
        // singleton constructed via a factory so it picks up the configured
        // lifecycle bounds and the host TimeProvider (defaults to
        // TimeProvider.System when none is registered). A host with a system
        // database registers the shared IMcpSessionStore, so a session negotiated
        // on any instance is honoured by every instance; without one the registry
        // is in-memory on a single instance and stateless on a multi-instance host.
        services.TryAddSingleton(McpMrtrRuntime.Create);
        services.TryAddSingleton(static sp =>
        {
            var options = sp.GetRequiredService<IOptions<McpOptions>>().Value;
            var timeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System;
            var store = sp.GetService<IMcpSessionStore>();

            // Without a store, a host that runs as several instances (Lambda, a
            // MultiNode deployment) mints signed self-describing session ids so any
            // instance can serve a session another minted.
            var selection = McpSessionModeResolver.Resolve(
                options,
                store is not null,
                sp.GetService<IConfiguration>(),
                Environment.GetEnvironmentVariable);
            var statelessTokens = selection.SigningSecret is { } secret
                ? new McpStatelessSessionTokens(secret, options.StatelessSessionLifetime, timeProvider)
                : null;
            var logger = sp.GetService<ILogger<McpSessionManager>>();
            if (logger is not null)
            {
                if (selection.Degraded)
                {
                    McpLog.SessionModeDegraded(logger, selection.Reason);
                }
                else
                {
                    McpLog.SessionModeSelected(
                        logger,
                        McpDataAccessSurface.SessionModeName(selection.Mode),
                        selection.Reason);
                }
            }

            return new McpSessionManager(
                options.MaxSessions,
                options.SessionIdleTimeout,
                options.SessionEvictionPolicy,
                timeProvider,
                options.MaxAnonymousSessions,
                store,
                logger,
                statelessTokens,
                options.MaxSessionsPerPrincipal);
        });
        services.AddHostedService(static sp => sp.GetRequiredService<McpSessionManager>());
        return services;
    }

    internal static IServiceCollection AddMcpOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<McpOptions>()
            .Configure<IServiceProvider>(static (options, sp) =>
                options.StatelessSessionFallback =
                    McpOptions.DefaultStatelessSessionFallback(sp.GetService<IHostEnvironment>()))
            .Bind(configuration.GetSection(McpOptions.SectionName));
        return services;
    }

    public static IServiceCollection AddMcpDataAccessSurface(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddGroundingServices(configuration);

        if (services.Any(descriptor => descriptor.ServiceType == typeof(Honua.Ai.StudioAiProxy.StudioAiTranscriptSigner)))
        {
            services.TryAddSingleton<ProposalEvidenceVerifier>();
        }

        // PlanAnalysisTool resolves its IPlanAnalysisService from the
        // deterministic fixture replay. ADR-0076 retired the live,
        // provider-backed planner with the rest of the server-side inference
        // surface, so there is no config-driven lane selection left and CI stays
        // AI-credit-free by construction. Hosts can still call
        // services.Replace(...) after AddMcpDataAccessSurface to force a specific
        // implementation.
        services.AddAiBuilderPlanAnalysis();

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ValidatePlanTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, DryRunPlanTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ValidatePackageTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, PreviewPackageTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ExecutePlanTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, StartProcessTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, SearchStacCatalogTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, CancelJobTool>());

        // Security-hardened STAC search HTTP client: never follows 30x redirects, never inherits
        // ambient proxies, and pins connect-time DNS to public global IP addresses (rejecting
        // loopback, RFC 1918, link-local IMDS, CGNAT 100.64.0.0/10, and IPv6 ULA fd00:ec2::254).
        services
            .AddHttpClient(SearchStacCatalogTool.HttpClientName)
            .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new PinnedDnsConnector(
                    static (host, cancellationToken) => System.Net.Dns.GetHostAddressesAsync(host, cancellationToken),
                    new PinnedDnsFailureMessages(
                        "Allowlisted STAC host resolves to a private, loopback, CGNAT, or unresolvable network address, which is not allowed.",
                        "Unable to establish a connection to the allowlisted STAC host."))
                .CreateHandler(maxConnectionsPerServer: 16));

        // ── MCP capability-breadth tools ──────────────────────────────
        // honua_list_jobs: caller-scoped job enumeration (status filter + cursor
        // paging) over the canonical IGeoprocessingJobService.ListJobsAsync, so an
        // agent can find a queued/stuck job to feed honua_cancel_job. Registered
        // unconditionally alongside honua_cancel_job — both depend only on the
        // IGeoprocessingJobService that is composed before AddMcpDataAccessSurface,
        // and the service enforces the job-read grant + per-job ownership itself.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ListJobsTool>());
        // honua_get_job_results: one job's terminal result package over
        // IGeoprocessingJobService.GetJobResultsAsync. Additive to the
        // honua://jobs/{jobId}/results resource and to honua_list_jobs, which
        // remains the status listing. The service enforces the job-read grant
        // and per-job ownership; an uncomposed job store throws the same
        // GeoprocessingStoreUnavailableException submission tools surface.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, GetJobResultsTool>());
        // (honua_describe_layer is registered below in the Metadata v2 + feature
        // reader gated block, next to honua_query_features.)
        // ──────────────────────────────────────────────────────────────────────

        // honua_publish_service: the authoring/publishing tool. It routes
        // through the canonical IOperationInvoker (operations toolset) →
        // ServicePublishExecutor → ILayerPublishingService rather than
        // reimplementing publish. Registered unconditionally and gated at
        // invocation time: the operations toolset (AddOperationsToolset) is wired
        // later in the server composition root than AddMcpDataAccessSurface, so a
        // descriptor-list check here would never see IOperationInvoker. Instead
        // the tool resolves the invoker per-request and returns a structured
        // "unavailable" handle when no operations toolset is composed — the same
        // pattern the typed governed proposal tools use for the operation gateway.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, PublishServiceTool>());

        // honua_publish_result: promotes a completed analysis job's
        // materialized artifact into a Layer. It resolves the job result
        // package through IGeoprocessingJobService (composed before this method,
        // like every other job-backed tool) and routes the promotion through the
        // same canonical IOperationInvoker (service.publish) as PublishServiceTool.
        // Registered unconditionally and gated at invocation time for the same
        // reason PublishServiceTool is: the operations toolset is composed later
        // than AddMcpDataAccessSurface, so the tool resolves the invoker per-request
        // and returns a structured "unavailable" handle when none is composed.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, PublishResultTool>());

        // Authoring tools (re-founded by ADR-0076):
        // create_map / create_app create Map and App drafts
        // deterministically from structured input through the shared
        // MapDraftFactory / AppDraftFactory in Honua.Core. They
        // make no model call and take no prompt.
        //
        // Both factories arrive by CONSTRUCTOR injection rather than a
        // per-request RequestServices.GetService<T>() lookup, which is the point
        // ADR-0076 argues at length: with a nullable service locator, removing a
        // registration still compiles and leaves the tools advertised but
        // permanently returning capability_unavailable — a half-finished deletion
        // that looks identical to a finished one from outside. A constructor
        // dependency turns the same mistake into a startup failure. The factories
        // are stateless singletons, so a singleton tool can hold them safely
        // (unlike the scoped Studio lifecycle service below).
        //
        // AddStudioDraftFactories is TryAdd-based and idempotent; it is composed
        // here so the MCP surface is self-sufficient regardless of whether the
        // host also composes the Studio slice.
        services.AddStudioDraftFactories();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, CreateMapTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, CreateAppTool>());

        // Studio draft lifecycle + composition tools (composition state IS a
        // lifecycle draft; the browser is a projection). Every tool authorizes
        // against the OperatorResourceType.StudioDraft grant family
        // ("studio-compose") so it can be scoped independently of the existing
        // package-review/authoring grants, and delegates all
        // state changes to IStudioPackageLifecycleService — no lifecycle logic
        // is reimplemented here. Registered unconditionally:
        // AddStudioPackageLifecycle registers IStudioPackageLifecycleService /
        // IStudioPackageValidator as Scoped and, in the real host composition
        // (FeatureRegistrationExtensions.AddServerFeatures), runs AFTER this
        // method — the same ordering CreateMapTool/CreateAppTool
        // already handle for their own later-registered generation services.
        // A descriptor-list gate here would therefore never see the lifecycle
        // service and silently drop the tools; instead, each tool resolves it
        // per-request from httpContext.RequestServices (never via constructor
        // injection, which would make a singleton tool a captive dependency
        // on a scoped service) and throws a structured, retryable
        // GeoprocessingStoreUnavailableException if the host never composed
        // Studio persistence at all.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, CreateStudioDraftTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, GetStudioDraftTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, UpdateStudioDraftTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ValidateStudioDraftTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, PreviewStudioDraftTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, SaveStudioVersionTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, GetStudioVersionTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ListStudioItemsTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ListStudioVersionsTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ReopenStudioVersionTool>());

        // Composition mutation (REQ-002): a small, bounded set of tools for
        // map/app-family drafts, taxonomy-aligned with the honua-sdk-js
        // agent-tools vocabulary (src/agent-tools/index.ts: addLayer,
        // setViewport) plus style/widget verbs that vocabulary does not
        // (yet) expose client-side. Each tool patches the draft envelope
        // through StudioCompositionBodyEditor (a pure, side-effect-free
        // transform) and pushes the result through the same
        // generation-checked UpdateDraftAsync path as honua_studio_update_draft.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, AddStudioLayerTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, RemoveStudioLayerTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, SetStudioLayerStyleTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, SetStudioLayerVisibilityTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, SetStudioMapStyleTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, SetStudioViewTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, AddStudioWidgetTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, RemoveStudioWidgetTool>());

        // Declarative interactions (geospatial-mcp ADR-0030, composition profile):
        // the reference implementation of the standard's bind_interaction /
        // remove_interaction. They mutate presentation wiring only — no source
        // records are touched, so neither is a mutation-profile tool (ADR-0028
        // is unaffected) — and they ride the same editor + generation-checked
        // UpdateDraftAsync path as every other composition tool above.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, BindStudioInteractionTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, RemoveStudioInteractionTool>());

        // Composition controls (geospatial-mcp ADR-0031, composition profile): the
        // reference implementation of the standard's add_control / remove_control.
        // Controls are a peer collection to layers/widgets — input affordances that
        // emit `change` and are what a `control:{id}` interaction reference resolves
        // against — and, like the interaction tools, they mutate presentation wiring
        // only through the shared editor + generation-checked UpdateDraftAsync path.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, AddStudioControlTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, RemoveStudioControlTool>());

        // Publication intent ONLY (REQ-003/REQ-009): no publish/share/embed
        // execution tool exists on the agent surface. This is the sole
        // publish-adjacent tool and it never moves a current/published
        // pointer — see ProposeStudioPublicationTool's doc comment.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ProposeStudioPublicationTool>());

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, PlanAnalysisTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, GroundCandidatesTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ClarifyIntentTool>());

        // Platform-operations observability tools are read-only adapters
        // over the admin ops-health/findings/alert/timeline surfaces. The server
        // composition root registers IMcpOpsObservabilityReader after the same
        // ops-read/admin authorization dependencies as the REST endpoints, so
        // this gate keeps tools/list honest in minimal hosts and unit-test
        // compositions.
        if (services.Any(d => d.ServiceType == typeof(IMcpOpsObservabilityReader)))
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, OpsHealthTool>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, OpsFindingsTool>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, AlertEventsTool>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, OperateEventsTool>());
        }

        // Job diagnosis tools read the admin job diagnostics projection through
        // IMcpJobDiagnosticsReader, which the server composition root registers next to the
        // ops-observability reader. The same gate keeps tools/list honest in minimal hosts.
        if (services.Any(d => d.ServiceType == typeof(IMcpJobDiagnosticsReader)))
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, DiagnoseJobTool>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, JobEvidenceTool>());
        }

        // Platform-ops tools are thin MCP adapters over the deploy
        // control-plane read/proposal seams. Tool advertisement is gated on the
        // host providing the server-side reader, so minimal compositions stay truthful.
        if (services.Any(d => d.ServiceType == typeof(IMcpPlatformOpsReader)))
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, PlatformReleaseStatusTool>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, DeployOperationsTool>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, SupportedOperationKindsTool>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ProposeRollbackTool>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ProposeFindingTool>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ProposeDeployPlanTool>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ProposeDeployOperationTool>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ProposeMetadataReleaseTool>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ProposePlatformReleaseConvergenceTool>());
        }

        // honua_list_capabilities: a self-describing manifest of the live
        // tool/resource surface for a cold client LLM. Registered unconditionally
        // because it only reflects whatever catalog the composition wired — it has
        // no external service dependency and never advertises an empty capability
        // it cannot back.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, Discovery.ListCapabilitiesTool>());

        // Geocode/route tools are only advertised when the host
        // composition has wired the underlying canonical services (AddGeocoding
        // / AddRouting run before AddMcpDataAccessSurface in the server
        // composition root). Checking the descriptor list here keeps
        // tools/list honest: hosts without the capability never advertise a
        // tool that could only fail at invocation time, and tests that call
        // AddMcpDataAccessSurface in isolation keep working.
        if (services.Any(d => d.ServiceType == typeof(Honua.Geocoding.Features.Geocoding.Abstractions.IGeocodeCoordinatorService)))
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, GeocodeTool>());

            // honua_geocode_addresses: batch companion to honua_geocode_address,
            // same canonical coordinator, so the same capability gate applies.
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, GeocodeAddressesTool>());
        }

        // honua_ingest_dataset: inline CSV/GeoJSON → catalog table through the
        // canonical IFileImportService pipeline (the REST admin import service).
        // Gated on the import service being wired (the Postgres provider
        // registers it before AddMcpDataAccessSurface) so tools/list stays honest
        // in compositions without an import-capable data provider.
        if (services.Any(d => d.ServiceType == typeof(Honua.Core.Features.FileImport.Abstractions.IFileImportService)))
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, IngestDatasetTool>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, IngestJobArtifactTool>());
        }

        if (services.Any(d => d.ServiceType == typeof(Honua.Routing.Features.Routing.Abstractions.IRoutingProvider)))
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, RouteTool>());
        }

        if (services.Any(d => d.ServiceType == typeof(Honua.Core.Features.Scene.Abstractions.ISceneCatalogReader)))
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, SceneTools.SceneListTool>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, SceneTools.SceneGetTool>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, SceneTools.SceneResolveTool>());
        }

        // Catalog-discovery and feature-query tools (#1xxx) are thin adapters
        // over the canonical Metadata v2 graph and the shared feature-query
        // pipeline. They are only advertised when the host composition has wired
        // IMetadataV2GraphProvider (the same provider that backs /rest/services
        // and FeatureServer query). Gating keeps tools/list honest in tests that
        // call AddMcpDataAccessSurface in isolation without a data provider.
        if (services.Any(d => d.ServiceType == typeof(Honua.Core.Features.Metadata.Abstractions.IMetadataV2GraphProvider)))
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, MapTools.ListLayersTool>());

            // honua_resolve_entity: NL/text → ranked service/layer refs over
            // the same Metadata v2 catalog ListLayersTool reads, so it is gated on
            // the same provider being wired.
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, Discovery.ResolveEntityTool>());

            if (services.Any(d => d.ServiceType == typeof(Honua.Core.Features.FeatureStore.Abstractions.IFeatureReader)))
            {
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, MapTools.QueryFeaturesTool>());

                // honua_describe_layer: a layer's field schema + row count
                // + CRS/extent. Reads the same Metadata v2 graph (schema) and shared
                // IFeatureReader (row count) as honua_query_features, so it is gated
                // on the same two capabilities being composed.
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, MapTools.DescribeLayerTool>());
            }

            // NO feature-mutation tool is registered here BY DESIGN. Honua does
            // not support AI operational data editing: the MCP surface deliberately
            // exposes no feature-edit verb (no honua_edit_features), per ADR-0028
            // (docs/internal/contributor/adr/0028-ai-data-editing-not-allowed.md),
            // founder-reaffirmed 2026-07-06. The shared edit/transaction pipeline
            // (IEditProcessor + IFeatureWriter.ApplyEditsAsync) remains for the
            // human-facing protocol adapters (FeatureServer applyEdits, OGC API
            // Features, WFS Transaction, OData CRUD, admin) — it is intentionally
            // NOT projected onto any AI/MCP tool. Do not reintroduce an MCP edit
            // tool without reversing ADR-0028.

            // The map-render tool additionally needs the canonical raster
            // renderer (the same IRasterMapRenderer the OGC API Maps / MapServer
            // export / WMS GetMap surfaces drive).
            if (services.Any(d => d.ServiceType == typeof(Honua.Core.Features.Raster.Abstractions.IRasterMapRenderer)))
            {
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, MapTools.RenderMapTool>());
            }

            // Styling tools (ADR-0048): honua_get_style (read the StyleRef
            // for a layer/style over the OGC API - Styles surface) and
            // honua_apply_style_preset (bind a catalog styleId as a layer's
            // primary/default style, persisting through the styleId-keyed
            // IStyleCatalog + Metadata v2 graph). Thin adapters over the same
            // canonical style seams the /ogc/styles endpoints drive. Registered
            // alongside the catalog tools (they resolve IStyleCatalog /
            // IMetadataV2StyleGraphSync / IOgcStyleProjection per request and
            // return a structured store-unavailable result if a host wired the
            // metadata graph without the style catalog).
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, MapTools.GetStyleTool>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, MapTools.ApplyStylePresetTool>());
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, JobStatusResource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, JobResultsResource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, ProposalStatusResource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, WorkspaceResource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, ProcessCatalogResource>());

        // honua://catalog/features (ADR-0054): the evidence-based feature
        // catalog. Registered in the default composition (unlike the promotion
        // resources) because it serves a static, embedded, drift-gated artifact —
        // it has no runtime persistence dependency and cannot advertise an empty
        // or stale surface.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, FeatureCatalogResource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, TemporaryFileResource>());

        if (services.Any(d => d.ServiceType == typeof(IMcpOpsObservabilityReader)))
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, OpsHealthResource>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, OpsFindingsResource>());
        }

        // Only advertise the report resource when the host has actually wired
        // IAnalysisReportService. AddAnalysisReporting is the canonical
        // registrar and is gated on Reporting:Enabled; checking for the
        // service here covers both the disabled-feature case and tests that
        // call AddMcpDataAccessSurface in isolation.
        if (services.Any(d => d.ServiceType == typeof(IAnalysisReportService)))
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, AnalysisReportResource>());
        }

        services.TryAddSingleton<McpDataAccessSurface>();

        // Access audit records are written by one background writer in batches, so MCP
        // calls never queue on the audit chain lock.
        services.TryAddSingleton<McpAccessAuditQueue>();
        services.AddHostedService(static sp => sp.GetRequiredService<McpAccessAuditQueue>());

        // MCP transport + session-lifecycle options (A3 hardening):
        // server-initiated GET-stream toggle, idle TTL, session cap, and eviction
        // policy. Bound from the `Mcp` section; defaults live on McpOptions.
        services.AddMcpOptions(configuration);

        services.AddMcpSessionManager();

        // A bearer token admitted on a session's initialize (or on a
        // refreshed-token request that session accepted) may be reused on that session
        // under token replay protection; reuse anywhere else stays a replay.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<
            Honua.Infrastructure.Authentication.ITokenReplayScopeResolver,
            McpTokenReplayScopeResolver>());

        // Server-push notifications over the session SSE stream:
        // the publisher builds notifications/message + */list_changed frames and
        // enqueues them onto the owning session; the progress bridge polls the
        // canonical job runtime and forwards progress to the session that started
        // the job. Both are process-wide singletons.
        services.TryAddSingleton<IMcpNotificationPublisher>(sp => new McpNotificationPublisher(
            sp.GetRequiredService<McpSessionManager>(),
            sp.GetRequiredService<ILogger<McpNotificationPublisher>>(),
            McpRealtimeStream.ResolveFanout(sp)));
        services.TryAddSingleton<McpJobProgressBridge>();

        // ADR-0058 B2: bind the served /mcp catalog to the unified
        // capability registry as its single source of truth. The registry is the
        // provenance the honua_list_capabilities projection and the geospatial-mcp
        // manifest emitter read; the startup composition check
        // (Capabilities:RegistryBinding, default on) fails fast if the served
        // surface ever diverges from the registry roster.
        services.AddCapabilityRegistry();
        services.AddOptions<CapabilityRegistryBindingOptions>()
            .Bind(configuration.GetSection(CapabilityRegistryBindingOptions.SectionName));
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, McpRegistryBindingStartupCheck>());

        // Server-authored workflow discovery views. The options
        // carry only the server/profile leg of the negotiation contract (the
        // default view for a session that negotiates none); the views themselves
        // are derived from the canonical live catalog, never configured. With the
        // default (no default view) tools/list is byte-for-byte unchanged.
        services.AddOptions<Views.McpWorkflowViewOptions>()
            .Bind(configuration.GetSection(Views.McpWorkflowViewOptions.SectionName));
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, Views.McpWorkflowViewChangeNotifier>());

        return services;
    }

    public static IServiceCollection AddMcpPublishedOperationTools(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<McpPublishedOperationOptions>()
            .Bind(configuration.GetSection(McpPublishedOperationOptions.SectionName));

        // Param-keyed deterministic result cache (shared across every published tool)
        // and the catalog-backed tool source the operator surface merges into
        // tools/list / tools/call.
        services.TryAddSingleton<Tools.IPublishedOperationCache, Tools.PublishedOperationCache>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<Tools.IMcpToolSource, Tools.PublishedOperationToolSource>());

        return services;
    }

    public static IServiceCollection AddMcpCatalogPublicationSurface(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, PublishedServiceResource>(provider =>
            new PublishedServiceResource(
                provider.GetService<Honua.Core.Features.Publishing.Abstractions.IPublishedServiceStore>(),
                provider.GetService<Honua.Core.Features.Deployment.Abstractions.IDeploymentStore>(),
                provider.GetRequiredService<Honua.Geoprocessing.IGeoprocessingJobService>(),
                provider.GetRequiredService<ILogger<PublishedServiceResource>>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, PromotionSurfaceIndexResource>(provider =>
            new PromotionSurfaceIndexResource(
                provider.GetService<Honua.Core.Features.Publishing.Abstractions.IPublishedServiceStore>(),
                provider.GetService<Honua.Core.Features.Deployment.Abstractions.IDeploymentStore>(),
                provider.GetRequiredService<Honua.Geoprocessing.IGeoprocessingJobService>(),
                provider.GetRequiredService<ILogger<PromotionSurfaceIndexResource>>())));
        return services;
    }

    public static IServiceCollection AddMcpPromotionSurface(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, PublishedServiceResource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, DeploymentResource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, MapResource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, AppResource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpResource, PromotionSurfaceIndexResource>());

        return services;
    }
}
