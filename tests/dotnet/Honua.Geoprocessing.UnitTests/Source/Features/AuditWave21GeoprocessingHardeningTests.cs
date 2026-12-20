// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Geoprocessing;
using Honua.Geoprocessing.CustomCode;
using Honua.Geoprocessing.Diagnostics;
using Honua.Geoprocessing.Execution;
using Honua.Geoprocessing.Release;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NSubstitute;

namespace Honua.Geoprocessing.UnitTests;

public sealed class AuditWave21GeoprocessingHardeningTests
{
    private static readonly GeometryFactory Factory = new(new PrecisionModel(), 4326);

    [UnitTest]
    public async Task GeoprocessingImportArtifactWriter_OversizedBrokeredStream_StopsAtLimit()
    {
        var descriptor = new CustomCodeArtifactDescriptor
        {
            JobId = "job-1",
            Attempt = 1,
            Name = "out.geojson",
            ObjectKey = "jobs/job-1/out.geojson",
            ContentType = "application/geo+json",
            SizeBytes = 64,
            State = "available"
        };
        var reference = descriptor.Serialize();
        var job = CreateSucceededJob("job-1", [reference]);
        var trackingStream = new TrackingReadStream(4096);
        var storage = Substitute.For<ICloudFileStorage>();
        storage.DownloadAsync(descriptor.ObjectKey, Arg.Any<CancellationToken>())
            .Returns(trackingStream);

        using var destination = new MemoryStream();
        var act = async () => await GeoprocessingImportArtifactWriter.WriteAsync(
            reference, job, destination, null, 256, 256, CancellationToken.None, storage);

        await act.Should().ThrowAsync<InvalidDataException>();
        trackingStream.BytesRead.Should().BeLessThan(trackingStream.TotalLength);
    }

    [UnitTest]
    public void GpDiagnosticEvidenceBuilder_OversizedNonBase64_RejectsBeforeDecoding()
    {
        var method = typeof(GpDiagnosticEvidenceBuilder).GetMethod(
            "RedactLoadedInclusion",
            BindingFlags.Static | BindingFlags.NonPublic);
        method.Should().NotBeNull();

        var oversizedLength = ((GpDiagnosticEvidence.MaxInputBytes / 3) * 4) + 128;
        var item = new GpDiagnosticIncludedInput
        {
            Id = "input-1",
            ContentIncluded = true,
            ContentBase64 = new string('!', oversizedLength)
        };

        var act = () => method!.Invoke(null, [item]);
        act.Should().Throw<TargetInvocationException>()
            .WithInnerException<GpDiagnosticBundleException>()
            .WithMessage("*export byte ceiling*");
    }

    [UnitTest]
    public async Task AttributeCastTransformExecutor_NonFiniteDoubleStrings_FollowOnError()
    {
        var features = new List<IFeature>
        {
            new Feature(Factory.CreatePoint(new Coordinate(0, 0)), new AttributesTable { { "v", "NaN" } }),
            new Feature(Factory.CreatePoint(new Coordinate(1, 1)), new AttributesTable { { "v", "Infinity" } }),
            new Feature(Factory.CreatePoint(new Coordinate(2, 2)), new AttributesTable { { "v", "-Infinity" } }),
            new Feature(Factory.CreatePoint(new Coordinate(3, 3)), new AttributesTable { { "v", "42.5" } }),
        };

        var (result, output) = await ExecuteTransformAsync(
            new AttributeCastTransformExecutor(CreateOptions()),
            new TransformRequest(AttributeCastTransformExecutor.HandledProcessId, features, new()
            {
                ["field"] = "v",
                ["to"] = "double",
                ["onError"] = "drop"
            }));

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        output.Should().HaveCount(1);
        output[0].Attributes["v"].Should().Be(42.5d);
    }

    [UnitTest]
    public async Task PivotTransformExecutor_DelimiterInKeys_DoesNotCollide()
    {
        var features = new List<IFeature>
        {
            new Feature(null, new AttributesTable { { "a", "x\u001fy" }, { "b", "z" }, { "p", "c1" }, { "v", 1 } }),
            new Feature(null, new AttributesTable { { "a", "x" }, { "b", "y\u001fz" }, { "p", "c2" }, { "v", 2 } }),
        };

        var (result, output) = await ExecuteTransformAsync(
            new PivotTransformExecutor(CreateOptions()),
            new TransformRequest(PivotTransformExecutor.HandledProcessId, features, new()
            {
                ["groupBy"] = "a,b",
                ["pivotField"] = "p",
                ["valueField"] = "v"
            }));

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        output.Should().HaveCount(2);
    }

