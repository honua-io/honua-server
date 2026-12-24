// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Honua.ServiceDefaults;

/// <summary>What a worker process exports itself.</summary>
public enum WorkerTelemetrySignals
{
    /// <summary>Metrics and traces, for a worker that runs many jobs.</summary>
    MetricsAndTraces,

    /// <summary>
    /// Traces only, for a process that runs one job and exits. Its counters would each appear once
    /// and never increase, and every process would add a new set of series.
    /// </summary>
    Traces,
}

public static partial class Extensions
{
    private const string OtlpEndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";
    private const string OtlpHeadersKey = "OTEL_EXPORTER_OTLP_HEADERS";

    /// <summary>
    /// Exports a headless worker's metrics and traces over OTLP. A worker has no HTTP listener to
    /// scrape, so nothing is registered until an OTLP endpoint is configured.
    /// </summary>
    /// <remarks>
    /// Outgoing HTTP and database instrumentation and log export stay off: a worker's requests carry
    /// bucket hosts and object keys, and its logs carry tool arguments. Spans follow
    /// <c>Tracing:SamplingRatio</c> alone; adaptive sampling measures request load.
    /// </remarks>
    /// <param name="builder">The worker host builder.</param>
    /// <param name="serviceName">The service name reported on every exported signal.</param>
    /// <param name="signals">The signals this process exports.</param>
    /// <returns>The same builder.</returns>
    public static IHostApplicationBuilder AddWorkerTelemetry(
        this IHostApplicationBuilder builder, string serviceName, WorkerTelemetrySignals signals)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        var tracingOptions = new TracingOptions();
        builder.Configuration.GetSection(TracingOptions.SectionName).Bind(tracingOptions);
        var endpoint = ResolveOtlpEndpoint(builder.Configuration, tracingOptions);
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return builder;
        }

        UseStandardOtlpSettings(builder.Configuration, endpoint, ResolveOtlpHeaders(builder.Configuration, tracingOptions));
        ApplyExporterSpanEventLimit(builder.Configuration, tracingOptions);

        var telemetry = builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(
                serviceName,
                serviceVersion: HonuaTelemetry.ServiceVersion,
                serviceInstanceId: Environment.MachineName));
        if (signals == WorkerTelemetrySignals.MetricsAndTraces)
        {
            telemetry.WithMetrics(metrics => metrics
                .AddRuntimeInstrumentation()
                .AddProcessInstrumentation()
                .AddMeter(_meterNames)
                .AddOtlpExporter());
        }

        if (tracingOptions.Enabled)
        {
            telemetry.WithTracing(tracing => tracing
                .SetSampler(CreateRatioSampler(tracingOptions))
                .AddSource(_activitySourceNames)
                .AddProcessor(new SpanSanitizingProcessor(tracingOptions))
                .AddOtlpExporter());
        }

        return builder;
    }

    // The exporter appends the per-signal path of OTLP over HTTP only to an endpoint it reads from
    // configuration itself; an endpoint set on its options is used unchanged for every signal.
    private static void UseStandardOtlpSettings(IConfigurationManager configuration, string endpoint, string? headers)
        => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [OtlpEndpointKey] = endpoint,
            [OtlpHeadersKey] = headers,
        });
}
