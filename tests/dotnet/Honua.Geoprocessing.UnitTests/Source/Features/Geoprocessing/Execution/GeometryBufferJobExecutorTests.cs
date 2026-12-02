// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class GeometryBufferJobExecutorTests
{
    // POINT(0 0) — same WKB the durable-runtime tests use.
    private const string PointWkbBase64 = "AQEAAAAAAAAAAAAAAAAAAAAAAAAA";

    // EWKB POINT(0 0) carrying an embedded SRID of 3857.
    private const string PointEwkbSrid3857Base64 = "AQEAACARDwAAAAAAAAAAAAAAAAAAAAAAAA==";

    [UnitTest]
    public async Task ExecuteAsync_UnsupportedProcessId_FailsWithClassifiedMessage()
    {
        var executor = CreateExecutor(out _);
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-test");

        var record = CreateJobRecord(
            processId: "geometry.simplify",
            includeInputs: false);

        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
        result.ErrorMessage.Should().Contain("geometry.buffer");
        result.ErrorMessage.Should().NotContain("No executor");

        await context.DidNotReceiveWithAnyArgs().PublishArtifactAsync(default!, default);
    }

    [UnitTest]
    public async Task ExecuteAsync_MissingProcessId_FailsCleanly()
    {
        var executor = CreateExecutor(out _);
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-test");

        var record = CreateJobRecord(processId: null, includeInputs: false);

        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("geometry.buffer");
    }

    [UnitTest]
    public async Task ExecuteAsync_HappyPath_PublishesDataUriArtifact()
    {
        var executor = CreateExecutor(out _);
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-happy");

        string? publishedUri = null;
        context
            .When(c => c.PublishArtifactAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => publishedUri = call.ArgAt<string>(0));

        var record = CreateJobRecord(
            processId: GeometryBufferJobExecutor.HandledProcessId,
            includeInputs: true,
            distance: "10");

        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        publishedUri.Should().NotBeNull();
        publishedUri!.Should().StartWith("data:application/geo+json;base64,");

        var base64 = publishedUri["data:application/geo+json;base64,".Length..];
        var bytes = Convert.FromBase64String(base64);
        using var doc = JsonDocument.Parse(bytes);
        doc.RootElement.GetProperty("type").GetString().Should().Be("Feature");
        doc.RootElement.GetProperty("properties").GetProperty("processId").GetString()
            .Should().Be("geometry.buffer");
        doc.RootElement.GetProperty("properties").GetProperty("bufferDistance").GetDouble()
            .Should().BeApproximately(10d, 1e-9);
    }

    [UnitTest]
    public async Task ExecuteAsync_GeodesicRequested_SucceedsWithMetricBuffer()
    {
        var executor = CreateExecutor(out _);
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-geo");

        string? publishedUri = null;
        context
            .When(c => c.PublishArtifactAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => publishedUri = call.ArgAt<string>(0));

        var record = CreateJobRecord(
            processId: GeometryBufferJobExecutor.HandledProcessId,
            includeInputs: true,
            distance: "1000",
            geodesic: "true",
            srid: "4326");

        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        publishedUri.Should().NotBeNull();
        publishedUri!.Should().StartWith("data:application/geo+json;base64,");
    }

    [UnitTest]
    public async Task ExecuteAsync_EmbeddedSridMismatch_FailsAsInputValidation()
    {
        var executor = CreateExecutor(out _);
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-srid");

        // EWKB carries SRID 3857 while the declared srid input is 4326.
        var record = CreateJobRecord(
            processId: GeometryBufferJobExecutor.HandledProcessId,
            includeInputs: true,
            wkb: PointEwkbSrid3857Base64);

        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("SRID");
        result.ErrorMessage.Should().Contain("3857");
        result.IsRetryable.Should().BeFalse("the same inputs fail the same way on every attempt");

        await context.DidNotReceiveWithAnyArgs().PublishArtifactAsync(default!, default);
    }

    [UnitTest]
    public async Task ExecuteAsync_EmbeddedSridMatchesDeclared_Succeeds()
    {
        var executor = CreateExecutor(out _);
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-srid-ok");

        // EWKB carries SRID 3857 and the declared srid input matches.
        var record = CreateJobRecord(
            processId: GeometryBufferJobExecutor.HandledProcessId,
            includeInputs: true,
            wkb: PointEwkbSrid3857Base64,
            srid: "3857",
            distance: "10");

        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
    }

    [UnitTest]
    public async Task ExecuteAsync_ZeroDistance_FailsWithPositiveDistanceMessage()
    {
        var executor = CreateExecutor(out _);
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-zero");

        var record = CreateJobRecord(
            processId: GeometryBufferJobExecutor.HandledProcessId,
            includeInputs: true,
            distance: "0");

        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("distance");
        result.ErrorMessage.Should().NotContain("produced an empty geometry",
            "a non-positive distance is now caught at input validation, not as a late empty-geometry failure");

        await context.DidNotReceiveWithAnyArgs().PublishArtifactAsync(default!, default);
    }

    [UnitTest]
    public async Task ExecuteAsync_NegativeDistance_FailsWithPositiveDistanceMessage()
    {
        var executor = CreateExecutor(out _);
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-neg");

        var record = CreateJobRecord(
            processId: GeometryBufferJobExecutor.HandledProcessId,
            includeInputs: true,
            distance: "-5");

        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("distance");

        await context.DidNotReceiveWithAnyArgs().PublishArtifactAsync(default!, default);
    }

    [UnitTest]
    public async Task ExecuteAsync_MissingWkb_FailsBeforeBufferComputation()
    {
        var executor = CreateExecutor(out _);
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-missing");

        var record = CreateJobRecord(
            processId: GeometryBufferJobExecutor.HandledProcessId,
            includeInputs: true,
            omitWkb: true);

        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("wkb");

        await context.DidNotReceiveWithAnyArgs().PublishArtifactAsync(default!, default);
    }

    [UnitTest]
    public async Task ExecuteAsync_PayloadExceedsMaxArtifactBytes_FailsWithGuardrail()
    {
        // 64 byte cap is below the smallest possible buffered Feature payload.
        var executor = CreateExecutor(out _, maxArtifactBytes: 64);
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-too-big");

        var record = CreateJobRecord(
            processId: GeometryBufferJobExecutor.HandledProcessId,
            includeInputs: true,
            distance: "100");

        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("MaxArtifactBytes");

        await context.DidNotReceiveWithAnyArgs().PublishArtifactAsync(default!, default);
    }

    [UnitTest]
    public async Task ExecuteAsync_Cancellation_PropagatesOperationCanceled()
    {
        var executor = CreateExecutor(out _);
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-cancel");

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var record = CreateJobRecord(
            processId: GeometryBufferJobExecutor.HandledProcessId,
            includeInputs: true);

        var act = async () => await executor.ExecuteAsync(record, context, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await context.DidNotReceiveWithAnyArgs().PublishArtifactAsync(default!, default);
    }

    [UnitTest]
    public void BufferCooperatively_LargeCollection_MatchesSingleBufferArea()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 32610);
        var points = Enumerable.Range(0, 5)
            .Select(i => factory.CreatePoint(new Coordinate(i * 10d, 0d)))
            .ToArray();
        var multi = factory.CreateMultiPoint(points);

        var direct = multi.Buffer(5d);
        var chunked = GeometryBufferJobExecutor.BufferCooperatively(new GeometryBufferJobExecutor.BufferCooperativeRequest
        {
            Geometry = multi,
            Distance = 5d,
            CancellationToken = CancellationToken.None,
            ChunkSize = 2,
        });

        chunked.IsEmpty.Should().BeFalse();
        chunked.Area.Should().BeApproximately(direct.Area, 1e-6);
    }

    [UnitTest]
    public void BufferCooperatively_StopsBetweenChunks_WhenCancelled()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 32610);
        var points = Enumerable.Range(0, 5)
            .Select(i => factory.CreatePoint(new Coordinate(i * 10d, 0d)))
            .ToArray();
        var multi = factory.CreateMultiPoint(points);
        using var cts = new CancellationTokenSource();
        var chunks = 0;

        var act = () => GeometryBufferJobExecutor.BufferCooperatively(new GeometryBufferJobExecutor.BufferCooperativeRequest
        {
            Geometry = multi,
            Distance = 5d,
            CancellationToken = cts.Token,
            ChunkSize = 1,
            AfterChunk = _ =>
            {
                chunks++;
                cts.Cancel();
            },
        });

        act.Should().Throw<OperationCanceledException>();
        chunks.Should().Be(1);
    }

    [UnitTest]
    public async Task ExecuteAsync_ScaledDistanceOverflowsFiniteDouble_ReturnsNonRetryableInvalidInput()
    {
        var executor = CreateExecutor(out _);
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-overflow");
        var record = WithStepInput(
            CreateJobRecord(
                processId: GeometryBufferJobExecutor.HandledProcessId,
                includeInputs: true,
                distance: "1e308",
                geodesic: "false"),
            "unit",
            "kilometers");

        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse();
        result.ErrorMessage.Should().Contain("overflows finite");
        await context.DidNotReceiveWithAnyArgs().PublishArtifactAsync(default!, default);
    }

    [UnitTest]
    public async Task ExecuteAsync_GeodesicDistanceExceedsPhysicalCeiling_ReturnsNonRetryableInvalidInput()
    {
        var executor = CreateExecutor(out _);
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-geodesic-ceiling");
        var record = WithStepInput(
            CreateJobRecord(
                processId: GeometryBufferJobExecutor.HandledProcessId,
                includeInputs: true,
                distance: "25000",
                geodesic: "true"),
            "unit",
            "kilometers");

        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse();
        result.ErrorMessage.Should().Contain("physical limit");
        await context.DidNotReceiveWithAnyArgs().PublishArtifactAsync(default!, default);
    }

    private static ExecutionJobRecord WithStepInput(ExecutionJobRecord job, string key, string value)
    {
        var parameters = new Dictionary<string, string>(job.Spec.Parameters, StringComparer.Ordinal)
        {
            [$"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.{key}"] = value
        };
        return job with { Spec = job.Spec with { Parameters = parameters } };
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static GeometryBufferJobExecutor CreateExecutor(
        out IOptionsMonitor<GeoprocessingExecutorOptions> monitor,
        long maxArtifactBytes = 50L * 1024L * 1024L)
    {
        var options = new GeoprocessingExecutorOptions
        {
            MaxArtifactBytes = maxArtifactBytes,
            ResultRetention = TimeSpan.FromDays(7)
        };
        monitor = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        monitor.CurrentValue.Returns(options);
        return new GeometryBufferJobExecutor(monitor, NullLogger<GeometryBufferJobExecutor>.Instance);
    }

    private static ExecutionJobRecord CreateJobRecord(
        string? processId,
        bool includeInputs,
        string distance = "25.5",
        string? geodesic = null,
        bool omitWkb = false,
        string wkb = PointWkbBase64,
        string srid = "4326")
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);

        if (!string.IsNullOrEmpty(processId))
        {
            parameters[ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = processId;
            parameters["protocolProcessId"] = processId;
        }

        if (includeInputs)
        {
            if (!omitWkb)
            {
                parameters[$"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.wkb"] = wkb;
            }
            parameters[$"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.srid"] = srid;
            parameters[$"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.distance"] = distance;
            if (!string.IsNullOrEmpty(geodesic))
            {
                parameters[$"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.geodesic"] = geodesic;
            }
        }

        return new ExecutionJobRecord
        {
            OperationId = "op-test",
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "geoprocessing:test",
                Parameters = parameters
            }
        };
    }
}
