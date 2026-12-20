// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Protocols.GeoServices.UnitTests.Source;

public sealed class GeoServicesWave21AuditTests
{
    [UnitTheory]
    [InlineData("""{"xmin":"-Infinity","ymin":0,"xmax":10,"ymax":10}""")]
    [InlineData("""{"xmin":0,"ymin":"-Infinity","xmax":10,"ymax":10}""")]
    [InlineData("""{"xmin":0,"ymin":0,"xmax":"Infinity","ymax":10}""")]
    [InlineData("""{"xmin":"NaN","ymin":0,"xmax":10,"ymax":10}""")]
    [InlineData("""{"xmin":"-1e309","ymin":0,"xmax":10,"ymax":10}""")]
    public void ParseJsonExtent_NonFiniteStringOrdinates_ReturnsInvalid(string rawExtent)
    {
        var result = GeoServicesExportTilesExtentParser.ParseJsonExtent(rawExtent, fallbackSridValue: null);

        result.IsValid.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("""[["Infinity",0]]""")]
    [InlineData("""[["-Infinity",0]]""")]
    [InlineData("""[["1e309",0]]""")]
    [InlineData("""[["NaN",0]]""")]
    [InlineData("""[[0,"NaN"]]""")]
    public void ReadVertexList_NonFiniteStringOrdinates_ThrowsJsonException(string json)
    {
        var options = new JsonSerializerOptions { NumberHandling = JsonNumberHandling.AllowReadingFromString };
        var act = () => ReadVertices(json, options);

        act.Should().Throw<JsonException>();
    }

    [UnitTest]
    public void ReadVertexList_StringNaNForZ_RemainsAllowed()
    {
        var options = new JsonSerializerOptions { NumberHandling = JsonNumberHandling.AllowReadingFromString };

        var vertices = ReadVertices("""[[1,2,"NaN"]]""", options);

        vertices.Should().ContainSingle();
        double.IsNaN(vertices![0][2]).Should().BeTrue();
    }

    [UnitTest]
    public void WriteVertexList_InfinityOrdinate_WritesNullInsteadOfThrowing()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            GeoServicesVertexJson.WriteVertexList(writer, [[1.0, 2.0, double.PositiveInfinity, double.NegativeInfinity]]);
        }

        Encoding.UTF8.GetString(buffer.WrittenSpan).Should().Be("[[1,2,null,null]]");
    }

    [UnitTest]
    public async Task MultidimensionalInfoBuilder_ExtremeFiniteVerticalBounds_DoesNotEmitNaNOrInfinity()
    {
        var store = Substitute.For<IMultidimensionalCoverageStore>();
        var metadata = new MultidimensionalCoverageMetadata
        {
            Format = MultidimensionalCoverageFormat.NetCdf4,
            Srid = 4326,
            Extent = new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 },
            Resolution = (1.0, 1.0),
            Vertical = new VerticalExtent(-1e308, 1e308, StepCount: 3, Units: "m"),
            Variables =
            [
                new MultidimensionalCoverageVariable(
                    Name: "temperature",
                    DataType: "float32",
                    Dimensions: [new MultidimensionalCoverageDimension("z", 3)],
                    ChunkLayout: null,
                    Units: "K",
                    LongName: "Air Temperature",
                    StandardName: "air_temperature",
                    NoData: -9999)
            ]
        };
        var registration = new MultidimensionalCoverageRegistration
        {
            Id = 7,
            LayerId = 1,
            Name = "cube",
            Format = MultidimensionalCoverageFormat.NetCdf4,
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            ObjectKey = "cube.nc",
            Variables = Array.Empty<string>(),
            Metadata = metadata,
            MetadataScannedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow
        };
        store.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([registration]);

        var info = await new ImageServerMultidimensionalInfoBuilder(store).BuildAsync(1, CancellationToken.None);

        var values = info!.Variables.Single().Dimensions.Single().Values;
        values.Should().NotBeNull();
        values!.Should().OnlyContain(static v => double.IsFinite(v));
        values[0].Should().Be(-1e308);
        values[1].Should().Be(0.0);
        values[2].Should().Be(1e308);
    }

    [UnitTheory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void ClassifiedRendererToDouble_NonFiniteValues_ReturnsNull(object raw)
    {
        FeatureServerQueryHandler.ToDouble(raw).Should().BeNull();
    }

    [UnitTest]
    public void BuildEqualIntervalBreaks_ExtremeFiniteRange_ProducesFiniteBreaks()
    {
        var breaks = FeatureServerQueryHandler.BuildEqualIntervalBreaks(-1e308, 1e308, 4);

        breaks.Should().OnlyContain(static v => double.IsFinite(v));
        breaks[^1].Should().Be(1e308);
    }

    [UnitTest]
    public void BuildNaturalBreaks_LargeValuesCausingSquareOverflow_DoesNotThrow()
    {
        double[] values = [1e200, 2e200, 3e200, 4e200, 5e200];

        var act = () => FeatureServerQueryHandler.BuildNaturalBreaks(values, 3);

        act.Should().NotThrow().Which.Should().OnlyContain(static v => double.IsFinite(v));
    }

    [UnitTheory]
    [InlineData(long.MinValue)]
    [InlineData(long.MaxValue)]
    [InlineData(-62_135_596_800_001L)]
    [InlineData(253_402_300_800_000L)]
    public void TryBuildAttributeValue_OutOfRangeEpochDate_ReturnsFalseWithoutThrowing(long epoch)
    {
        var ok = ImageServerSoapEndpoints.TryBuildAttributeValue(
            epoch,
            "esriFieldTypeDate",
            "AcquisitionDate",
            out _,
            out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public void ToReplicaState_PreservesStorageLayerIds()
    {
        var now = DateTimeOffset.UtcNow;
        var record = new ReplicaRecord
        {
            ReplicaId = "rep-1",
            ReplicaName = "test",
            ServiceId = "svc",
            SyncModel = "perReplica",
            LayerIds = [0, 1],
            StorageLayerIds = [42, 99],
            CreatedAt = now,
            LastSyncTime = now,
            LastSyncGeneration = 3
        };

        var state = FeatureServerEndpoints.ToReplicaState(record);

        state.StorageLayerIds.Should().Equal(42, 99);
    }

    private static double[][]? ReadVertices(string json, JsonSerializerOptions options)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
        reader.Read();
        return GeoServicesVertexJson.ReadVertexList(ref reader, options);
    }
}
