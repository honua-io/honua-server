// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Net;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Orchestration.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.FileStorage;
using Honua.Geoprocessing.CustomCode;
using Honua.Geoprocessing.Execution;
using Honua.Geoprocessing.LocalRunner;
using Honua.Infrastructure.Abstractions;
using Honua.Infrastructure.Security.Admission;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Honua.Geoprocessing.Inference;

namespace Honua.Geoprocessing;

internal static class GeoprocessingServiceCollectionExtensions
{
    private static readonly PinnedDnsFailureMessages InferencePinnedFailures = new(
        "Imagery inference host resolves to a private, loopback, or unresolvable network address, which is not allowed.",
        "Unable to establish a connection to the imagery inference host.");

    private static readonly string[] RemoteSourceProcessIds =
    [
        "source.honua-layer",
        "source.esri-featureserver",
        "source.ogc-features",
        "source.wfs",
        "source.postgis",
    ];

    public static IServiceCollection AddGeoprocessing(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // Workspace lifecycle
        services
            .AddOptions<WorkspaceOptions>()
            .Bind(configuration.GetSection(WorkspaceOptions.SectionName))
            .ValidateOnStart();

        services.AddSingleton<IValidateOptions<WorkspaceOptions>, WorkspaceOptionsValidator>();

        services.AddSingleton<IRetentionPolicyEvaluator, RetentionPolicyEvaluator>();
        services.AddSingleton<IConfigurationDocumentationContributor, GeoprocessingConfigurationDocumentationContributor>();
        services.TryAddSingleton(TimeProvider.System);

        // Lifecycle orchestration and cleanup require concrete store implementations.
        // Guard registration so the hosted service does not throw at startup when
        // IWorkspaceStore / IArtifactStore are absent on a non-workspace provider.
        if (services.Any(d => d.ServiceType == typeof(IWorkspaceStore))
            && services.Any(d => d.ServiceType == typeof(IArtifactStore)))
        {
            services.AddScoped<IWorkspaceLifecycleService, WorkspaceLifecycleService>();

            // Workspace cleanup is a PERIODIC tick (bucket-b). Its sweep is idempotent (acts on
            // TTL/expiry state via a fresh scope), so the scheduled-tick handler is registered in
            // BOTH modes; the in-process timer is hosted only under TriggerMode=Poll (default,
            // on-prem), keeping that path byte-for-byte unchanged.
            services.TryAddSingleton<WorkspaceCleanupService>();
            services.AddSingleton<IScheduledTickHandler, WorkspaceCleanupScheduledTickHandler>();
            if (ControlPlaneTriggerModeResolver.ShouldHostInProcessTimers(configuration))
            {
                services.AddHostedService(sp => sp.GetRequiredService<WorkspaceCleanupService>());
            }
        }

        // Built-in process catalog + release-pinned GPU pack catalog (feature/edition gated, off by default)
        services
            .AddOptions<Honua.Core.Configuration.GpuPacksOptions>()
            .Bind(configuration.GetSection(Honua.Core.Configuration.GpuPacksOptions.SectionName))
            .ValidateOnStart();
        services.TryAddSingleton<BuiltInProcessCatalog>();
        services.TryAddSingleton(sp => new PackReleaseProcessCatalog(
            sp.GetRequiredService<ProcessRelease.IGpProcessReleaseStore>(),
            sp.GetRequiredService<IOptionsMonitor<Honua.Core.Configuration.GpuPacksOptions>>(),
            sp.GetService<ILicenseEntitlementService>())
        {
            Logger = sp.GetService<ILogger<PackReleaseProcessCatalog>>(),
        });
        services.TryAddSingleton<IProcessCatalog, CompositeProcessCatalog>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, PackReleaseProcessCatalogWarmupService>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IExecutionJobRetryGuard, CustomCodeArtifactRetryGuard>());

        // Exposes the canonical plan validator's presence-based (including conditional)
        // input requirements so translation/migration tooling cannot certify a mapping
        // the submit path would reject.
        services.TryAddSingleton<IProcessConditionalInputProbe, ProcessConditionalInputProbe>();

