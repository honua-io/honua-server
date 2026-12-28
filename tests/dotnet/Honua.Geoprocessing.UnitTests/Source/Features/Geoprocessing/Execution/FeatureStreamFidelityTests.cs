// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Authorization.Domain;
using Honua.FileStorage;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class FeatureStreamFidelityTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "honua-fidelity-" + Guid.NewGuid().ToString("N"));
    private readonly string _scratchRoot;
    private readonly GeoprocessingOutputStagingOptions _staging;
    private readonly Dictionary<string, ExecutionJobRecord> _records = new(StringComparer.Ordinal);
    private readonly IExecutionJobStore _jobs = Substitute.For<IExecutionJobStore>();

    public FeatureStreamFidelityTests()
    {
        Directory.CreateDirectory(_root);
        _scratchRoot = Path.Join(_root, "scratch");
        var shared = Path.Join(_root, "shared");
        Directory.CreateDirectory(shared);
        _staging = GeoprocessingOutputStoreTestHelper.Attest(new GeoprocessingOutputStagingOptions
        {
            Enabled = true,
            LocalRootPath = shared,
            StoreReference = "fidelity-store",
            MaxInlineArtifactBytes = 1024,
        });
        _jobs.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(_records.GetValueOrDefault(call.ArgAt<string>(0))));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private enum DeliveryMode
    {
        Inline,
        Spilled,
    }

    [UnitTest]
    public async Task FeatureStream_PreservesCrsZMAndTypedAttributes_Inline()
    {
        var (published, decoded) = await PublishAndDecodeFidelityAsync(DeliveryMode.Inline);
        published.ArtifactReference.Should().StartWith(FeatureCollectionArtifact.DataUriPrefix);
        AssertFidelityFeatures(decoded);
    }

    [UnitTest]
    public async Task FeatureStream_PreservesCrsZMAndTypedAttributes_Spilled()
    {
        var (published, decoded) = await PublishAndDecodeFidelityAsync(DeliveryMode.Spilled);
        DurableFeatureStream.TryParse(published.ArtifactReference, out var descriptor).Should().BeTrue();
        descriptor!.CrsState.Should().Be("known");
        descriptor.Srid.Should().Be(32633);
        descriptor.HasZ.Should().BeTrue();
        descriptor.HasM.Should().BeTrue();
        descriptor.SchemaDigest.Should().HaveLength(64);
        AssertFidelityFeatures(decoded);
    }

    private async Task<(FeatureStreamPublisher.PublishResult Published, List<IFeature> Decoded)>
        PublishAndDecodeFidelityAsync(DeliveryMode mode)
    {
        var features = BuildFidelityFeatures(mode);
        var store = new FileSystemGeoprocessingOutputObjectStore(Options.Create(_staging));
        var job = GeoprocessingJobTestHelper.CreateStepJob("fidelity-prod", "source.geojson");
        _records[job.OperationId] = job;
        var isSpilled = mode == DeliveryMode.Spilled;
        var stagingOpts = isSpilled
            ? _staging
            : new GeoprocessingOutputStagingOptions { Enabled = false, MaxInlineArtifactBytes = 4 * 1024 * 1024 };
        var ctx = new ManagedFeatureStreamContext(
            Substitute.For<IJobExecutionContext>(),
            job,
            new ManagedFeatureStreamServices { Store = isSpilled ? store : null, Jobs = _jobs, Options = stagingOpts });

        var published = await FeatureStreamPublisher.PublishAsync(
            new FeatureStreamPublishRequest
            {
                Features = FeatureStreamArtifact.ToAsync(features),
                ProcessId = "source.geojson",
                InputCount = features.Length,
                OutputRootDirectory = _scratchRoot,
                OperationId = job.OperationId,
                ExecutionContext = ctx,
            },
            CancellationToken.None);
        _records[job.OperationId] = job with { Status = ExecutionJobStatus.Succeeded, ArtifactReferences = [published.ArtifactReference] };

        FeatureStreamArtifact.TryOpenRead(
            published.ArtifactReference, out var openErr, out var stream, outputRootDirectory: _scratchRoot, executionContext: ctx)
            .Should().BeTrue(openErr);

        var decoded = new List<IFeature>();
        await foreach (var f in stream)
        {
            decoded.Add(f);
        }

        return (published, decoded);
    }

    private static IFeature[] BuildFidelityFeatures(DeliveryMode mode)
    {
        var utm = new GeometryFactory(new PrecisionModel(), 32633);
        var attributes = new AttributesTable
        {
            { "label", "Kīlauea 日本" },
            { "exact_dec", 12345678901234567890.12345678m },
            { "utc_dt", new DateTime(2026, 6, 15, 14, 30, 45, DateTimeKind.Utc) },
            { "off_dto", new DateTimeOffset(2026, 6, 15, 16, 30, 45, TimeSpan.FromHours(2)) },
            { "day", new DateOnly(2026, 6, 15) },
            { "clock", new TimeOnly(14, 30, 45, 123) },
            { "uid", Guid.Parse("7b8e1f0a-2c44-4d91-9e12-3f4a5b6c7d8e") },
            { "raw", new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x01 } },
            { "big_u64", 18_000_000_000_000_000_123UL },
            { "flt", 12.25f },
            { "flag", true },
            { "missing", null },
            { "pad", mode == DeliveryMode.Spilled ? new string('m', 1800) : "s" },
        };

        return
        [
            new Feature(utm.CreatePoint(new CoordinateZM(500001.25, 4649776.5, 210.75, 42.125)), attributes),
            new Feature(
                utm.CreateLineString([new CoordinateM(500010, 4649780, 1.5), new CoordinateM(500020, 4649790, 9.75)]),
                new AttributesTable { { "label", "route-m" }, { "exact_dec", 0.00000001m } }),
            new Feature(
                utm.CreatePolygon([
                    new CoordinateZ(500000, 4649700, 10),
                    new CoordinateZ(500100, 4649700, 12),
                    new CoordinateZ(500100, 4649800, 14),
                    new CoordinateZ(500000, 4649800, 11),
                    new CoordinateZ(500000, 4649700, 10),
                ]),
                new AttributesTable { { "label", "parcel-z" } }),
        ];
    }

    private static void AssertFidelityFeatures(List<IFeature> decoded)
    {
        decoded.Should().HaveCount(3);
        AssertPointZmAttributes(decoded[0]);

        decoded[1].Geometry.SRID.Should().Be(32633);
        var line = decoded[1].Geometry.Should().BeOfType<LineString>().Subject;
        line.CoordinateSequence.HasM.Should().BeTrue();
        line.CoordinateSequence.GetM(0).Should().Be(1.5);
        line.CoordinateSequence.GetM(1).Should().Be(9.75);
        decoded[1].Attributes.GetOptionalValue("exact_dec").Should().BeOfType<decimal>().And.Be(0.00000001m);

        decoded[2].Geometry.SRID.Should().Be(32633);
        decoded[2].Geometry.Coordinate.Z.Should().Be(10);
    }

    private static void AssertPointZmAttributes(IFeature point)
    {
        point.Geometry.SRID.Should().Be(32633);
        point.Geometry.Coordinate.X.Should().Be(500001.25);
        point.Geometry.Coordinate.Y.Should().Be(4649776.5);
        point.Geometry.Coordinate.Z.Should().Be(210.75);
        point.Geometry.Coordinate.M.Should().Be(42.125);
        point.Attributes.GetNames().Should().NotContain(n => n.StartsWith("__honua_", StringComparison.Ordinal));
        point.Attributes.GetOptionalValue("label").Should().Be("Kīlauea 日本");
        point.Attributes.GetOptionalValue("exact_dec").Should().BeOfType<decimal>().And.Be(12345678901234567890.12345678m);
        var utcDt = point.Attributes.GetOptionalValue("utc_dt").Should().BeOfType<DateTime>().Subject;
        utcDt.Should().Be(new DateTime(2026, 6, 15, 14, 30, 45, DateTimeKind.Utc));
        utcDt.Kind.Should().Be(DateTimeKind.Utc);
        point.Attributes.GetOptionalValue("off_dto").Should().BeOfType<DateTimeOffset>()
            .And.Be(new DateTimeOffset(2026, 6, 15, 16, 30, 45, TimeSpan.FromHours(2)));
        point.Attributes.GetOptionalValue("day").Should().BeOfType<DateOnly>().And.Be(new DateOnly(2026, 6, 15));
        point.Attributes.GetOptionalValue("clock").Should().BeOfType<TimeOnly>().And.Be(new TimeOnly(14, 30, 45, 123));
        point.Attributes.GetOptionalValue("uid").Should().BeOfType<Guid>().And.Be(Guid.Parse("7b8e1f0a-2c44-4d91-9e12-3f4a5b6c7d8e"));
        point.Attributes.GetOptionalValue("raw").Should().BeOfType<byte[]>().Which.Should().Equal([0xDE, 0xAD, 0xBE, 0xEF, 0x01]);
        point.Attributes.GetOptionalValue("big_u64").Should().BeOfType<ulong>().And.Be(18_000_000_000_000_000_123UL);
        point.Attributes.GetOptionalValue("flt").Should().BeOfType<float>().And.Be(12.25f);
        point.Attributes.GetOptionalValue("flag").Should().Be(true);
        point.Attributes.GetOptionalValue("missing").Should().BeNull();
    }

    [UnitTest]
    public async Task FeatureStream_SourceThroughReprojectAndFilterToWkbSink_PreservesZMAndSrid()
    {
        var store = new FileSystemGeoprocessingOutputObjectStore(Options.Create(_staging));
        var sourceRef = await PublishWgs84ZmSourceAsync(store);
        var dispatcher = CreateTransformDispatcher(store);

        var filteredRef = await RunTransformAsync(dispatcher, new TransformDispatchRequest(
            "zm-filter", "transform.attribute-filter",
            [("input", sourceRef), ("field", "keep"), ("op", "eq"), ("value", "true")]));
        var reprojectedRef = await RunTransformAsync(dispatcher, new TransformDispatchRequest(
            "zm-reproj", "transform.reproject",
            [("input", filteredRef), ("fromSrid", "4326"), ("toSrid", "3857")]));

        var finalFeatures = await ReadDurableFeaturesAsync(reprojectedRef, _records["zm-reproj"], store);
        finalFeatures.Should().ContainSingle();
        var geom = finalFeatures[0].Geometry;
        geom.SRID.Should().Be(3857);
        geom.Coordinate.Z.Should().Be(3055.25);
        geom.Coordinate.M.Should().Be(17.5);
        finalFeatures[0].Attributes.GetOptionalValue("amount").Should().BeOfType<decimal>().And.Be(98765432101234567890.05m);

        var wkbDecoded = new WKBReader().Read(SinkFeatureEncoder.WriteWkb(geom));
        wkbDecoded.Coordinate.Z.Should().Be(3055.25);
        wkbDecoded.Coordinate.M.Should().Be(17.5);
    }

    private async Task<string> PublishWgs84ZmSourceAsync(FileSystemGeoprocessingOutputObjectStore store)
    {
        var wgs84 = new GeometryFactory(new PrecisionModel(), 4326);
        var inputFeature = new Feature(
            wgs84.CreatePoint(new CoordinateZM(-156.3319, 20.7984, 3055.25, 17.5)),
            new AttributesTable { { "keep", true }, { "amount", 98765432101234567890.05m }, { "pad", new string('k', 1500) } });
        var prodJob = GeoprocessingJobTestHelper.CreateStepJob("zm-prod", "source.geojson");
        _records[prodJob.OperationId] = prodJob;
        var prodCtx = new ManagedFeatureStreamContext(
            Substitute.For<IJobExecutionContext>(),
            prodJob,
            new ManagedFeatureStreamServices { Store = store, Jobs = _jobs, Options = _staging });

        var published = await FeatureStreamPublisher.PublishAsync(
            new FeatureStreamPublishRequest
            {
                Features = FeatureStreamArtifact.ToAsync([inputFeature]),
                ProcessId = "source.geojson",
                InputCount = 1,
                OutputRootDirectory = _scratchRoot,
                OperationId = prodJob.OperationId,
                ExecutionContext = prodCtx,
            },
            CancellationToken.None);
        _records[prodJob.OperationId] = prodJob with { Status = ExecutionJobStatus.Succeeded, ArtifactReferences = [published.ArtifactReference] };
        return published.ArtifactReference;
    }

    private GeoprocessingDispatchJobExecutor CreateTransformDispatcher(FileSystemGeoprocessingOutputObjectStore store)
    {
        var execOpts = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        execOpts.CurrentValue.Returns(new GeoprocessingExecutorOptions { OutputRootDirectory = _scratchRoot });
        var stagingMonitor = Substitute.For<IOptionsMonitor<GeoprocessingOutputStagingOptions>>();
        stagingMonitor.CurrentValue.Returns(_staging);
        return new GeoprocessingDispatchJobExecutor(
            [new AttributeFilterTransformExecutor(execOpts), new ReprojectTransformExecutor(execOpts)],
            NullLogger<GeoprocessingDispatchJobExecutor>.Instance,
            new GeoprocessingDispatchDependencies
            {
                OutputStore = store,
                JobStore = _jobs,
                StagingOptions = stagingMonitor,
                ExecutorOptions = execOpts,
            });
    }

    private async Task<List<IFeature>> ReadDurableFeaturesAsync(
        string reference,
        ExecutionJobRecord job,
        FileSystemGeoprocessingOutputObjectStore store)
    {
        var features = new List<IFeature>();
        await foreach (var f in DurableFeatureStream.ReadAsync(reference, job, _jobs, store, _staging))
        {
            features.Add(f);
        }

        return features;
    }

    [UnitTest]
    public void DurableFeatureStream_LegacyV2DescriptorWithoutMetadataFields_StillParsesCleanly()
    {
        var legacyJson = """{"jobId":"j1","attempt":1,"objectKey":"gp/outputs/j1/a1/features/a.ndjson","storeReference":"s","provider":0,"count":5,"bytes":128,"sha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}""";
        var reference = DurableFeatureStream.Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(legacyJson));

        DurableFeatureStream.TryParse(reference, out var descriptor).Should().BeTrue();
        descriptor!.CrsState.Should().BeNull();
        descriptor.Srid.Should().BeNull();
        descriptor.HasZ.Should().BeNull();
        descriptor.HasM.Should().BeNull();
        descriptor.SchemaDigest.Should().BeNull();
    }

    [UnitTest]
    public void FeatureStreamMetadataAccumulator_SchemaDigestIsOrderIndependent()
    {
        var f1 = new Feature(null, new AttributesTable { { "b", 1L }, { "a", "x" } });
        var f2 = new Feature(null, new AttributesTable { { "a", "y" }, { "b", 2L } });

        var acc1 = new FeatureStreamMetadataAccumulator();
        acc1.Observe(f1);
        acc1.Observe(f2);

        var acc2 = new FeatureStreamMetadataAccumulator();
        acc2.Observe(f2);
        acc2.Observe(f1);

        acc1.BuildSummary().SchemaDigest.Should().Be(acc2.BuildSummary().SchemaDigest);
    }

    private sealed record TransformDispatchRequest(string JobId, string ProcessId, (string Name, string Value)[] Inputs);

    private async Task<string> RunTransformAsync(
        GeoprocessingDispatchJobExecutor dispatcher,
        TransformDispatchRequest request)
    {
        var job = GeoprocessingJobTestHelper.CreateStepJob(request.JobId, request.ProcessId, request.Inputs);
        _records[request.JobId] = job;
        string? published = null;
        var ctx = Substitute.For<IJobExecutionContext>();
        ctx.OperationId.Returns(request.JobId);
        ctx.When(c => c.PublishArtifactAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call =>
            {
                published = call.ArgAt<string>(0);
                _records[request.JobId] = job with { ArtifactReferences = [published] };
            });

        var result = await dispatcher.ExecuteAsync(job, ctx, CancellationToken.None);
        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        _records[request.JobId] = _records[request.JobId] with { Status = result.Status };
        return published!;
    }
}
