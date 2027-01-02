// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Server.Features.Protocols.Zarr;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Zarr;

public sealed class ZarrEndpointsPreserveAxesTests
{
    private static readonly ZarrAxis LevelAxis = new("level", 3, [100d, 500d, 1000d], 100d, 1000d, "hPa");

    private static readonly TemporalExtent TwoStepTemporal = new(
        new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero),
        2);

    [UnitTest]
    public void PreserveDerivedAxes_KeepsMatchingLevelAxisAndDropsMismatchedOne()
    {
        var levelAxis = LevelAxis;
        var previous = Metadata(shape: [3, 2, 2], axes: [levelAxis]);
        var refreshedSame = Metadata(shape: [3, 2, 2], axes: []);
        var refreshedShrunk = Metadata(shape: [2, 2, 2], axes: []);

        var preserved = ZarrEndpoints.PreserveDerivedAxes(previous, refreshedSame);
        preserved.Axes.Should().ContainSingle().Which.Should().Be(levelAxis);

        var dropped = ZarrEndpoints.PreserveDerivedAxes(previous, refreshedShrunk);
        dropped.Axes.Should().BeNullOrEmpty();
    }

    [UnitTest]
    public void PreserveDerivedAxes_RawRefreshWithoutCrs_PreservesGeoreferencingDimensionsTemporalAndOrientation()
    {
        var levelAxis = LevelAxis;
        var temporal = TwoStepTemporal;
        var previous = EnrichedDerivedMetadata(levelAxis, temporal);
        var rawRefreshed = RawUngeoreferencedMetadata();

        var preserved = ZarrEndpoints.PreserveDerivedAxes(previous, rawRefreshed);

        preserved.Srid.Should().Be(4326);
        preserved.Extent.Should().Be(previous.Extent);
        preserved.SpatialXDimension.Should().Be("lon");
        preserved.SpatialYDimension.Should().Be("lat");
        preserved.TemporalDimension.Should().Be("time");
        preserved.Temporal.Should().Be(temporal);
        preserved.YAxisAscending.Should().BeTrue();
        preserved.Axes.Should().ContainSingle().Which.Should().Be(levelAxis);

        var explicitRefreshed = rawRefreshed with
        {
            Srid = 3857,
            Extent = new RasterExtent { XMin = 0d, YMin = 0d, XMax = 100d, YMax = 100d, Srid = 3857 },
            YAxisAscending = false,
        };
        var withExplicitCrs = ZarrEndpoints.PreserveDerivedAxes(previous, explicitRefreshed);
        withExplicitCrs.Srid.Should().Be(3857);
        withExplicitCrs.Extent.Should().Be(explicitRefreshed.Extent);
        withExplicitCrs.YAxisAscending.Should().BeFalse();
    }

    [UnitTest]
    public void PreserveDerivedAxes_RewrittenSpatialShapeOrExplicitExtentOrRemovedTime_DoesNotCarryStaleFields()
    {
        var levelAxis = LevelAxis;
        var temporal = TwoStepTemporal;
        var previous = EnrichedDerivedMetadata(levelAxis, temporal);

        var resizedArray = new ZarrArrayMetadata(
            "temp", ZarrFormatVersion.V2, "temp", [2, 3, 200, 300], [2, 3, 200, 300],
            "<f4", "C", null, null, ["time", "level", "lat", "lon"], ZarrChunkKeyEncoding.V2);
        var resized = RawUngeoreferencedMetadata() with
        {
            Arrays = [resizedArray],
            Extent = new RasterExtent { XMin = 0d, YMin = 0d, XMax = 300d, YMax = 200d, Srid = 0 },
        };
        var afterResize = ZarrEndpoints.PreserveDerivedAxes(previous, resized);
        afterResize.Srid.Should().Be(0);
        afterResize.Extent.Should().Be(resized.Extent);
        afterResize.YAxisAscending.Should().BeFalse();

        var declaredExtent = new RasterExtent { XMin = -10d, YMin = -20d, XMax = 10d, YMax = 20d, Srid = 0 };
        var withDeclaredExtentNoCrs = RawUngeoreferencedMetadata() with { Extent = declaredExtent };
        var afterDeclaredExtent = ZarrEndpoints.PreserveDerivedAxes(previous, withDeclaredExtentNoCrs);
        afterDeclaredExtent.Srid.Should().Be(0);
        afterDeclaredExtent.Extent.Should().Be(declaredExtent);

        var noTimeArray = new ZarrArrayMetadata(
            "temp", ZarrFormatVersion.V2, "temp", [3, 2, 2], [3, 2, 2],
            "<f4", "C", null, null, ["level", "lat", "lon"], ZarrChunkKeyEncoding.V2);
        var withoutTime = RawUngeoreferencedMetadata() with { Arrays = [noTimeArray] };
        var afterRemovingTime = ZarrEndpoints.PreserveDerivedAxes(previous, withoutTime);
        afterRemovingTime.TemporalDimension.Should().BeNull();
        afterRemovingTime.Temporal.Should().BeNull();
    }

    [UnitTest]
    public void PreserveDerivedAxes_OrdinaryStoreRewrittenAtSameShape_FollowsRefreshedFiles()
    {
        var previous = EnrichedDerivedMetadata(LevelAxis, TwoStepTemporal) with { EnrichedFromSource = false };
        var irregularLatitude = RawUngeoreferencedMetadata();
        var irregularTime = RawUngeoreferencedMetadata() with
        {
            Srid = 4326,
            Extent = previous.Extent,
            SpatialXDimension = "lon",
            SpatialYDimension = "lat",
            TemporalDimension = "time",
        };

        var afterIrregularLatitude = ZarrEndpoints.PreserveDerivedAxes(previous, irregularLatitude);
        afterIrregularLatitude.Srid.Should().Be(0);
        afterIrregularLatitude.Extent.Should().Be(irregularLatitude.Extent);
        afterIrregularLatitude.Temporal.Should().BeNull();

        var afterIrregularTime = ZarrEndpoints.PreserveDerivedAxes(previous, irregularTime);
        afterIrregularTime.TemporalDimension.Should().Be("time");
        afterIrregularTime.Temporal.Should().BeNull();
    }

    [UnitTest]
    public void PreserveDerivedAxes_EnrichedStoreFilesResolveUnusableTimeAxis_DoesNotRestoreSourceTime()
    {
        var previous = EnrichedDerivedMetadata(LevelAxis, TwoStepTemporal);
        var irregularTime = RawUngeoreferencedMetadata() with { TemporalDimension = "time" };

        var refreshed = ZarrEndpoints.PreserveDerivedAxes(previous, irregularTime);

        refreshed.Temporal.Should().BeNull();
        refreshed.Srid.Should().Be(4326);
        refreshed.EnrichedFromSource.Should().BeTrue();
    }

    [UnitTest]
    public void PreserveDerivedAxes_FallbackExtentSizedFromNonPrimaryFirstArray_PreservesGeoreferencing()
    {
        var previous = EnrichedDerivedMetadata(LevelAxis, TwoStepTemporal);
        var raw = RawUngeoreferencedMetadata();
        var bounds = new ZarrArrayMetadata(
            "lat_bnds", ZarrFormatVersion.V2, "lat_bnds", [7, 5], [7, 5],
            "<f8", "C", null, null, ["lat_edge", "bnds"], ZarrChunkKeyEncoding.V2);
        var boundsFirst = raw with
        {
            Arrays = [bounds, .. raw.Arrays],
            Extent = new RasterExtent { XMin = 0d, YMin = 0d, XMax = 5d, YMax = 7d, Srid = 0 },
        };

        var refreshed = ZarrEndpoints.PreserveDerivedAxes(previous, boundsFirst);

        refreshed.Srid.Should().Be(4326);
        refreshed.Extent.Should().Be(previous.Extent);
    }

    [UnitTest]
    public async Task RescanAsync_FailedRefreshAfterRootChangeFollowedByRetry_RetainsDerivedAxesAndGeoreferencing()
    {
        var store = new InMemoryZarrStore();
        var levelAxis = LevelAxis;
        var temporal = TwoStepTemporal;
        var enriched = EnrichedDerivedMetadata(levelAxis, temporal);
        var seeded = await RegisterSeededDerivedStoreAsync(store, enriched);

        var failingReader = CreateDerivedCubeReader("\"arr-v2\"", new TimeoutException("Transient storage timeout."));
        Func<Task> failingRefresh = () => ZarrEndpoints.RescanAsync(CreateScan(seeded, failingReader, store), CancellationToken.None);
        await failingRefresh.Should().ThrowAsync<TimeoutException>();

        var afterFailure = await store.GetAsync(seeded.Id);
        afterFailure!.Metadata.Should().BeNull();

        var retried = await ZarrEndpoints.RescanAsync(
            CreateScan(afterFailure, CreateDerivedCubeReader("\"arr-v2\""), store),
            CancellationToken.None);

        AssertDerivedMetadataPreserved(retried.Metadata, enriched, levelAxis);
    }

    [UnitTheory]
    [InlineData(0d, 48d, "2026-01-03T00:00:00Z")]
    [InlineData(48d, 0d, null)]
    public async Task RescanAsync_EnrichedStoreWithoutCrsRewritesItsTimeAxis_NeverServesTheEarlierTimes(
        double firstHour, double secondHour, string? expectedEnd)
    {
        var store = new InMemoryZarrStore();
        var enriched = EnrichedDerivedMetadata(LevelAxis, TwoStepTemporal);
        var seeded = await RegisterSeededDerivedStoreAsync(store, enriched);
        var reader = CreateDerivedCubeReader("\"arr-v2\"", coordinates:
        [
            new("time", [firstHour, secondHour]) { Units = "hours since 2026-01-01 00:00:00" },
            new("lat", [-45d, 45d]),
            new("lon", [-90d, 90d]),
        ]);

        var rescanned = await ZarrEndpoints.RescanAsync(CreateScan(seeded, reader, store), CancellationToken.None);

        rescanned.Metadata!.Srid.Should().Be(4326);
        rescanned.Metadata.TemporalDimension.Should().Be("time");
        (rescanned.Metadata.Temporal?.End).Should().Be(
            expectedEnd is null ? null : DateTimeOffset.Parse(expectedEnd, CultureInfo.InvariantCulture));
        rescanned.Metadata.Temporal.Should().NotBe(TwoStepTemporal);
    }

    [UnitTest]
    public void PreserveDerivedAxes_ReaderSkippedAHeldTimeAxis_DoesNotRestoreSourceTime()
    {
        var previous = EnrichedDerivedMetadata(LevelAxis, TwoStepTemporal);
        var raw = RawUngeoreferencedMetadata();
        var timeArray = new ZarrArrayMetadata(
            "time", ZarrFormatVersion.V3, "time", [2], [2], "float64", "C", null, null, ["time"], ZarrChunkKeyEncoding.V2);

        var refreshed = ZarrEndpoints.PreserveDerivedAxes(previous, raw with { Arrays = [.. raw.Arrays, timeArray] });

        refreshed.Temporal.Should().BeNull();
        refreshed.Srid.Should().Be(4326);
    }

    private static async Task<ZarrRegistration> RegisterSeededDerivedStoreAsync(
        InMemoryZarrStore store,
        ZarrStoreMetadata enriched)
    {
        var created = await store.RegisterAsync(new ZarrRegistrationRequest
        {
            LayerId = 1,
            Name = "derived-netcdf",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            RootPath = "derived/cube",
        });
        await store.InvalidateMetadataIfRootVersionChangedAsync(new ZarrRootVersionChange(created.Id, null, "v1"));
        await store.UpdateMetadataAsync(new ZarrMetadataUpdate(created.Id, enriched, "v1"));
        return (await store.GetAsync(created.Id))!;
    }

    private static void AssertDerivedMetadataPreserved(
        ZarrStoreMetadata? actual,
        ZarrStoreMetadata expected,
        ZarrAxis expectedLevelAxis)
    {
        actual.Should().NotBeNull();
        actual!.Axes.Should().ContainSingle().Which.Should().Be(expectedLevelAxis);
        actual.Srid.Should().Be(expected.Srid);
        actual.Extent.Should().Be(expected.Extent);
        actual.SpatialXDimension.Should().Be(expected.SpatialXDimension);
        actual.SpatialYDimension.Should().Be(expected.SpatialYDimension);
        actual.TemporalDimension.Should().Be(expected.TemporalDimension);
        actual.Temporal.Should().Be(expected.Temporal);
        actual.YAxisAscending.Should().Be(expected.YAxisAscending);
    }

    private static ZarrEndpoints.ZarrRefreshScan CreateScan(
        ZarrRegistration registration,
        ICloudRangeReader reader,
        InMemoryZarrStore store) => new()
        {
            Registration = registration,
            Reader = reader,
            Store = store,
            Extractor = new ZarrMetadataExtractor(),
            Logger = NullLogger<ZarrEndpointsLog>.Instance,
        };

    private static ZarrStoreMetadata EnrichedDerivedMetadata(ZarrAxis levelAxis, TemporalExtent temporal)
    {
        var array = new ZarrArrayMetadata(
            "temp", ZarrFormatVersion.V2, "temp", [2, 3, 2, 2], [2, 3, 2, 2],
            "<f4", "C", null, null, ["time", "level", "lat", "lon"], ZarrChunkKeyEncoding.V2);
        return new ZarrStoreMetadata(
            ZarrFormatVersion.V2,
            4326,
            new RasterExtent { XMin = -180d, YMin = -90d, XMax = 180d, YMax = 90d, Srid = 4326 },
            [array],
            PrimaryVariable: "temp",
            SpatialXDimension: "lon",
            SpatialYDimension: "lat",
            TemporalDimension: "time",
            Temporal: temporal,
            Axes: [levelAxis],
            YAxisAscending: true)
        {
            EnrichedFromSource = true,
        };
    }

    private static ZarrStoreMetadata RawUngeoreferencedMetadata()
    {
        var array = new ZarrArrayMetadata(
            "temp", ZarrFormatVersion.V2, "temp", [2, 3, 2, 2], [2, 3, 2, 2],
            "<f4", "C", null, null, ["time", "level", "lat", "lon"], ZarrChunkKeyEncoding.V2);
        return new ZarrStoreMetadata(
            ZarrFormatVersion.V2,
            0,
            new RasterExtent { XMin = 0d, YMin = 0d, XMax = 2d, YMax = 2d, Srid = 0 },
            [array],
            PrimaryVariable: "temp",
            SpatialXDimension: null,
            SpatialYDimension: null,
            TemporalDimension: null,
            Temporal: null,
            Axes: [],
            YAxisAscending: false);
    }

    private static ZarrStoreMetadata Metadata(int[] shape, ZarrAxis[] axes)
    {
        var array = new ZarrArrayMetadata(
            "temp",
            ZarrFormatVersion.V2,
            "temp",
            shape,
            shape,
            "<f4",
            "C",
            null,
            null,
            ["level", "lat", "lon"],
            ZarrChunkKeyEncoding.V2);
        return new ZarrStoreMetadata(
            ZarrFormatVersion.V2,
            4326,
            new RasterExtent { XMin = 0d, YMin = 0d, XMax = 2d, YMax = 2d, Srid = 4326 },
            [array],
            PrimaryVariable: "temp",
            SpatialXDimension: "lon",
            SpatialYDimension: "lat",
            TemporalDimension: null,
            Axes: axes);
    }

    private static ICloudRangeReader CreateDerivedCubeReader(
        string arrayETag, Exception? arrayReadFailure = null, CoordinateVariable[]? coordinates = null)
    {
        var objects = DerivedCubeObjects(arrayETag, coordinates ?? []);
        var reader = Substitute.For<ICloudRangeReader>();
        reader.Provider.Returns(CloudStorageProvider.AwsS3);
        reader.GetObjectSizeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => objects.TryGetValue(call.ArgAt<string>(1), out var entry)
                ? Task.FromResult((long)entry.Body.Length)
                : Task.FromException<long>(new FileNotFoundException(call.ArgAt<string>(1))));
        reader.GetObjectMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => objects.TryGetValue(call.ArgAt<string>(1), out var entry)
                ? Task.FromResult(new CloudObjectMetadata { SizeBytes = entry.Body.Length, ETag = entry.ETag })
                : Task.FromException<CloudObjectMetadata>(new FileNotFoundException(call.ArgAt<string>(1))));
        reader.ReadRangeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var key = call.ArgAt<string>(1);
                if (arrayReadFailure is not null && key.EndsWith("/temp/.zarray", StringComparison.Ordinal))
                {
                    return Task.FromException<byte[]>(arrayReadFailure);
                }

                return objects.TryGetValue(key, out var entry)
                    ? Task.FromResult(entry.Body)
                    : Task.FromException<byte[]>(new FileNotFoundException(key));
            });
        return reader;
    }

    private static Dictionary<string, (byte[] Body, string ETag)> DerivedCubeObjects(
        string arrayETag, CoordinateVariable[] coordinates)
    {
        var objects = new Dictionary<string, (byte[] Body, string ETag)>(StringComparer.Ordinal)
        {
            ["derived/cube/.zgroup"] = (Encoding.UTF8.GetBytes("""{"zarr_format":2}"""), "\"group\""),
            ["derived/cube/.zattrs"] = (Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                new { variables = (string[])["temp", .. coordinates.Select(coordinate => coordinate.Name)] })), "\"attrs\""),
            ["derived/cube/temp/.zarray"] = (Encoding.UTF8.GetBytes("""
                {"zarr_format":2,"shape":[2,3,2,2],"chunks":[2,3,2,2],"dtype":"<f4","compressor":null,"fill_value":null,"order":"C","filters":null}
                """), arrayETag),
            ["derived/cube/temp/.zattrs"] = (Encoding.UTF8.GetBytes("""{"_ARRAY_DIMENSIONS":["time","level","lat","lon"]}"""), "\"temp-attrs\""),
        };
        foreach (var coordinate in coordinates)
        {
            var path = $"derived/cube/{coordinate.Name}";
            objects[$"{path}/.zarray"] = (Encoding.UTF8.GetBytes(
                """{"zarr_format":2,"shape":[2],"chunks":[2],"dtype":"<f8","compressor":null,"fill_value":null,"order":"C","filters":null}"""), "\"coord\"");
            objects[$"{path}/.zattrs"] = (JsonSerializer.SerializeToUtf8Bytes(
                new { _ARRAY_DIMENSIONS = new[] { coordinate.Name }, units = coordinate.Units }), "\"coord-attrs\"");
            objects[$"{path}/0"] = ([.. coordinate.Values.SelectMany(BitConverter.GetBytes)], "\"coord-values\"");
        }

        return objects;
    }

    private sealed record CoordinateVariable(string Name, double[] Values)
    {
        public string? Units { get; init; }
    }
}