    [UnitTest]
    public async Task PivotAndUnpivot_DuplicateGroupOrKeepFields_DoNotThrow()
    {
        var pivotFeatures = new List<IFeature>
        {
            new Feature(null, new AttributesTable { { "city", "A" }, { "p", "c1" }, { "v", 1 } }),
        };
        var (pivotResult, pivotOut) = await ExecuteTransformAsync(
            new PivotTransformExecutor(CreateOptions()),
            new TransformRequest(PivotTransformExecutor.HandledProcessId, pivotFeatures, new()
            {
                ["groupBy"] = "city,city",
                ["pivotField"] = "p",
                ["valueField"] = "v"
            }));
        pivotResult.Status.Should().Be(ExecutionJobStatus.Succeeded);
        pivotOut.Should().HaveCount(1);

        var unpivotFeatures = new List<IFeature>
        {
            new Feature(null, new AttributesTable { { "id", 1 }, { "m1", 10 } }),
        };
        var (unpivotResult, unpivotOut) = await ExecuteTransformAsync(
            new UnpivotTransformExecutor(CreateOptions()),
            new TransformRequest(UnpivotTransformExecutor.HandledProcessId, unpivotFeatures, new()
            {
                ["fields"] = "m1",
                ["keep"] = "id,id"
            }));
        unpivotResult.Status.Should().Be(ExecutionJobStatus.Succeeded);
        unpivotOut.Should().HaveCount(1);
    }

    [UnitTest]
    public void GeoprocessingConversionHelpers_NonFiniteNumbers_AreBounded()
    {
        var dryRunNan = GeoprocessingConversionHelpers.ToProtoDryRunResponse(new DryRunResult
        {
            EstimatedDurationSeconds = double.NaN,
            EstimatedArtifacts = [],
            SideEffects = []
        });
        dryRunNan.Result.EstimatedDurationSeconds.Should().Be(0);

        var dryRunInf = GeoprocessingConversionHelpers.ToProtoDryRunResponse(new DryRunResult
        {
            EstimatedDurationSeconds = double.PositiveInfinity,
            EstimatedArtifacts = [],
            SideEffects = []
        });
        dryRunInf.Result.EstimatedDurationSeconds.Should().Be(0);

        var job = CreateSucceededJob("job-nan", []) with { PercentComplete = double.NaN };
        var progress = GeoprocessingConversionHelpers.ToProtoGetJobResponse(job);
        progress.Progress.ProgressPercent.Should().Be(0);
    }

    [UnitTest]
    public void EnumTryParseSites_NumericUndefinedValues_AreRejected()
    {
        var priorityMethod = typeof(GeoprocessingJobService).GetMethod(
            "ResolvePriority", BindingFlags.Static | BindingFlags.NonPublic);
        var priority = (OperationPriority)priorityMethod!.Invoke(
            null, [new Dictionary<string, string> { ["admission.priority"] = "999" }])!;
        priority.Should().Be(OperationPriority.Normal);

        var job = CreateNumericEnumJob();
        AssertArtifactKindsRejectUndefined(job);
        AssertPackReleaseRejectsUndefined();
    }