        // Usage-ranked GP tool tiering telemetry. Real, queryable,
        // process-local store the dispatcher records into and an admin view ranks.
        services.TryAddSingleton<IProcessUsageTelemetry, InMemoryProcessUsageTelemetry>();

        if (services.TryAddPostgresExecutionJobStore(configuration))
        {
            services.TryAddSingleton<IGeoprocessingResultPackageStore, PostgresGeoprocessingResultPackageStore>();
        }

        // Execution admission controls — rate, concurrency, cost, backpressure
        services
            .AddOptions<ExecutionAdmissionOptions>()
            .Bind(configuration.GetSection(ExecutionAdmissionOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<ExecutionAdmissionOptions>, ExecutionAdmissionOptionsValidator>();

        services.TryAddSingleton<IExecutionAdmissionEvaluator, ExecutionAdmissionEvaluator>();
        // One coordinator per process: the Hosting type's local gate serializes this node, and
        // with a composed lease store its shared lease serializes the admission window
        // cluster-wide. TryAdd so a tiles registration of the same singleton
        // is reused instead of constructing a second local gate.
        services.TryAddSingleton<ExecutionAdmissionCoordinator>();

        // Cohesive sub-services the shared job service delegates to (authorization/approval,
        // admission+queue+workload+backend dispatch, the custom-code submit-token gate, and
        // raster-input/result-package artifacts). Registered as singletons so the production
        // GeoprocessingJobService constructor binds them; their own optional collaborators
        // resolve to null/empty when the backing infrastructure is absent.
        services.TryAddSingleton<GeoprocessingJobAuthorizer>();
        // Submit-time per-layer read gate. Prefers the ambient request to
        // reach the shared access pipeline (grants, tenant scope, metadata snapshot), so
        // the accessor is registered here rather than assumed from the host wiring; the
        // IServiceScopeFactory the container always provides covers contextless
        // (workflow/background) submissions, which are evaluated against the submitting
        // principal over a fresh scope rather than denied outright.
        services.AddHttpContextAccessor();
        services.TryAddSingleton<GeoprocessingLayerAccessGuard>();
        services.TryAddSingleton(static provider => new GeoprocessApprovalServices(
            provider.GetService<IOperationGateway>(),
            provider.GetService<IOperationEnvelopeFactory>(),
            provider.GetService<IJobSecurityContextSealer>())
        {
            OpenAgentPlans = CreateOpenAgentPlans(provider),
        });
        services.TryAddSingleton<RuntimeProfileAvailability>();
        services.TryAddSingleton<GeoprocessingJobDispatcher>();
        services.TryAddSingleton<CustomCodeJobSubmissionGate>();
        services.TryAddSingleton<ICustomCodeArtifactIngestor, CustomCodeArtifactIngestor>();
        // Process release bindings: in-process store unless the host registers
        // the durable one; the admission resolver and environment facts bind to whichever is live.
        services.TryAddSingleton<ProcessRelease.IGpProcessReleaseStore, ProcessRelease.InMemoryGpProcessReleaseStore>();
        services.TryAddSingleton<ProcessRelease.GpProcessReleaseAdmission>();
        services.TryAddSingleton<ProcessRelease.GpProcessReleaseEnvironmentResolver>();
        services.TryAddSingleton<GeoprocessingJobArtifactService>();

        // Referenced raster outputs: opt-in staged output store, the
        // idempotent post-success COG-catalog registrar, and the orphan sweeper that
        // reconciles staged-but-unpublished and expired staging. The sweeper follows
        // the WorkspaceCleanup dual-mode pattern: its idempotent tick handler is
        // registered whenever the staging store and job store exist, while the
        // in-process timer is hosted only under TriggerMode=Poll — so event-triggered
        // (serverless) deployments still reclaim staged outputs via the scheduled
        // tick dispatcher.
        services.AddGeoprocessingOutputStaging(configuration);
        services.TryAddSingleton<GeoprocessingRasterOutputRegistrar>();
        services.TryAddSingleton<IStagedRasterImportCoordinator, StagedRasterImportCoordinator>();
        if (services.Any(d => d.ServiceType == typeof(IGeoprocessingOutputObjectStore))
            && services.Any(d => d.ServiceType == typeof(IExecutionJobStore)))
        {
            services.TryAddSingleton<GeoprocessingOutputArtifactSweeper>();
            services.AddSingleton<IScheduledTickHandler, GeoprocessingOutputArtifactSweeperScheduledTickHandler>();
            if (ControlPlaneTriggerModeResolver.ShouldHostInProcessTimers(configuration))
            {
                services.AddHostedService(sp => sp.GetRequiredService<GeoprocessingOutputArtifactSweeper>());
            }
        }

        // Shared geoprocessing job service — consumed by gRPC and REST adapters
        services.TryAddSingleton<IGeoprocessingJobService, GeoprocessingJobService>();
        services.TryAddSingleton<IGeoprocessingJobTerminalService, GeoprocessingJobTerminalService>();
        services.TryAddSingleton<IGeoprocessingFeatureStreamReader, GeoprocessingFeatureStreamReader>();

        // Workflow orchestration substrate — exposes geoprocessing as the
        // canonical job executor consumed by the orchestration engine.
        services.TryAddSingleton<IWorkflowJobExecutor, GeoprocessingWorkflowJobExecutor>();

        // Executor guardrails: per-job artifact size ceiling and
        // result retention TTL. Bound from configuration with safe defaults so
        // the production executor can run without explicit operator setup.
        services
            .AddOptions<GeoprocessingExecutorOptions>()
            .Bind(configuration.GetSection(GeoprocessingExecutorOptions.SectionName))
            .Validate(GeoprocessingDurationLimits.HasValidResultRetention, GeoprocessingDurationLimits.ResultRetentionMessage)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<GeoprocessingExecutorOptions>, GeoprocessingExecutorOptionsValidator>();

        // Built-in production executors (GP Devkit authoring contract). Each
        // per-process executor implements IProcessExecutor
        // and self-declares the process id(s) it handles, so they are registered
        // through a single auto-registration scan rather than ~31 hand-maintained
        // lines, and GeoprocessingDispatchJobExecutor — the single IJobExecutor
        // registered for ExecutionJobKind.Geoprocessing — builds its routing table
        // by enumerating IProcessExecutor and keying by ProcessIds.
        //
        // The executor families composed behind the dispatcher:
        //  - geometry.* deterministic single-feature / aggregate vector ops
        //    (buffer/clip/intersect/project/area/union/centroid/length/
        //     convex-hull/dissolve/simplify/snap), plus the catalog-honesty
        //    reconciliation of geometry.make-valid + geometry.difference;
        //  - analytics.*-managed NTS counterparts to the PostGIS-protocol analytics
        //    paths: spatial-join, cluster, buffer-aggregate and density;
        //  - transform.* / source.* / sink.* GeoETL executors (add-a-capability
        //    contract), including the relational attribute-join / aggregate /
        //    pivot / unpivot transforms and transform.computed-field op=expression;
        //  - import.dataset durable import orchestration.
        AddProcessExecutors(services);

        // Imagery/ML inference delegation: imagery.classify submits the
        // source raster + a model reference to a configured cloud endpoint and
        // lands the result as a GP artifact. DELIBERATELY DORMANT when
        // unconfigured — no startup validation, no eager probe; an unconfigured
        // deployment fails the job at execution with a clear message. Provider
        // adapters sit behind HttpImageryInferenceClient; the generic 'http' REST
        // adapter, which speaks Honua's own JSON inference contract (implemented
        // by a model server directly or by a thin gateway in front of one), is the
        // supported backend in this build.
        services.AddAiExecutionAdmission(configuration);

        var inferenceSection = configuration.GetSection(Inference.ImageryInferenceOptions.SectionName);
        services
            .AddOptions<Inference.ImageryInferenceOptions>()
            .Bind(inferenceSection);
        var pinInferenceOutboundDns = inferenceSection.GetValue("PinOutboundDns", defaultValue: false);
        // Timeout.InfiniteTimeSpan is deliberate: HttpClient's 100s default would
        // cancel long-running inference well before the configured TimeoutSeconds
        // (default 300, up to 3600) and the adapter would then misreport that the
        // configured duration elapsed. The adapter's linked per-request
        // CancellationTokenSource is the single authoritative deadline.
        services
            .AddHttpClient(Inference.HttpImageryInferenceClient.HttpClientName)
            .ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan)
            // AllowAutoRedirect = false and UseProxy = false are SECURITY controls: a
            // 307/308 or inherited environment proxy could redirect the API key and source
            // raster away from the configured endpoint. Optional PinOutboundDns adds
            // connect-time public IP pinning via PinnedDnsConnector.
            .ConfigurePrimaryHttpMessageHandler(() => pinInferenceOutboundDns
                ? new PinnedDnsConnector(
                        static (host, cancellationToken) => Dns.GetHostAddressesAsync(host, cancellationToken),
                        InferencePinnedFailures)
                    .CreateHandler(maxConnectionsPerServer: int.MaxValue)
                : PinnedDnsConnector.CreateDirectHandler());
        services.TryAddSingleton<Inference.HttpImageryInferenceClient>();
        Register<ImageryInferenceJobExecutor>(services);

        // First-class remote DAG source connectors (source.honua-layer,
        // source.esri-featureserver, source.ogc-features, source.wfs, source.postgis).
        // One RemoteSourceExecutor is registered per source process id; each resolves
        // its matching IDagFeatureSource (which reuses the existing import readers'
        // pagination/streaming) at execution time through an IServiceScopeFactory
        // scope, mirroring the ImportDatasetJobExecutor / ExternalPostgisSinkExecutor
        // provider-resolution pattern. The dispatcher routes by HandledProcessId.
        // Note: no manual "capturedProcessId" copy is needed here — each foreach
        // iteration variable has its own scope since C# 5, so the lambda below already
        // closes over a distinct sourceProcessId per registration.
        foreach (var sourceProcessId in RemoteSourceProcessIds)
        {
            // Surface each per-source executor into the IProcessExecutor enumerable the
            // dispatcher's route-table scan consumes, so remote sources route through the
            // same single auto-registration path as every other per-process executor.
            services.AddSingleton<IProcessExecutor>(sp => RemoteSourceExecutor.ForProcess(
                sourceProcessId,
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<IOptionsMonitor<GeoprocessingExecutorOptions>>(),
                sp.GetRequiredService<ILogger<RemoteSourceExecutor>>()));
        }

        RegisterDispatchJobExecutor(services);

        // Headless single-process runner (GP Devkit): invokes one managed
        // IProcessExecutor directly with no queue/job-store, reusing the same
        // executor instances registered above. Consumed by the dev `honua gp` CLI.
        services.TryAddSingleton(sp =>
            new GeoprocessingLocalRunner(sp.GetServices<IProcessExecutor>()));

        // Custom-code geoprocessing (Phase 1). Bind the policy/config and register
        // the thin custom-code dispatch executor. The executor is fenced to the
        // "custom-code" runtime profile so neither the lean dispatcher above nor the
        // native GDAL worker can claim a custom-code job — and, if a custom-code job
        // is ever claimed in-process (a deployment that forgot to configure the
        // custom-code Batch workload), it fails closed rather than running untrusted
        // user code in the server process. The scoped-job token issuer that the
        // submit path and terminal callback consume is registered by
        // AddPortalTokenAuthentication in the Honua.Server composition root.
        services
            .AddOptions<CustomCodeOptions>()
            .Bind(configuration.GetSection(CustomCodeOptions.SectionName))
            .Validate(GeoprocessingDurationLimits.HasValidJobTimeout, GeoprocessingDurationLimits.JobTimeoutMessage)
            .Validate(GeoprocessingDurationLimits.HasValidTokenGrace, GeoprocessingDurationLimits.TokenGraceMessage)
            .ValidateOnStart();

        // Commit-signature verification seam for the signed-only repo-trust posture
        // (Phase 3 supply-chain hardening). The default is the fail-closed verifier:
        // a deployment that selects signed-only without registering a provider-backed
        // verifier rejects every submission rather than admitting unsigned code. A
        // real verifier (e.g. a GitHub commit-verification adapter) replaces this by
        // registering ICustomCodeCommitSignatureVerifier before this call.
        services.TryAddSingleton<ICustomCodeCommitSignatureVerifier>(
            UnverifiableCommitSignatureVerifier.Instance);

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IJobExecutor, CustomCodeDispatchJobExecutor>());

