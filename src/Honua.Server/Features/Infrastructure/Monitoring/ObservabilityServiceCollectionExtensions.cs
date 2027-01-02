// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using Honua.Server.Features.Infrastructure.Monitoring;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.ControlPlane;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Compression;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Jobs;
using Honua.Server.Features.ControlPlane.Remediation;
using Honua.Server.Features.Operations.Status;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Monitoring;

internal static class ObservabilityServiceCollectionExtensions
{
    public static IServiceCollection AddObservability(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        ConfigureOutputCaching(services, configuration);
        services.AddSingleton(static _ => new MetadataDocumentByteCache());
        services.AddSingleton<OutputCacheInvalidationService>();
        services.AddSingleton<IQueryResponseCacheInvalidator>(sp =>
            sp.GetRequiredService<OutputCacheInvalidationService>());
        services.AddSingleton<IEditedLayerCacheInvalidator>(sp =>
            sp.GetRequiredService<OutputCacheInvalidationService>());
        services.AddETags();
        services.TryAddSingleton<ISystemMetricsCollector, SystemMetricsCollector>();
        services.AddPerformanceMonitoring();
        services.TryAddSingleton<ConnectionPoolMetrics>();
        services.AddSingleton<ProductionMetricsCollector>();

        // Source the db-bounded-admission-pressure finding from the REAL admission gate when it is registered
        // (Postgres provider) — it has live in-flight/limit/waiter state and a windowed acquisition-timeout
        // count. Only when the gate is absent (non-Postgres providers) do we fall back to the
        // ProductionMetricsCollector-backed signal, whose pool counters otherwise have no production writer.
        services.AddSingleton<IOpsDatabasePressureSignal>(sp =>
        {
            var admissionGate = sp.GetService<Honua.Core.Features.Infrastructure.Abstractions.IRuntimeTunableAdmissionGate>();
            return admissionGate is not null
                ? new AdmissionGateDatabasePressureSignal(admissionGate)
                : new ProductionMetricsDatabasePressureSignal(sp.GetRequiredService<ProductionMetricsCollector>());
        });
        AddRecentServerEvents(services, configuration);

        // Audit-A1 / ADR-0044: RecentErrorBuffer lives in the Server-side
        // Monitoring sub-area (not yet carved into Honua.Hosting). The
        // hosting-layer error formatter records errors through this delegate
        // so the formatter does not take a compile-time reference back to
        // Server. The delegate resolves the buffer per-request via
        // HttpContext.RequestServices to preserve the original lifetime.
        StandardErrorResponseFormatter.RecentErrorBufferRecordOverride = (context, errorResponse) =>
        {
            var buffer = context.RequestServices?.GetService<RecentErrorBuffer>();
            buffer?.Record(context, errorResponse);
        };
        ConfigureResponseCompression(services);

        AddOperateObservability(services);
        services.AddOpsSelfChecks(configuration);

        // Ops-health snapshot composer + deterministic ops-findings engine (ADR-0060 WS4).
        // Both are scoped because they compose the scoped deploy-preflight probe.
        services.AddOptions<OpsFindingsOptions>()
            .Bind(configuration.GetSection(OpsFindingsOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<OpsFindingsOptions>, OpsFindingsOptionsValidator>();
        services.AddOptions<OpsAutonomyOptions>()
            .Bind(configuration.GetSection(OpsAutonomyOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<OpsAutonomyOptions>, OpsAutonomyOptionsValidator>();
        services.AddSingleton<IManagedComposeObserver>(sp => new ManagedComposeObserver(
            new(sp.GetRequiredService<IComposeExecutorClient>(), sp.GetRequiredService<IOptions<ComposeExecutorOptions>>().Value),
            sp.GetRequiredService<IOptionsMonitor<ControlPlaneOptions>>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetService<ILogger<ManagedComposeObserver>>()));
        services.AddScoped<OpsGpQueueReader>();
        services.AddScoped<IOpsHealthSnapshotService, OpsHealthSnapshotService>();
        // Singleton: the scoped engine must still report a store source's last successful collection
        // after a failed read in a later scope.
        services.AddSingleton(sp => new OpsFindingsCollectionLedger(sp.GetService<ILogger<OpsFindingsCollectionLedger>>()));
        services.TryAddSingleton<OpsNotificationCheckHealth>();
        services.AddSingleton(sp => new LayerSourceDriftSweep(sp.GetService<TimeProvider>() ?? TimeProvider.System));
        AddOpsCacheObservabilitySignal(services);
        services.AddScoped(sp => new OpsFindingsExtendedSignals
        {
            DatabasePressureSignal = sp.GetService<IOpsDatabasePressureSignal>(),
            AdmissionGate = sp.GetService<Honua.Core.Features.Infrastructure.Abstractions.IRuntimeTunableAdmissionGate>(),
            CatalogActivationWatches = sp.GetService<Honua.Core.Features.Metadata.Abstractions.ICatalogActivationWatchStore>(),
            RollupStore = sp.GetService<IOpsHealthRollupStore>(),
            ExternalEventStore = sp.GetService<IOpsExternalEventStore>(),
            LayerSourceDriftProbe = sp.GetService<Honua.Server.Features.Admin.Services.LayerValidationService>() is { } validation
                && sp.GetService<Honua.Core.Features.Metadata.Abstractions.IMetadataV2GraphProvider>() is { } graph
                ? new LayerValidationSourceDriftProbe(graph, validation, sp.GetRequiredService<LayerSourceDriftSweep>())
                {
                    SourceChangeLog = sp.GetService<Honua.Core.Features.Admin.Abstractions.ILayerSourceChangeLog>(),
                    Logger = sp.GetService<ILogger<LayerValidationSourceDriftProbe>>(),
                }
                : null,
            JobProgress = sp.GetService<Honua.Core.Features.Infrastructure.Abstractions.IUniversalProgressStore>(),
            CollectionLedger = sp.GetRequiredService<OpsFindingsCollectionLedger>(),
            NotificationCheckHealth = sp.GetService<OpsNotificationCheckHealth>(),
            TimeProvider = sp.GetService<TimeProvider>(),
            ManagedComposeObserver = sp.GetService<IManagedComposeObserver>(),
            SelfChecks = sp.GetRequiredService<OpsSelfChecks>(),
            CdnPurgeBudget = sp.GetService<Honua.Core.Features.Infrastructure.Abstractions.ICdnPurgeBudget>(),
            CacheObservability = sp.GetService<IOpsCacheObservabilitySignal>(),
        });
        // One scoped instance behind both seams: callers that only need findings keep the domain
        // abstraction, while the read/proposal surfaces resolve the evidence-carrying view.
        services.AddScoped<OpsFindingsService>();
        services.AddScoped<IOpsFindingsService>(sp => sp.GetRequiredService<OpsFindingsService>());
        services.AddScoped<IOpsFindingsEvidenceSource>(sp => sp.GetRequiredService<OpsFindingsService>());
        services.AddScoped<IOpsAutonomyEvaluator, OpsAutonomyEvaluator>();
        services.AddScoped<IMcpOpsObservabilityReader, McpOpsObservabilityReader>();
        services.AddScoped<IMcpJobDiagnosticsReader, McpJobDiagnosticsReader>();
        services.AddScoped<IMcpOperatorReadService, McpOperatorReadService>();
        services.AddScoped<IMcpPlatformOpsReader, McpPlatformOpsReader>();
        services.AddScoped<IOpsExternalEventConsumer>(sp => new OpsAlarmIncidentCollector(
            sp.GetRequiredService<IOpsIncidentObservationStore>(),
            sp.GetRequiredService<IOpsIncidentEpisodeStore>()));

        // Persisted ops-health rollup store + per-replica sampler. The store itself is registered by
        // the Postgres provider; the sampler and history service resolve it as optional so non-Postgres
        // deployments still expose the (empty) history surface and the realtime flush seam. The flush signal
        // is the in-process seam the realtime broadcast layer subscribes to.
        services.AddOptions<OpsHealthRollupOptions>()
            .Bind(configuration.GetSection(OpsHealthRollupOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<OpsHealthRollupOptions>, OpsHealthRollupOptionsValidator>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<OpsHealthFlushSignal>();
        services.AddScoped<OpsHealthHistoryService>();
        services.AddScoped<OpsStoredEventReader>();
        // The sampler reads and writes the Postgres rollup store on an interval. An event-handler
        // Lambda is frozen between invocations and releases its pool when the request ends, so the
        // loop must not resume on the next thaw and hold a connection past that release.
        if (ControlPlaneLambdaConnectionRelease.HostsDatabasePollingLoops(configuration))
        {
            services.AddHostedService<OpsHealthRollupSampler>();
#if !HONUA_EXCLUDE_AWS
            if (services.AddAwsOpsEventQueue(configuration))
            {
                services.AddHostedService<OpsEventIngestionService>();
            }
#endif
        }

        // Aggregated operate-status surface (A12): composes the ops-health snapshot + findings into
        // one server-authoritative verdict, and binds the SLO/error-budget contract.
        services.AddOperateStatus(configuration);
        services.AddOpsHeartbeat(configuration);
        services.AddAutoRemediationCandidates(configuration);
        services.AddSupportTelemetryPush(configuration);

        return services;
    }

    private static void AddRecentServerEvents(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<RecentErrorBufferOptions>(
            configuration.GetSection(RecentErrorBufferOptions.SectionName));
        services.AddSingleton<SharedRecentServerEventWriter>();
        services.AddSingleton<Honua.Core.Features.Observability.Abstractions.ISlowQueryRecorder>(
            sp => sp.GetRequiredService<SharedRecentServerEventWriter>());
        if (ControlPlaneLambdaConnectionRelease.HostsDatabasePollingLoops(configuration))
        {
            services.AddHostedService(sp => sp.GetRequiredService<SharedRecentServerEventWriter>());
        }
        services.AddSingleton(sp =>
        {
            var buffer = new RecentErrorBuffer(sp.GetRequiredService<IOptions<RecentErrorBufferOptions>>())
            {
                OnRecorded = sp.GetRequiredService<SharedRecentServerEventWriter>().EnqueueError,
            };
            return buffer;
        });
    }

    private static void AddOpsCacheObservabilitySignal(IServiceCollection services)
    {
        services.TryAddSingleton<IOpsCacheObservabilitySignal>(static sp =>
        {
            var tracker = sp.GetService<Honua.Infrastructure.SharedCaching.SharedCacheObservabilityTracker>()
                ?? new Honua.Infrastructure.SharedCaching.SharedCacheObservabilityTracker(sp.GetService<TimeProvider>());
            var lagTracker = sp.GetService<CatalogRevisionLagTracker>()
                ?? new CatalogRevisionLagTracker(sp.GetService<TimeProvider>());
            return new LiveOpsCacheObservabilitySignal(new LiveOpsCacheSignalDependencies
            {
                ObservabilityTracker = tracker,
                RevisionLagTracker = lagTracker,
                PurgeReliability = sp.GetService<Honua.Infrastructure.SharedCaching.CdnPurgeReliability>(),
            });
        });
    }

    private static void AddOperateObservability(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient(BackgroundOtlpProbe.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(static () => new HttpClientHandler { AllowAutoRedirect = false });
        services.TryAddSingleton(sp => new OtlpProbeDependencies
        {
            TracingOptions = sp.GetRequiredService<IOptions<TracingOptions>>(),
            Configuration = sp.GetRequiredService<IConfiguration>(),
            HttpClientFactory = sp.GetRequiredService<IHttpClientFactory>(),
            TimeProvider = sp.GetService<TimeProvider>(),
            Logger = sp.GetService<ILogger<BackgroundOtlpProbe>>(),
        });
        services.AddSingleton<BackgroundOtlpProbe>();
        services.AddHostedService(sp => sp.GetRequiredService<BackgroundOtlpProbe>());

        services.AddScoped<IOperateEventFeed, LocalOperateEventFeed>();
    }

    internal static void ConfigureOutputCaching(IServiceCollection services, IConfiguration configuration)
        => OutputCachingRegistration.ConfigureOutputCaching(services, configuration);

    internal static bool HasLiveOutputCacheEntitlements(IServiceProvider services)
        => OutputCachingRegistration.HasLiveOutputCacheEntitlements(services);

    internal static KeyValuePair<string, string> ResolveLicenseOutputCacheKey(HttpContext context)
        => OutputCachingRegistration.ResolveLicenseOutputCacheKey(context);

    // MIME types for geospatial data formats
    private static readonly string[] AdditionalCompressionMimeTypes =
    [
        "application/geo+json",                 // GeoJSON format
        "application/vnd.mapbox-vector-tile",   // MVT vector tiles
        "application/x-protobuf",               // Protocol Buffers (PBF / Geobuf)
        "application/gml+xml",                  // Geography Markup Language (GML)
        "application/flatgeobuf",               // FlatGeobuf binary vector format
        "application/vnd.apache.arrow.stream"   // GeoArrow IPC stream
    ];

    // Configure response compression for GeoJSON, vector tiles, and vector data formats
    internal static void ConfigureResponseCompression(IServiceCollection services)
    {
        services.AddResponseCompression(options =>
        {
            // Enable compression for HTTPS requests
            options.EnableForHttps = true;

            // PERFORMANCE FIX: Use adaptive compression providers for content-size based optimization
            // Equal q-values pick the first provider: Brotli stays preferred, zstd before gzip.
            options.Providers.Add<AdaptiveBrotliCompressionProvider>();
            options.Providers.Add<AdaptiveZstdCompressionProvider>();
            options.Providers.Add<AdaptiveGzipCompressionProvider>();

            // Add MIME types for geospatial data formats
            options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(AdditionalCompressionMimeTypes);
        });

        // PERFORMANCE FIX: Configure adaptive compression that adjusts level based on content size
        services.Configure<AdaptiveCompressionOptions>(options =>
        {
            // Small content (< 4KB): Use fastest compression for low latency
            options.SmallContentLevel = CompressionLevel.Fastest;
            // Medium and large API payloads are frequently CPU-bound in practice; favor
            // low-latency compression over maximal byte reduction on the hot path.
            options.MediumContentLevel = CompressionLevel.Fastest;
            options.LargeContentLevel = CompressionLevel.Fastest;
        });

        // Register adaptive compression providers
        services.TryAddTransient<AdaptiveBrotliCompressionProvider>();
        services.TryAddTransient<AdaptiveZstdCompressionProvider>();
        services.TryAddTransient<AdaptiveGzipCompressionProvider>();
    }
}
