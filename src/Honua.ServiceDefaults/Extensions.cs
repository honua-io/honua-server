// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.Attachments.Services;
using Honua.Core.Features.Federation.Services;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Raster.Admission;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Extensions.AWS.Trace;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Honua.ServiceDefaults;

public static partial class Extensions
{
    // Performance monitoring constants
    private const double DefaultSlowRequestThresholdMs = 1000.0;
    private const int DefaultMemorySamplingIntervalMs = 100;
    private const int DefaultHttpErrorStatusCode = 400;
    private const string SpanEventCountLimitKey = "OTEL_SPAN_EVENT_COUNT_LIMIT";
    private static readonly string[] _meterNames =
    [
        HonuaTelemetry.ServiceName,
        "Honua.Wfs20.Transactions",
        "Honua.Database.ConnectionPool",
        "Honua.Production.Metrics",
        FederationMetrics.MeterName,
        LambdaTelemetry.MeterName,
        "Honua.SensorThings",
        // The attachment orphan counter exists so an operator can alert on a
        // storage object that outlived its metadata row; without this entry neither the
        // Prometheus nor the OTLP exporter would ever collect it.
        LoggingAttachmentOrphanLedger.MeterName,
        // Raster admission counters gate ImageServer, WMS/WMTS/WCS, and COG traffic;
        // export them so operators observe admissions, rejections, and promotions.
        InMemoryRasterAdmissionPolicy.MeterName,
        // GDAL worker raster execution metrics (placement, phase duration, rejections).
        "Honua.Worker.Gdal.RasterExecution"
    ];
    private static readonly string[] _activitySourceNames =
    [
        HonuaTelemetry.ServiceName,
        "Honua.Server.Export",
        "Honua.Wfs20.Transactions",
        "Honua.Core.Metadata",
        "Honua.MySql.FeatureDataAccess",
        "Honua.PackageReview",
        "Honua.Routing",
        "Honua.Geocoding",
        "Honua.GeoServer.Import",
        "Honua.Spec.Parse",
        "Honua.Spec.Validation",
        "Honua.Server.Reporting",
        "Honua.SqlServer.FeatureStore",
        "Honua.Snowflake.FeatureStore",
        "Honua.Redshift.FeatureStore",
        "Honua.Oracle.FeatureStore",
        // Hot-path ActivitySources (import jobs, federation, edit, feature store).
        "Honua.Import.Jobs",
        "Honua.Federation",
        "Honua.Core.Edit",
        "Honua.Core.FeatureStore",
        "Honua.GeoServicesRest",
        // Replica conflict resolution and the Zarr slice readers declare their own sources;
        // unless they are subscribed here their spans are dropped.
        "Honua.Server.ReplicaConflicts",
        "Honua.Core.Raster.Zarr",
        // GDAL worker raster execution spans (placement, worker version, outcome, reason code).
        "Honua.Worker.Gdal.RasterExecution"
    ];

    public static IHostApplicationBuilder AddTelemetryDefaults(this IHostApplicationBuilder builder)
    {
        builder.AddAdaptiveSampling();
        builder.ConfigureOpenTelemetry();
        return builder;
    }