    private static ExecutionJobRecord CreateNumericEnumJob()
        => CreateSucceededJob("job-enum", []) with
        {
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "proc",
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Backend = "local",
                Parameters = new Dictionary<string, string> { [ExecutionJobParameterKeys.GeoprocessingOutputArtifactKinds] = "999" }
            }
        };

    private static void AssertArtifactKindsRejectUndefined(ExecutionJobRecord job)
    {
        var pkgMethod = typeof(GeoprocessingResultPackageFactory).GetMethod(
            "ResolveOutputArtifactKinds", BindingFlags.Static | BindingFlags.NonPublic);
        ((ArtifactKind[])pkgMethod!.Invoke(null, [job, Substitute.For<IProcessCatalog>()])!)
            .Should().NotContain((ArtifactKind)999);

        var wsKindMethod = typeof(WorkspaceRoutingJobExecutionContext).GetMethod(
            "ResolveOutputKind", BindingFlags.Static | BindingFlags.NonPublic);
        ((ArtifactKind)wsKindMethod!.Invoke(null, [job, 0])!).Should().Be(ArtifactKind.File);

        var wsListMethod = typeof(WorkspaceRoutingJobExecutionContext).GetMethod(
            "ResolveDeclaredKinds", BindingFlags.Static | BindingFlags.NonPublic);
        ((List<ArtifactKind>)wsListMethod!.Invoke(null, [job])!).Should().NotContain((ArtifactKind)999);
    }

    private static void AssertPackReleaseRejectsUndefined()
    {
        var pack = new GpReleaseManagedPack
        {
            ExecutionMode = GpReleaseManagedPack.BakedPackMode,
            RuntimeProfile = "gpu-default",
            GpuResources = new GpReleaseGpuResources(),
            AdmissionLimits = new GpReleaseAdmissionLimits(),
            ProtocolMetadata = new GpReleaseProtocolMetadata
            {
                Parameters = [new GpReleaseParameterSpec { Name = "p", ValueType = "999" }],
                OutputArtifactKinds = ["999"]
            }
        };
        var paramMethod = typeof(PackReleaseProcessCatalog).GetMethod(
            "BuildParameters", BindingFlags.Static | BindingFlags.NonPublic);
        ((ProcessParameterSpec[])paramMethod!.Invoke(null, ["proc", "proc", pack])!)[0].ValueType
            .Should().Be(ProcessParameterValueType.Text);

        var outMethod = typeof(PackReleaseProcessCatalog).GetMethod(
            "BuildOutputArtifactKinds", BindingFlags.Static | BindingFlags.NonPublic);
        ((ArtifactKind[])outMethod!.Invoke(null, ["proc", "proc", pack])!).Should().NotContain((ArtifactKind)999);
    }

    private static IOptionsMonitor<GeoprocessingExecutorOptions> CreateOptions()
    {
        var monitor = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        monitor.CurrentValue.Returns(new GeoprocessingExecutorOptions());
        return monitor;
    }

    private static ExecutionJobRecord CreateSucceededJob(string id, IReadOnlyList<string> artifacts)
        => new()
        {
            OperationId = id,
            Status = ExecutionJobStatus.Succeeded,
            AttemptCount = 1,
            ArtifactReferences = artifacts,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "proc",
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Backend = "local",
                Parameters = new Dictionary<string, string>()
            }
        };

    private readonly record struct TransformRequest(
        string ProcessId,
        IReadOnlyList<IFeature> Features,
        Dictionary<string, string> StepInputs);

    private static async Task<(JobExecutionResult Result, List<IFeature> Output)> ExecuteTransformAsync(
        FeatureCollectionTransformExecutor executor,
        TransformRequest request)
    {
        var payload = BoundedArtifactWriter.WriteFeatureCollection(
            request.Features, request.ProcessId, 1024 * 1024, CancellationToken.None);
        var stepPrefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = request.ProcessId,
            [stepPrefix + "input"] = "data:application/geo+json;base64," + Convert.ToBase64String(payload),
        };
        foreach (var (key, value) in request.StepInputs)
        {
            parameters[stepPrefix + key] = value;
        }

        string? published = null;
        var context = Substitute.For<IJobExecutionContext>();
        context.PublishArtifactAsync(Arg.Do<string>(s => published = s), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        context.ReportProgressAsync(Arg.Any<double?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var job = CreateSucceededJob("job-test", []) with
        {
            Status = ExecutionJobStatus.Running,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = request.ProcessId,
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Backend = "local",
                Parameters = parameters
            }
        };

        var result = await executor.ExecuteAsync(job, context, CancellationToken.None);
        return (result, await ReadPublishedFeaturesAsync(result, published));
    }

    private static async Task<List<IFeature>> ReadPublishedFeaturesAsync(
        JobExecutionResult result,
        string? published)
    {
        var output = new List<IFeature>();
        if (result.Status != ExecutionJobStatus.Succeeded || string.IsNullOrWhiteSpace(published))
        {
            return output;
        }

        FeatureStreamArtifact.TryOpenRead(published, out var err, out var stream, 1024 * 1024).Should().BeTrue(err);
        await foreach (var feature in stream!)
        {
            output.Add(feature);
        }

        return output;
    }

    private sealed class TrackingReadStream(int totalLength) : Stream
    {
        private readonly byte[] _data = Encoding.UTF8.GetBytes(new string('x', totalLength));
        private int _position;

        public int TotalLength => totalLength;
        public int BytesRead => _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var available = Math.Min(count, Math.Min(128, _data.Length - _position));
            if (available <= 0)
            {
                return 0;
            }

            Array.Copy(_data, _position, buffer, offset, available);
            _position += available;
            return available;
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var available = Math.Min(buffer.Length, Math.Min(128, _data.Length - _position));
            if (available <= 0)
            {
                return ValueTask.FromResult(0);
            }

            _data.AsSpan(_position, available).CopyTo(buffer.Span);
            _position += available;
            return ValueTask.FromResult(available);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
