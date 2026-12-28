// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Geometries;
using Honua.FileStorage;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class VectorStreamingPipelineFaultMatrixTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "honua-pipeline-matrix-" + Guid.NewGuid().ToString("N"));
    private readonly GeoprocessingOutputStagingOptions _staging;
    private readonly Dictionary<string, ExecutionJobRecord> _records = new(StringComparer.Ordinal);
    private readonly IExecutionJobStore _jobs = Substitute.For<IExecutionJobStore>();

    public VectorStreamingPipelineFaultMatrixTests()
    {
        Directory.CreateDirectory(_root);
        var shared = Path.Join(_root, "shared-store");
        Directory.CreateDirectory(shared);
        _staging = GeoprocessingOutputStoreTestHelper.Attest(new GeoprocessingOutputStagingOptions
        {
            Enabled = true,
            LocalRootPath = shared,
            StoreReference = "matrix-store",
            MaxInlineArtifactBytes = 2048,
            ReadLeaseDuration = TimeSpan.FromMinutes(10),
            SweepGrace = TimeSpan.Zero,
            OrphanRetention = TimeSpan.Zero,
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

    private enum PipelineMode
    {
        Inline,
        Spilled,
    }

    private enum RowDisposition
    {
        Drop,
        Keep,
    }

    private sealed record PipelineRow
    {
        public required int Gid { get; init; }
        public required RowDisposition Disposition { get; init; }
        public required double Lon { get; init; }
        public required double Lat { get; init; }
        public required double Z { get; init; }
        public required double M { get; init; }
        public required decimal Value { get; init; }
    }

    private sealed record OraclePoint
    {
        public required double X { get; init; }
        public required double Y { get; init; }
        public required double Z { get; init; }
        public required double M { get; init; }
        public required decimal Value { get; init; }
    }

    [UnitTest]
    public Task ComposedPipeline_MatchesIndependentKnownAnswers_Inline()
        => RunComposedPipelineAsync(PipelineMode.Inline);

    [UnitTest]
    public Task ComposedPipeline_MatchesIndependentKnownAnswers_AcrossSpillWorkerLossRetryAndGc()
        => RunComposedPipelineAsync(PipelineMode.Spilled);

    private async Task RunComposedPipelineAsync(PipelineMode mode)
    {
        var rawRows = BuildPipelineRows();
        var expectedByGid = ComputeOracle(rawRows);
        var sourceFeatures = BuildSourceFeatures(rawRows, mode);

        var sourceRef = await RunOnWorkerAAsync(sourceFeatures, mode);
        var (reprojRef, workerCRoot) = await RunOnWorkerBWithLostAttemptAsync(sourceRef);
        var stagedSinkStream = await RunRetryAndSinkOnWorkerCAsync(workerCRoot, reprojRef);

        await AssertPipelineMatchesOracleAsync(stagedSinkStream, expectedByGid);
        if (mode == PipelineMode.Spilled)
        {
            await VerifyReadLeaseAndGcAsync(sourceRef);
        }
    }

    private static List<PipelineRow> BuildPipelineRows()
    {
        var rows = new List<PipelineRow>(24);
        for (var i = 0; i < 24; i++)
        {
            var gid = i % 12;
            rows.Add(new PipelineRow
            {
                Gid = gid,
                Disposition = gid % 2 == 0 ? RowDisposition.Keep : RowDisposition.Drop,
                Lon = -156.5 + (gid * 0.05),
                Lat = 20.6 + (gid * 0.03),
                Z = 100.0 + gid,
                M = 5.25 + (gid * 0.5),
                Value = 1000.0001m + gid,
            });
        }

        return rows;
    }

    private static Dictionary<int, OraclePoint> ComputeOracle(IEnumerable<PipelineRow> rows)
        => rows.Where(r => r.Disposition == RowDisposition.Keep).GroupBy(r => r.Gid).Select(g => g.First()).ToDictionary(
            r => r.Gid,
            r =>
            {
                var (mx, my) = CoordinateTransformer.TransformPoint(r.Lon, r.Lat, 4326, 3857);
                return new OraclePoint { X = mx, Y = my, Z = r.Z, M = r.M, Value = r.Value };
            });

    private static DagSourceFeature[] BuildSourceFeatures(IEnumerable<PipelineRow> rows, PipelineMode mode)
    {
        var wgs84 = new GeometryFactory(new PrecisionModel(), 4326);
        var pad = mode == PipelineMode.Spilled ? new string('d', 400) : "s";
        return rows.Select(r => new DagSourceFeature
        {
            GeometryGeoJson = $$"""{"type":"Point","coordinates":[{{r.Lon.ToString(CultureInfo.InvariantCulture)}},{{r.Lat.ToString(CultureInfo.InvariantCulture)}},{{r.Z.ToString(CultureInfo.InvariantCulture)}}]}""",
            GeometryEwkb = new GeometryWkbWriter { EmbedsSrid = true, WritesZ = true, WritesM = true }.Write(wgs84.CreatePoint(new CoordinateZM(r.Lon, r.Lat, r.Z, r.M))),
            Srid = 4326,
            Attributes = new Dictionary<string, object?> { ["gid"] = r.Gid, ["keep"] = r.Disposition == RowDisposition.Keep, ["val"] = r.Value, ["pad"] = pad },
        }).ToArray();
    }

    private async Task<string> RunOnWorkerAAsync(DagSourceFeature[] sourceFeatures, PipelineMode mode)
    {
        var workerARoot = Path.Join(_root, "worker-a");
        var sourceRef = await RunRemoteSourceAsync(workerARoot, sourceFeatures);
        if (mode == PipelineMode.Spilled)
        {
            DurableFeatureStream.TryParse(sourceRef, out _).Should().BeTrue();
        }

        if (Directory.Exists(workerARoot))
        {
            Directory.Delete(workerARoot, recursive: true);
        }

        return sourceRef;
    }

    private async Task<(string ReprojRef, string WorkerCRoot)> RunOnWorkerBWithLostAttemptAsync(string sourceRef)
    {
        var workerBRoot = Path.Join(_root, "worker-b");
        var filteredRef = await RunTransformAsync(new TransformRun
        {
            ScratchRoot = workerBRoot,
            JobId = "step-filter",
            ProcessId = "transform.attribute-filter",
            Inputs = [("input", sourceRef), ("field", "keep"), ("op", "eq"), ("value", "true")],
        });
        var reprojRef = await RunTransformAsync(new TransformRun
        {
            ScratchRoot = workerBRoot,
            JobId = "step-reproj",
            ProcessId = "transform.reproject",
            Inputs = [("input", filteredRef), ("fromSrid", "4326"), ("toSrid", "3857")],
        });

        using (var cancelCts = new CancellationTokenSource())
        {
            cancelCts.Cancel();
            await FluentActions.Awaiting(() => RunTransformAsync(new TransformRun
            {
                ScratchRoot = workerBRoot,
                JobId = "step-dedup-lost",
                ProcessId = "transform.dedup",
                Inputs = [("input", reprojRef), ("keys", "gid")],
                Ct = cancelCts.Token,
            })).Should().ThrowAsync<OperationCanceledException>();
        }

        if (Directory.Exists(workerBRoot))
        {
            Directory.EnumerateFiles(workerBRoot, "*", SearchOption.AllDirectories).Should().BeEmpty();
        }

        return (reprojRef, Path.Join(_root, "worker-c"));
    }

    private async Task<string> RunRetryAndSinkOnWorkerCAsync(string workerCRoot, string reprojRef)
    {
        var dedupRef = await RunTransformAsync(new TransformRun
        {
            ScratchRoot = workerCRoot,
            JobId = "step-dedup",
            ProcessId = "transform.dedup",
            Inputs = [("input", reprojRef), ("keys", "gid")],
        });
        var sinkArtifacts = await RunFileSinkAsync(new FileSinkRun
        {
            ScratchRoot = workerCRoot,
            JobId = "step-sink",
            InputRef = dedupRef,
            RelativePath = "final/output.geojson",
        });

        var stagedSinkStream = sinkArtifacts.SingleOrDefault(a => DurableFeatureStream.TryParse(a, out _));
        stagedSinkStream.Should().NotBeNull("durable file sink stages a verifiable stream artifact");
        return stagedSinkStream!;
    }

    private async Task AssertPipelineMatchesOracleAsync(string stagedSinkStream, Dictionary<int, OraclePoint> expectedByGid)
    {
        var verifyStore = NewStore();
        var actualFeatures = new List<IFeature>();
        await foreach (var f in DurableFeatureStream.ReadAsync(stagedSinkStream, _records["step-sink"], _jobs, verifyStore, _staging))
        {
            actualFeatures.Add(f);
        }

        actualFeatures.Should().HaveCount(expectedByGid.Count);
        foreach (var feature in actualFeatures)
        {
            var gid = Convert.ToInt32(feature.Attributes.GetOptionalValue("gid"), CultureInfo.InvariantCulture);
            expectedByGid.Should().ContainKey(gid);
            var expected = expectedByGid[gid];
            feature.Geometry.SRID.Should().Be(3857);
            feature.Geometry.Coordinate.X.Should().BeApproximately(expected.X, 1e-6);
            feature.Geometry.Coordinate.Y.Should().BeApproximately(expected.Y, 1e-6);
            feature.Geometry.Coordinate.Z.Should().Be(expected.Z);
            feature.Geometry.Coordinate.M.Should().Be(expected.M);
            feature.Attributes.GetOptionalValue("val").Should().BeOfType<decimal>().And.Be(expected.Value);
        }
    }

    private async Task VerifyReadLeaseAndGcAsync(string sourceRef)
    {
        DurableFeatureStream.TryParse(sourceRef, out var sourceDescriptor).Should().BeTrue();
        var sweeperStore = NewStore();
        var sweeper = new GeoprocessingOutputArtifactSweeper(
            sweeperStore, _jobs, Monitor(_staging), NullLogger<GeoprocessingOutputArtifactSweeper>.Instance);

        _records.Remove("step-source");
        (await sweeperStore.TryAcquireReadLeaseAsync(sourceDescriptor!.ObjectKey, TimeSpan.FromMinutes(10))).Should().BeTrue();
        (await sweeper.SweepOnceAsync(CancellationToken.None)).Deleted.Should().Be(0, "active read lease must block GC");

        var leasePath = Path.Join(_staging.LocalRootPath!, sourceDescriptor.ObjectKey + FileSystemGeoprocessingOutputObjectStore.ReadLeaseSuffix);
        await File.WriteAllTextAsync(leasePath, DateTimeOffset.UtcNow.AddMinutes(-1).UtcTicks.ToString(CultureInfo.InvariantCulture));
        (await sweeper.SweepOnceAsync(CancellationToken.None)).Deleted.Should().BeGreaterThanOrEqualTo(1, "expired lease allows GC");
        (await sweeperStore.GetInfoAsync(sourceDescriptor.ObjectKey)).Should().BeNull();
    }
}