    public static IHostApplicationBuilder ConfigureOpenTelemetry(this IHostApplicationBuilder builder)
    {
        // Bind tracing options from configuration
        var tracingOptions = new TracingOptions();
        builder.Configuration.GetSection(TracingOptions.SectionName).Bind(tracingOptions);
        builder.Services.Configure<TracingOptions>(builder.Configuration.GetSection(TracingOptions.SectionName));
        HonuaTelemetry.ConfigureExceptionRecording(
            tracingOptions.ExportExceptionDetails,
            tracingOptions.ExportExceptionDetails && tracingOptions.RecordExceptionStackTraces,
            tracingOptions.MaxExceptionDetailLength);
        HonuaTelemetry.ConfigureServingLatency(
            TimeSpan.FromSeconds(tracingOptions.ServingLatencyWindowSeconds),
            tracingOptions.ServingLatencySamplesPerProtocol);

        // Bind Prometheus scraping options
        builder.Services.Configure<PrometheusOptions>(builder.Configuration.GetSection(PrometheusOptions.SectionName));

        var otlpEndpoint = ResolveOtlpEndpoint(builder.Configuration, tracingOptions);
        var otlpHeaders = ResolveOtlpHeaders(builder.Configuration, tracingOptions);
        var useOtlp = !string.IsNullOrWhiteSpace(otlpEndpoint);
        ApplyExporterSpanEventLimit(builder.Configuration, tracingOptions);
        var useXRay = ResolveXRayEnabled(builder.Configuration, tracingOptions);

        // Record the Lambda cold start once during process initialization so the
        // counter/init-duration histogram are emitted through the shared meter.
        // No-op off Lambda.
        LambdaTelemetry.RecordColdStart();

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
            logging.AddProcessor(new LogRecordExceptionRedactingProcessor());

            if (useOtlp)
            {
                logging.AddOtlpExporter(options => ConfigureOtlpLogExporter(options, otlpEndpoint, otlpHeaders));
            }
        });

        // Ensure IMeterFactory is available in DI so metrics classes can create their
        // instruments on a factory-owned "Honua" meter instead of a process-global static
        // Meter. Idempotent (TryAdd-based); the hosting builder usually registers it
        // already, but AddMetrics guarantees it for every host and test factory.
        builder.Services.AddMetrics();

        var otelBuilder = builder.Services.AddOpenTelemetry();

        otelBuilder.WithMetrics(metrics =>
        {
            metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddProcessInstrumentation()
                .AddMeter(_meterNames)
                .AddPrometheusExporter();

            if (useOtlp)
            {
                metrics.AddOtlpExporter(options => ConfigureOtlpExporter(options, otlpEndpoint, otlpHeaders));
            }
        });

        if (tracingOptions.Enabled)
        {
            otelBuilder.WithTracing(tracing =>
            {
                // Configure sampling using DI at provider build time to avoid early ServiceProvider creation.
                tracing.SetSampler(serviceProvider => CreateSampler(serviceProvider, tracingOptions));

                // AWS X-Ray-compatible trace IDs + propagation. Gated so non-AWS
                // runs are unaffected. Spans still export through the existing
                // OTLP exporter (pointed at an ADOT/X-Ray collector); this only
                // changes ID generation and context propagation so HTTP -> DB ->
                // render spans nest into the Lambda/API Gateway X-Ray trace.
                if (useXRay)
                {
                    tracing.AddXRayTraceId();
                    // Qualified: the Honua.Sdk.* packages put a Honua.Sdk namespace in scope.
                    OpenTelemetry.Sdk.SetDefaultTextMapPropagator(new AWSXRayPropagator());
                }

                var resourceBuilder = ResourceBuilder.CreateDefault()
                    .AddService(
                        serviceName: HonuaTelemetry.ServiceName,
                        serviceVersion: HonuaTelemetry.ServiceVersion,
                        serviceInstanceId: Environment.MachineName);

                if (useXRay)
                {
                    // Surface FaaS/cloud resource attributes so the X-Ray service
                    // map is correctly attributed to the Lambda function.
                    resourceBuilder.AddAttributes(BuildAwsResourceAttributes());
                }

                tracing
                    .AddSource(_activitySourceNames)
                    .SetResourceBuilder(resourceBuilder)
                    .AddAspNetCoreInstrumentation(options =>
                    {
                        options.EnrichWithHttpResponse = (activity, response) =>
                        {
                            if (response.StatusCode >= DefaultHttpErrorStatusCode)
                            {
                                activity.SetTag(HonuaTelemetry.Tags.Error, true);
                            }
                        };

                        // Filter out health check endpoints based on options
                        options.Filter = context =>
                        {
                            if (tracingOptions.TraceHealthEndpoints)
                            {
                                return true;
                            }

                            var path = context.Request.Path.Value ?? string.Empty;
                            return !path.StartsWith("/healthz", StringComparison.OrdinalIgnoreCase) &&
                                   !path.StartsWith("/alive", StringComparison.OrdinalIgnoreCase);
                        };

                        // Record exceptions explicitly through HonuaTelemetry so exported details
                        // consistently follow Honua tracing sanitization settings.
                        options.RecordException = false;
                    })
                    .AddHttpClientInstrumentation()
                    .AddNpgsql();

                if (ShouldAddSpanSanitizer(tracingOptions))
                {
                    tracing.AddProcessor(new SpanSanitizingProcessor(tracingOptions));
                }

                if (useOtlp)
                {
                    tracing.AddOtlpExporter(options => ConfigureOtlpExporter(options, otlpEndpoint, otlpHeaders));
                }
            });
        }

        return builder;
    }

    public static WebApplication MapPrometheusEndpoint(this WebApplication app)
        => MapPrometheusEndpoint(app, configureEndpoint: null);

    public static WebApplication MapPrometheusEndpoint(
        this WebApplication app,
        Action<IEndpointConventionBuilder>? configureEndpoint)
    {
        var options = new PrometheusOptions();
        app.Configuration.GetSection(PrometheusOptions.SectionName).Bind(options);

        if (app.Services.GetService<MeterProvider>() is null)
        {
            var logger = app.Services.GetService<ILoggerFactory>()?.CreateLogger("Honua.ServiceDefaults");
            if (logger is not null)
            {
                LogPrometheusEndpointSkipped(logger, NormalizePrometheusPath(options.Path));
            }
            return app;
        }

        var endpoint = app.MapPrometheusScrapingEndpoint(NormalizePrometheusPath(options.Path))
            .RequireAuthorization("Admin");
        configureEndpoint?.Invoke(endpoint);
        return app;
    }

    internal static Sampler CreateSampler(IServiceProvider serviceProvider, TracingOptions tracingOptions)
    {
        var adaptiveSamplingOptions = serviceProvider.GetService<IOptions<AdaptiveSamplingOptions>>()?.Value;

        if (adaptiveSamplingOptions?.Enabled == true)
        {
            var adaptiveSampler = serviceProvider.GetRequiredService<AdaptiveSampler>();
            return new ParentBasedSampler(new AdaptiveOpenTelemetrySampler(adaptiveSampler, tracingOptions));
        }

        return CreateRatioSampler(tracingOptions);
    }

    private static Sampler CreateRatioSampler(TracingOptions tracingOptions)
    {
        // Clamp ratio to the valid [0,1] range and short-circuit the edges.
        // TraceIdRatioBasedSampler accepts any double but documenting a negative
        // or >1 value as either "off" or "on" is clearer than relying on library
        // behavior for out-of-range input.
        var ratio = Math.Clamp(tracingOptions.SamplingRatio, 0.0, 1.0);
        if (ratio <= 0.0)
        {
            return new AlwaysOffSampler();
        }

        if (ratio < 1.0)
        {
            return new ParentBasedSampler(new TraceIdRatioBasedSampler(ratio));
        }

        return new AlwaysOnSampler();
    }

    private static string? ResolveOtlpEndpoint(IConfiguration configuration, TracingOptions tracingOptions)
    {
        if (!string.IsNullOrWhiteSpace(tracingOptions.OtlpEndpoint))
        {
            return tracingOptions.OtlpEndpoint;
        }

        return configuration[OtlpEndpointKey];
    }

    private static string? ResolveOtlpHeaders(IConfiguration configuration, TracingOptions tracingOptions)
    {
        if (!string.IsNullOrWhiteSpace(tracingOptions.OtlpHeaders))
        {
            return tracingOptions.OtlpHeaders;
        }

        return configuration[OtlpHeadersKey];
    }

    private static bool ResolveXRayEnabled(IConfiguration configuration, TracingOptions tracingOptions)
    {
        if (tracingOptions.XRay.Enabled)
        {
            return true;
        }

        // Explicit opt-out via configuration wins over environment inference.
        var configured = configuration["Tracing:XRay:Enabled"];
        if (bool.TryParse(configured, out var configuredEnabled))
        {
            return configuredEnabled;
        }

        var envFlag = configuration["AWS_XRAY_TRACING_ENABLED"];
        if (bool.TryParse(envFlag, out var envEnabled))
        {
            return envEnabled;
        }

        // The Lambda/ECS runtime injects AWS_XRAY_DAEMON_ADDRESS only when
        // active tracing is turned on, so treat its presence on Lambda as opt-in.
        return LambdaTelemetry.IsRunningOnLambda
            && !string.IsNullOrEmpty(configuration["AWS_XRAY_DAEMON_ADDRESS"]);
    }

    private static KeyValuePair<string, object>[] BuildAwsResourceAttributes()
    {
        var attributes = new List<KeyValuePair<string, object>>
        {
            new("cloud.provider", "aws"),
        };

        if (LambdaTelemetry.FunctionName is { Length: > 0 } functionName)
        {
            attributes.Add(new KeyValuePair<string, object>("cloud.platform", "aws_lambda"));
            attributes.Add(new KeyValuePair<string, object>("faas.name", functionName));

            if (LambdaTelemetry.FunctionVersion is { Length: > 0 } functionVersion)
            {
                attributes.Add(new KeyValuePair<string, object>("faas.version", functionVersion));
            }

            if (LambdaTelemetry.MemoryLimitMib > 0)
            {
                attributes.Add(new KeyValuePair<string, object>(
                    "faas.max_memory",
                    LambdaTelemetry.MemoryLimitMib * 1024L * 1024L));
            }
        }

        var region = Environment.GetEnvironmentVariable("AWS_REGION");
        if (!string.IsNullOrEmpty(region))
        {
            attributes.Add(new KeyValuePair<string, object>("cloud.region", region));
        }

        return [.. attributes];
    }

    private static void ConfigureOtlpExporter(OtlpExporterOptions options, string? endpoint, string? headers)
    {
        if (!string.IsNullOrWhiteSpace(endpoint) &&
            Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
        {
            options.Endpoint = uri;
        }

        if (!string.IsNullOrWhiteSpace(headers))
        {
            options.Headers = headers;
        }
    }

    // Serilog (writeToProviders) builds this exporter while ILoggerFactory itself is being built.
    // Resolving IHttpClientFactory there for http/protobuf needs ILoggerFactory again and the host
    // fails with a circular dependency. The SDK uses IHttpClientFactory only while its own default
    // factory is installed, so wrap that factory: it keeps the timeout and OTLP certificate settings.
    private static void ConfigureOtlpLogExporter(OtlpExporterOptions options, string? endpoint, string? headers)
    {
        ConfigureOtlpExporter(options, endpoint, headers);
        var sdkFactory = options.HttpClientFactory;
        options.HttpClientFactory = () => sdkFactory();
    }

    private static void ApplyExporterSpanEventLimit(IConfigurationManager configuration, TracingOptions tracingOptions)
    {
        if (tracingOptions.MaxEventsPerSpan <= 0 ||
            !string.IsNullOrWhiteSpace(configuration[SpanEventCountLimitKey]))
        {
            return;
        }

        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [SpanEventCountLimitKey] = tracingOptions.MaxEventsPerSpan.ToString(CultureInfo.InvariantCulture),
        });
    }

    private static bool ShouldAddSpanSanitizer(TracingOptions tracingOptions)
    {
        return true;
    }

    private static string NormalizePrometheusPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "/metrics";
        }

        var normalized = path.Trim();
        if (!normalized.StartsWith('/'))
        {
            normalized = "/" + normalized;
        }

        return normalized;
    }

    [LoggerMessage(
        EventId = 4101,
        Level = LogLevel.Warning,
        Message = "Prometheus endpoint '{Path}' was not mapped because no MeterProvider is registered.")]
    private static partial void LogPrometheusEndpointSkipped(ILogger logger, string path);

    internal sealed class LogRecordExceptionRedactingProcessor : BaseProcessor<LogRecord>
    {
        public override void OnEnd(LogRecord data)
        {
            if (data.Exception is not null)
            {
                data.Exception = DiagnosticTextRedactor.RedactException(data.Exception);
            }
        }
    }

    internal sealed class SpanSanitizingProcessor : BaseProcessor<Activity>
    {
        private static readonly string[] _dbStatementTags =
        [
            "db.statement",
            "db.query.text",
            "db.statement.text"
        ];

        private readonly bool _includeDbStatementText;
        private readonly bool _exportExceptionDetails;
        private readonly bool _includeExceptionStackTraces;
        private readonly int _maxAttributes;
        private readonly int _maxEvents;
        private readonly int _maxExceptionDetailLength;

        public SpanSanitizingProcessor(TracingOptions tracingOptions)
        {
            _includeDbStatementText = tracingOptions.IncludeDbStatementText;
            _exportExceptionDetails = tracingOptions.ExportExceptionDetails;
            _includeExceptionStackTraces = tracingOptions.ExportExceptionDetails && tracingOptions.RecordExceptionStackTraces;
            _maxAttributes = tracingOptions.MaxAttributesPerSpan;
            _maxEvents = tracingOptions.MaxEventsPerSpan;
            _maxExceptionDetailLength = tracingOptions.MaxExceptionDetailLength > 0
                ? tracingOptions.MaxExceptionDetailLength
                : 256;
        }

        public override void OnEnd(Activity activity)
        {
            RedactCredentialPaths(activity);

            if (!_includeDbStatementText)
            {
                foreach (var tag in _dbStatementTags)
                {
                    activity.SetTag(tag, null);
                }
            }

            SanitizeExceptionTags(activity);

            if (_maxAttributes > 0)
            {
                TrimTags(activity, _maxAttributes);
            }

            // Events cannot be removed here; the OTLP exporter enforces the ceiling (see
            // ApplyExporterSpanEventLimit). This tag records how many it will drop.
            if (_maxEvents > 0)
            {
                var eventCount = 0;
                foreach (var _ in activity.EnumerateEvents())
                {
                    eventCount++;
                }

                if (eventCount > _maxEvents)
                {
                    activity.SetTag("otel.events.truncated", eventCount - _maxEvents);
                }
            }
        }

        private static void RedactCredentialPaths(Activity activity)
        {
            RedactTag(activity, "url.path");
            RedactQueryTag(activity, "url.query");
            RedactTag(activity, "http.target");
            RedactTag(activity, "url.full");
            RedactTag(activity, "http.url");

            var displayName = activity.DisplayName;
            var redacted = HonuaTelemetry.RedactUrlCredentials(displayName);
            if (!string.Equals(displayName, redacted, StringComparison.Ordinal))
            {
                activity.DisplayName = redacted;
            }
        }

        private static void RedactQueryTag(Activity activity, string key)
        {
            if (activity.GetTagItem(key) is not string current || current.Length == 0)
            {
                return;
            }

            var hasLeadingQuestion = current[0] == '?';
            var normalized = hasLeadingQuestion ? current : "?" + current;
            var redacted = HonuaTelemetry.RedactUrlCredentials(normalized);
            if (!hasLeadingQuestion && redacted.StartsWith('?'))
            {
                redacted = redacted[1..];
            }

            if (!string.Equals(current, redacted, StringComparison.Ordinal))
            {
                activity.SetTag(key, redacted);
            }
        }

        private static void RedactTag(Activity activity, string key)
        {
            if (activity.GetTagItem(key) is not string current)
            {
                return;
            }

            var redacted = HonuaTelemetry.RedactUrlCredentials(current);
            if (!string.Equals(current, redacted, StringComparison.Ordinal))
            {
                activity.SetTag(key, redacted);
            }
        }

        private void SanitizeExceptionTags(Activity activity)
        {
            if (!_exportExceptionDetails)
            {
                activity.SetTag(HonuaTelemetry.Tags.ErrorMessage, null);
                activity.SetTag("exception.message", null);
                activity.SetTag("exception.stacktrace", null);

                if (activity.Status == ActivityStatusCode.Error)
                {
                    activity.SetStatus(ActivityStatusCode.Error);
                }

                return;
            }

            SanitizeExceptionTag(activity, HonuaTelemetry.Tags.ErrorMessage, _maxExceptionDetailLength);
            SanitizeExceptionTag(activity, "exception.message", _maxExceptionDetailLength);

            if (_includeExceptionStackTraces)
            {
                SanitizeExceptionTag(activity, "exception.stacktrace", Math.Max(_maxExceptionDetailLength, HonuaTelemetry.MinStackTraceDetailLength));
            }
            else
            {
                activity.SetTag("exception.stacktrace", null);
            }
        }

        private static void SanitizeExceptionTag(Activity activity, string tagName, int maxLength)
        {
            var value = activity.GetTagItem(tagName) as string;
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var sanitized = HonuaTelemetry.SanitizeTelemetryText(value, maxLength);
            activity.SetTag(tagName, sanitized);

            if (tagName == HonuaTelemetry.Tags.ErrorMessage && activity.Status == ActivityStatusCode.Error)
            {
                activity.SetStatus(ActivityStatusCode.Error, sanitized);
            }
        }

        private static void TrimTags(Activity activity, int maxAttributes)
        {
            var count = 0;
            List<string>? excessKeys = null;
            foreach (var tag in activity.EnumerateTagObjects())
            {
                if (++count > maxAttributes)
                {
                    (excessKeys ??= []).Add(tag.Key);
                }
            }

            if (excessKeys is null)
            {
                return;
            }

            for (var i = 0; i < excessKeys.Count; i++)
            {
                activity.SetTag(excessKeys[i], null);
            }
        }
    }

    public static IHostApplicationBuilder AddPerformanceMonitoring(this IHostApplicationBuilder builder)
    {
        // Add performance monitoring services
        builder.Services.AddDefaultPerformanceMonitor();

        // Configure performance monitoring options
        builder.Services.Configure<PerformanceMonitoringOptions>(options =>
        {
            options.EnableMemoryTracking = true;
            options.SlowRequestThreshold = TimeSpan.FromMilliseconds(DefaultSlowRequestThresholdMs);
            options.MemorySamplingInterval = DefaultMemorySamplingIntervalMs;
            options.EnableDetailedRequestTracking = true;
        });

        // Add memory monitoring background service
        builder.Services.AddHostedService<MemoryMonitoringService>();

        return builder;
    }

    internal sealed class MemoryMonitoringService : BackgroundService
    {
        private readonly IPerformanceMonitor _performanceMonitor;
        private readonly ILogger<MemoryMonitoringService> _logger;
        private readonly TimeSpan _interval = TimeSpan.FromSeconds(30);

        public MemoryMonitoringService(
            IPerformanceMonitor performanceMonitor,
            ILogger<MemoryMonitoringService> logger)
        {
            _performanceMonitor = performanceMonitor;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                // Intentionally generic: this is a long-running background monitoring
                // loop. A single failed iteration (e.g. transient GC-info read failure)
                // must not kill the host's background service; log and keep polling.
                try
                {
                    RecordMemoryUsage();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    MemoryMonitoringLog.MemoryMonitoringServiceFailed(_logger, ex);
                }

                try
                {
                    await Task.Delay(_interval, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private void RecordMemoryUsage()
        {
            var memoryUsage = MemoryMonitor.GetMemoryUsage();

            _performanceMonitor.RecordMemoryUsage(
                memoryUsage.AllocatedBytes,
                memoryUsage.Gen0Collections,
                memoryUsage.Gen1Collections,
                memoryUsage.Gen2Collections);

            if (memoryUsage.IsHighMemoryPressure)
            {
                MemoryMonitoringLog.HighMemoryPressureDetected(
                    _logger,
                    memoryUsage.MemoryPressurePercentage,
                    memoryUsage.AllocatedBytes / (1024.0 * 1024.0));
            }
        }
    }

    private static partial class MemoryMonitoringLog
    {
        [LoggerMessage(
            EventId = 8501,
            Level = LogLevel.Warning,
            Message = "High memory pressure detected: {Pressure:F1}% ({AllocatedMB:F0}MB allocated)")]
        public static partial void HighMemoryPressureDetected(ILogger logger, double pressure, double allocatedMB);

        [LoggerMessage(
            EventId = 8502,
            Level = LogLevel.Error,
            Message = "Error in memory monitoring service")]
        public static partial void MemoryMonitoringServiceFailed(ILogger logger, Exception exception);
    }

    private static IHostApplicationBuilder AddAdaptiveSampling(this IHostApplicationBuilder builder)
    {
        // Bind adaptive sampling configuration from environment variables
        builder.Services.Configure<AdaptiveSamplingOptions>(
            builder.Configuration.GetSection(AdaptiveSamplingOptions.SectionName));

        // Register system metrics collector as singleton
        builder.Services.AddSingleton<ISystemMetricsCollector, SystemMetricsCollector>();

        // Register smart sampling rules as singleton
        builder.Services.AddSingleton<SmartSamplingRules>();

        // Register adaptive sampler as singleton
        builder.Services.AddSingleton<AdaptiveSampler>();

        return builder;
    }
}
