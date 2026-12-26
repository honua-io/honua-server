// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Honua.ServiceDefaults;

public enum WorkerTelemetrySignals
{
    MetricsAndTraces,

    // For a process that runs one job and exits. Its counters would each appear once and never
    // increase, and every process would add a new set of series.
    Traces,
}

public static partial class Extensions
{
    private const string OtlpEndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";
    private const string OtlpHeadersKey = "OTEL_EXPORTER_OTLP_HEADERS";

    // A worker has no HTTP listener to scrape, so it pushes, and only to a configured endpoint.
    // Outgoing HTTP and database instrumentation and log export stay off: a worker's requests carry
    // bucket hosts and object keys, and its logs carry tool arguments.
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
            AddWorkerTracing(telemetry, tracingOptions);
        }

        return builder;
    }

    // Adaptive sampling measures request load, which a worker does not have.
    private static void AddWorkerTracing(OpenTelemetryBuilder telemetry, TracingOptions options)
        => telemetry.WithTracing(tracing => tracing
            .SetSampler(CreateRatioSampler(options))
            .AddSource(_activitySourceNames)
            .AddProcessor(new SpanSanitizingProcessor(options))
            .AddOtlpExporter());

    // The exporter appends the per-signal path of OTLP over HTTP only to an endpoint it reads from
    // configuration itself; an endpoint set on its options is used unchanged for every signal.
    private static void UseStandardOtlpSettings(IConfigurationManager configuration, string endpoint, string? headers)
        => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [OtlpEndpointKey] = endpoint,
            [OtlpHeadersKey] = headers,
        });
}