        // Job orchestration substrate (queue, log store) is wired
        // by the Honua.Server composition root via AddJobOrchestration, which
        // also registers the Share-export terminal callback that depends on
        // Honua.Server.Features.Admin.Share (out of reach for this assembly).

        return services;
    }

    private static void AddProcessExecutors(IServiceCollection services)
    {
        services.TryAddSingleton<CrsMeasurementFrame>();
        Register<GeometryBufferJobExecutor>(services);
        Register<GeometryClipJobExecutor>(services);
        Register<GeometryIntersectJobExecutor>(services);
        Register<GeometryProjectJobExecutor>(services);
        Register<GeometryAreaJobExecutor>(services);
        Register<RoutingJobExecutor>(services);
        Register<GeometryUnionJobExecutor>(services);
        Register<GeometryCentroidJobExecutor>(services);
        Register<GeometryLengthJobExecutor>(services);
        Register<GeometryConvexHullJobExecutor>(services);
        Register<GeometryDissolveJobExecutor>(services);
        Register<GeometrySimplifyJobExecutor>(services);
        Register<GeometrySnapJobExecutor>(services);
        Register<GeometryMakeValidJobExecutor>(services);
        Register<GeometryDifferenceJobExecutor>(services);
        Register<GeometryFormatConvertJobExecutor>(services);
        Register<ManagedSpatialJoinExecutor>(services);
        Register<ManagedClusterExecutor>(services);
        Register<ManagedBufferAggregateExecutor>(services);
        Register<ManagedDensityExecutor>(services);
        // Spatial-statistics tool pack: Hot Spot Analysis (Getis-Ord Gi*).
        Register<ManagedHotSpotExecutor>(services);
        // Layer-aware, layer-SOURCED managed ops: the job-executable
        // counterparts of the layer-scoped PostGIS analytics/generalization/conversion
        // ops. Each streams a Honua catalog layer through source.honua-layer and runs a
        // managed NetTopologySuite op in one dispatched job, so the per-operation OGC
        // API - Processes projections that advertise a layerId input reach a
        // terminal SUCCEEDED state instead of being refused at dispatch.
        Register<LayerBufferAggregateExecutor>(services);
        Register<LayerFeatureProjectExecutor>(services);
        Register<CopyFeaturesExecutor>(services);
        Register<LayerDissolveExecutor>(services);
        Register<LayerSimplifyExecutor>(services);
        // Two-layer analytics.spatial-join: resolves BOTH the target layerId and
        // the joinLayerId through source.honua-layer and enriches each target feature
        // with matched join attributes/aggregates in one dispatched job.
        Register<LayerSpatialJoinExecutor>(services);
        // Async batch enrichment: the job-executable counterpart of
        // POST /api/enrich — resolves a managed enrichment dataset by id and joins
        // a layer-backed or staged inline target set against the dataset's layer
        // through the shared spatial-join computation.
        Register<EnrichmentJobExecutor>(services);
        // Layer-aware overlay tool pack.
        Register<OverlayClipExecutor>(services);
        Register<OverlayIntersectExecutor>(services);
        Register<OverlayUnionExecutor>(services);
        Register<OverlayEraseExecutor>(services);
        Register<OverlayMergeExecutor>(services);
        Register<OverlaySplitExecutor>(services);
        Register<DataManagementAppendExecutor>(services);
        // Proximity tool pack.
        Register<ProximityNearExecutor>(services);
        Register<ProximityNearTableExecutor>(services);
        // Statistics/summarization tool pack.
        Register<StatisticsSummarizeExecutor>(services);
        Register<StatisticsFrequencyExecutor>(services);
        Register<StatisticsCalculateExecutor>(services);
        Register<AttributeRenameTransformExecutor>(services);
        Register<AttributeCastTransformExecutor>(services);
        Register<ComputedFieldTransformExecutor>(services);
        Register<AttributeFilterTransformExecutor>(services);
        // Relational transforms (feat/etl-expression-and-joins): attribute-join /
        // aggregate / pivot / unpivot close the join/group-by/pivot gap in the DAG
        // transform set; transform.computed-field op=expression is backed by the AOT
        // expression engine inside ComputedFieldTransformExecutor (already registered).
        Register<AttributeJoinTransformExecutor>(services);
        Register<AggregateTransformExecutor>(services);
        Register<PivotTransformExecutor>(services);
        Register<UnpivotTransformExecutor>(services);
        Register<SpatialFilterTransformExecutor>(services);
        Register<ClipTransformExecutor>(services);
        Register<DedupTransformExecutor>(services);
        Register<ReprojectTransformExecutor>(services);
        Register<GeoJsonSourceExecutor>(services);
        Register<CsvSourceExecutor>(services);
        Register<GeoJsonFileSinkExecutor>(services);
        Register<QuarantineSinkExecutor>(services);
        Register<ExternalPostgisSinkExecutor>(services);
        // sink.honua-layer loads into a named catalog layer through the optional
        // IHonuaLayerSink capability. The executor is always registered so the catalog
        // advertises the node and can fail it closed with a clear message; the capability
        // it depends on is registered only when the catalog database is present.
        Register<HonuaLayerSinkExecutor>(services);
        Register<ImportDatasetJobExecutor>(services);
    }

    private static void RegisterDispatchJobExecutor(IServiceCollection services)
    {
        services.TryAddSingleton(sp => new GeoprocessingDispatchDependencies
        {
            UsageTelemetry = sp.GetService<IProcessUsageTelemetry>(),
            ServiceScopeFactory = sp.GetService<IServiceScopeFactory>(),
            OutputStore = sp.GetService<IGeoprocessingOutputObjectStore>(),
            JobStore = sp.GetService<IExecutionJobStore>(),
            StagingOptions = sp.GetService<IOptionsMonitor<GeoprocessingOutputStagingOptions>>(),
            ExecutorOptions = sp.GetService<IOptionsMonitor<GeoprocessingExecutorOptions>>(),
            ScratchQuota = sp.GetService<WorkerScratchDiskQuota>(),
        });
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IJobExecutor, GeoprocessingDispatchJobExecutor>());
    }

    private static OpenAgentPlans? CreateOpenAgentPlans(IServiceProvider provider)
        => provider.GetService<IOperationProposalStore>() is { } proposals
            && provider.GetService<IOperationInstanceStore>() is { } instances
                ? new OpenAgentPlans(proposals, instances, provider.GetRequiredService<TimeProvider>())
                : null;

    // [DynamicallyAccessedMembers] is REQUIRED for Native AOT: TryAddSingleton<T>()
    // annotates its type parameter with PublicConstructors so the trimmer roots the
    // constructor the DI container later reflects over. Without propagating that
    // annotation through this generic helper, ILC trims every executor's constructor
    // (the call sites pass concrete types, but the requirement does not flow), and the
    // AOT image then crash-loops at startup under ValidateOnBuild with ~490 "a suitable
    // constructor for type '...Executor' could not be located" errors — even though the
    // JIT image, which binds constructors at runtime, starts fine.
    private static void Register<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TExecutor>(
        IServiceCollection services)
        where TExecutor : class, IProcessExecutor
    {
        services.TryAddSingleton<TExecutor>();

        // Surface the same singleton into the IProcessExecutor enumerable the
        // dispatcher consumes. Guard against a double-add so a repeated
        // AddGeoprocessing call cannot register a duplicate id (which would trip
        // the route-table duplicate-id guard at composition time).
        if (!services.Any(d =>
                d.ServiceType == typeof(IProcessExecutor)
                && d.ImplementationFactory is not null
                && d.ImplementationFactory.Method.ReturnType == typeof(TExecutor)))
        {
            services.AddSingleton<IProcessExecutor>(sp => sp.GetRequiredService<TExecutor>());
        }
    }
}
