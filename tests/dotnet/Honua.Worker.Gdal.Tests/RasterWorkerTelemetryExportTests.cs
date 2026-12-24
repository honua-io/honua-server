// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry.Metrics;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class RasterWorkerTelemetryExportTests
{
    private const string ProcessId = "raster.test.export";

    [UnitTest]
    public async Task WorkerHost_ExportsRasterSeriesAndSpansOverOtlp()
    {
        await using var collector = await OtlpCaptureServer.StartAsync();

        await RunOneJobAsync("OTEL_EXPORTER_OTLP_ENDPOINT", collector.Endpoint);

        collector.Metrics.Should().Contain(RasterExecutionTelemetry.Metrics.PhaseDuration)
            .And.Contain(RasterExecutionTelemetry.Metrics.WorkerScratchAvailableRatio)
            .And.Contain(RasterExecutionTelemetry.Metrics.Failures, "an alert needs the zero before the first failure")
            .And.Contain(GdalWorkerTelemetry.ServiceName);
        collector.Traces.Should().Contain(RasterExecutionTelemetry.Activities.Run)
            .And.Contain(GdalWorkerTelemetry.ServiceName);
    }

    [UnitTest]
    public async Task WorkerHost_AcceptsTheSameTracingEndpointSettingAsTheServer()
    {
        await using var collector = await OtlpCaptureServer.StartAsync();

        await RunOneJobAsync("Tracing:OtlpEndpoint", collector.Endpoint);

        collector.Metrics.Should().Contain(RasterExecutionTelemetry.Metrics.PhaseDuration);
        collector.Traces.Should().Contain(RasterExecutionTelemetry.Activities.Run);
    }

    [UnitTest]
    public async Task WorkerHost_ExportsNoOutgoingRequestHostsAndNoLogs()
    {
        await using var collector = await OtlpCaptureServer.StartAsync();
        await using var objectStore = await OtlpCaptureServer.StartAsync();

        await RunOneJobAsync(
            "OTEL_EXPORTER_OTLP_ENDPOINT",
            collector.Endpoint,
            async () =>
            {
                using var client = new HttpClient();
                using var response = await client.GetAsync(new Uri($"{objectStore.Endpoint}/private-object-key"));
            });

        collector.Paths.Should().BeEquivalentTo("/v1/metrics", "/v1/traces");
        (collector.Metrics + collector.Traces).Should().NotContain("server.address")
            .And.NotContain("private-object-key");
    }

    [UnitTest]
    public async Task OneShotWorker_ExportsItsTraceAndNoMetrics()
    {
        await using var collector = await OtlpCaptureServer.StartAsync();

        await RunOneJobAsync(
            new WorkerExport("OTEL_EXPORTER_OTLP_ENDPOINT", collector.Endpoint, WorkerTelemetrySignals.Traces),
            () => Task.CompletedTask);

        collector.Paths.Should().BeEquivalentTo("/v1/traces");
        collector.Traces.Should().Contain(RasterExecutionTelemetry.Activities.Run);
    }

    private static Task RunOneJobAsync(string endpointSetting, string endpoint, Func<Task>? work = null)
        => RunOneJobAsync(
            new WorkerExport(endpointSetting, endpoint, WorkerTelemetrySignals.MetricsAndTraces), work ?? (() => Task.CompletedTask));

    private static async Task RunOneJobAsync(WorkerExport export, Func<Task> work)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [export.EndpointSetting] = export.Endpoint,
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
            ["Tracing:SamplingRatio"] = "1",
        });
        builder.AddWorkerTelemetry(GdalWorkerTelemetry.ServiceName, export.Signals);
        builder.Services.AddOptions<GdalWorkerOptions>();
        builder.Services.AddHostedService<RasterWorkerMetricsService>();

        using var host = builder.Build();
        await host.StartAsync();
        var executor = new GdalDispatchJobExecutor(
            [new WorkingProcessExecutor(work)],
            NullLogger<GdalDispatchJobExecutor>.Instance);
        var result = await executor.ExecuteAsync(CreateJob(), new RecordingJobExecutionContext("export-job"), CancellationToken.None);
        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        host.Services.GetService<MeterProvider>()?.ForceFlush();
        await host.StopAsync();
    }

    private static ExecutionJobRecord CreateJob() => new()
    {
        OperationId = "export-job",
        Status = ExecutionJobStatus.Running,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.Geoprocessing,
            TargetKind = BatchComputeTargetKind.LocalProcess,
            Backend = "local",
            WorkloadName = ProcessId,
            RuntimeProfile = RuntimeProfiles.Native,
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [GdalWorkerParameterKeys.ProcessDefinitions] = ProcessId,
            },
        },
    };

    private sealed record WorkerExport(string EndpointSetting, string Endpoint, WorkerTelemetrySignals Signals);

    private sealed class WorkingProcessExecutor(Func<Task> work) : IProcessExecutor
    {
        public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

        public IReadOnlySet<string> ProcessIds { get; } = new HashSet<string>(StringComparer.Ordinal) { ProcessId };

        public async Task<JobExecutionResult> ExecuteAsync(
            ExecutionJobRecord job,
            IJobExecutionContext context,
            CancellationToken cancellationToken)
        {
            await work();
            return JobExecutionResult.Succeeded();
        }
    }
}
