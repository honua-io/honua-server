// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Progress;
using Honua.Infrastructure.Services;
using Honua.Io.Export;
using Honua.Io.Export.Writers;
using Honua.Plugins.Abstractions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;
using Feature = Honua.Core.Features.FeatureStore.Domain.Feature;

namespace Honua.Server.Tests.Features.Export.Writers;

[Protocol(TestProtocols.TestQuality)]
public sealed class GeoJsonExportWriterTests
{
    private const long InspectedOnEpochMilliseconds = 1_733_097_600_000;
    private static readonly GeometryFactory Factory = new(new PrecisionModel(), 4326);
    private static readonly WKBWriter WkbWriter3D = new(ByteOrder.LittleEndian, false, true, true);

    [UnitTest]
    [Operation(Operations.Export)]
    public void GeoJsonOutputFormat_DeclaresStandardMetadata()
    {
        GeoJsonOutputFormat.Instance.FormatId.Should().Be("geojson");
        GeoJsonOutputFormat.Instance.MediaType.Should().Be("application/geo+json");
        GeoJsonOutputFormat.Instance.FileExtension.Should().Be("geojson");
        BuiltInExportFormats.Resolve("geojson").Should().Be(BuiltInExportFormat.GeoJson);
        BuiltInExportFormats.Resolve("GeoJSON").Should().Be(BuiltInExportFormat.GeoJson);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task WriteAsync_EmptyStream_EmitsValidEmptyFeatureCollectionWithoutCrsMember()
    {
        var json = await ExportAsync([], [new ExportField("name", ExportFieldType.String, true)]);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        root.GetProperty("type").GetString().Should().Be("FeatureCollection");
        root.TryGetProperty("crs", out _).Should().BeFalse("RFC 7946 forbids the deprecated crs member");
        root.GetProperty("features").GetArrayLength().Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task WriteAsync_AllGeometryTypesAndNullAndEmpty_EmitsRfc7946GeoJson()
    {
        var json = await ExportAsync(BuildAllGeometryRows(), []);
        using var document = JsonDocument.Parse(json);
        var features = document.RootElement.GetProperty("features").EnumerateArray().ToArray();

        features.Should().HaveCount(12);
        AssertPointAndLineGeometries(features);
        AssertPolygonAndCompositeGeometries(features);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task WriteAsync_DatesDecimalsDirtyTextAndSpecialTypes_MatchExportRules()
    {
        var uid = Guid.Parse("11223344-5566-7788-99aa-bbccddeeff00");
        using var rawJsonDoc = JsonDocument.Parse("""{"nested":[1,true,"x"]}""");
        var row = BuildTypedRow(uid, rawJsonDoc.RootElement.Clone());

        var json = await ExportAsync([row], BuildTypedFields());
        using var document = JsonDocument.Parse(json);
        var props = document.RootElement.GetProperty("features")[0].GetProperty("properties");

        AssertTemporalAndNumericProperties(props);
        AssertTextAndSpecialProperties(props, uid);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task GeoJsonOutputFormat_FieldsTypedAsEndpointBuildsThem_WritesIsoDatesAndExactNumbers()
    {
        var context = new FeatureOutputFormatContext(
            "parcels", 0, "inspections",
            [
                new FeatureOutputField("inspected", nameof(ExportFieldType.DateTime), true),
                new FeatureOutputField("due", nameof(ExportFieldType.Date), true),
                new FeatureOutputField("amount", nameof(ExportFieldType.Double), true),
                new FeatureOutputField("mystery", "999", true)
            ], 4326);
        var row = Feature.Create(1, WkbWriter3D.Write(Factory.CreatePoint(new Coordinate(-155.08, 19.72))),
            ImmutableDictionary<string, object?>.Empty
                .Add("inspected", InspectedOnEpochMilliseconds)
                .Add("due", InspectedOnEpochMilliseconds)
                .Add("amount", "-12.50")
                .Add("mystery", "1234.5"));

        await using var output = new MemoryStream();
        (await GeoJsonOutputFormat.Instance.WriteAsync(ToAsyncEnumerable([row]), context, output, CancellationToken.None))
            .Should().Be(1);

        using var document = JsonDocument.Parse(output.ToArray());
        var props = document.RootElement.GetProperty("features")[0].GetProperty("properties");
        props.GetProperty("inspected").GetString().Should().Be("2024-12-02T00:00:00.0000000Z");
        props.GetProperty("due").GetString().Should().Be("2024-12-02");
        props.GetProperty("amount").ValueKind.Should().Be(JsonValueKind.Number);
        props.GetProperty("amount").GetRawText().Should().Be("-12.50");
        props.GetProperty("mystery").ValueKind.Should().Be(JsonValueKind.String);
        props.GetProperty("mystery").GetString().Should().Be("1234.5");
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task WriteAsync_RoundTripsThroughStreamingGeoJsonReader_AcrossFlushBoundaries()
    {
        var fields = new[]
        {
            new ExportField("name", ExportFieldType.String, true),
            new ExportField("seq", ExportFieldType.Integer, false),
            new ExportField("ratio", ExportFieldType.Double, true)
        };
        var rows = Enumerable.Range(1, 80)
            .Select(i => Feature.Create(i, WkbWriter3D.Write(Factory.CreatePoint(new Coordinate(-155.0 + i * 0.01, 19.7 + i * 0.01))),
                ImmutableDictionary<string, object?>.Empty.Add("name", $"Feature {i}").Add("seq", i).Add("ratio", i * 0.5)))
            .ToArray();

        await using var output = new MemoryStream();
        (await GeoJsonExportWriter.WriteAsync(new GeoJsonExportWriteRequest(output, ToAsyncEnumerable(rows), fields), CancellationToken.None))
            .Should().Be(rows.Length);

        output.Position = 0;
        var readBack = await ReadAllAsync(output);
        readBack.Should().HaveCount(rows.Length);
        readBack[0].Attributes["name"].Should().Be("Feature 1");
        readBack[79].Attributes["name"].Should().Be("Feature 80");
        readBack[79].Geometry.Coordinate.X.Should().BeApproximately(-155.0 + 0.80, 1e-9);
        readBack[79].Geometry.Coordinate.Y.Should().BeApproximately(19.7 + 0.80, 1e-9);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportJobExecutor_GeoJsonFormat_UploadsGeoJsonArtifactAndCleansScratch()
    {
        var harness = await ExecuteGeoJsonJobAsync(outputSrid: 4326);

        harness.Result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        harness.UploadedFileName.Should().EndWith(".geojson");
        harness.UploadedContentType.Should().Be("application/geo+json");
        harness.UploadedMetadata.Should().Contain("content-crs", "<http://www.opengis.net/def/crs/OGC/1.3/CRS84>");
        Directory.Exists(harness.ScratchDirectory!).Should().BeFalse();
        harness.Progress!.Status.Should().Be(OperationStatus.Completed);
        harness.Progress.ProcessedFeatures.Should().Be(1);
        harness.Progress.ArtifactFileId.Should().Be("geojson-artifact");

        using var document = JsonDocument.Parse(harness.UploadedBytes);
        var feature = document.RootElement.GetProperty("features")[0];
        feature.GetProperty("id").GetInt64().Should().Be(7);
        feature.GetProperty("properties").GetProperty("name").GetString().Should().Be("SF");
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportJobExecutor_GeoJsonNonWgs84_FailsWithoutUploadingArtifact()
    {
        var harness = await ExecuteGeoJsonJobAsync(outputSrid: 3857);

        harness.Result.Status.Should().Be(ExecutionJobStatus.Failed);
        harness.Result.IsRetryable.Should().BeFalse();
        harness.Result.ErrorMessage.Should().Be(ExportJobExecutor.GeoJsonCrsUnsupportedMessage);
        harness.UploadedFileName.Should().BeNull();
    }

    private sealed record GeoJsonJobRun(
        JobExecutionResult Result,
        ExportProgress? Progress,
        string? UploadedFileName,
        string? UploadedContentType,
        ImmutableDictionary<string, string>? UploadedMetadata,
        string? ScratchDirectory,
        byte[] UploadedBytes);

    private static async Task<GeoJsonJobRun> ExecuteGeoJsonJobAsync(int outputSrid)
    {
        var capture = new UploadCapture();
        await using var provider = BuildGeoJsonJobServices(capture);
        var progressStore = new ComparingInMemoryProgressStore();
        var job = CreateGeoJsonJob(outputSrid);
        var record = await StartGeoJsonJobRecordAsync(progressStore, job);

        var executor = new ExportJobExecutor(progressStore, provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<ExportJobExecutor>.Instance);
        var context = Substitute.For<IJobExecutionContext>();
        context.TryPublishArtifactAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);
        var progress = await progressStore.GetProgressAsync<ExportProgress>(job.JobId);
        return new GeoJsonJobRun(result, progress, capture.FileName, capture.ContentType, capture.Metadata, capture.ScratchDir, capture.Bytes.ToArray());
    }

    private sealed class UploadCapture
    {
        public string? FileName { get; set; }
        public string? ContentType { get; set; }
        public ImmutableDictionary<string, string>? Metadata { get; set; }
        public string? ScratchDir { get; set; }
        public MemoryStream Bytes { get; } = new();
    }

    private static ServiceProvider BuildGeoJsonJobServices(UploadCapture capture)
    {
        var storage = Substitute.For<ICloudFileStorage>();
        storage.UploadAsync(Arg.Any<FileUploadRequest>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var req = call.Arg<FileUploadRequest>();
            capture.FileName = req.FileName;
            capture.ContentType = req.ContentType;
            capture.Metadata = req.Metadata;
            capture.ScratchDir = Path.GetDirectoryName(((FileStream)req.Content).Name);
            await req.Content.CopyToAsync(capture.Bytes);
            return ExportJobTestData.Uploaded("geojson-artifact", req.ContentType);
        });
        var store = Substitute.For<IStreamingFeatureStore>();
        store.StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(ToAsyncEnumerable([
                Feature.Create(7, WkbWriter3D.Write(Factory.CreatePoint(new Coordinate(-122.4, 37.7))),
                    ImmutableDictionary<string, object?>.Empty.Add("name", "SF"))
            ]));
        return new ServiceCollection()
            .AddSingleton(storage)
            .AddSingleton(store)
            .AddSingleton<ICrsRegistry>(new ExportJobTestData.NullCrsRegistry())
            .BuildServiceProvider();
    }

    private static ExportJob CreateGeoJsonJob(int outputSrid)
        => ExportJobTestData.CreateJob(Guid.NewGuid().ToString("N")) with
        {
            Format = "geojson",
            GeometryType = ExportGeometryType.Point,
            Fields = [new ExportField("name", ExportFieldType.String, true)],
            OutputSrid = outputSrid,
            TotalFeatures = 1
        };

    private static async Task<ExecutionJobRecord> StartGeoJsonJobRecordAsync(
        ComparingInMemoryProgressStore progressStore,
        ExportJob job)
    {
        var jobStore = new InMemoryExecutionJobStore();
        await new ExportJobService(progressStore, NullLogger<ExportJobService>.Instance, jobStore, Substitute.For<IJobQueue>())
            .StartAsync(job);
        return (await jobStore.GetAsync(job.JobId))!;
    }

    private static Feature[] BuildAllGeometryRows()
    {
        var point = Factory.CreatePoint(new Coordinate(-155.08, 19.72));
        var line = Factory.CreateLineString([new Coordinate(0, 0), new Coordinate(1, 2)]);
        // Intentionally clockwise exterior ring and counter-clockwise hole (opposite of RFC 7946 §3.1.6).
        var cwExterior = Factory.CreateLinearRing([
            new Coordinate(0, 0), new Coordinate(0, 10), new Coordinate(10, 10), new Coordinate(10, 0), new Coordinate(0, 0)
        ]);
        var ccwHole = Factory.CreateLinearRing([
            new Coordinate(2, 2), new Coordinate(8, 2), new Coordinate(8, 8), new Coordinate(2, 8), new Coordinate(2, 2)
        ]);
        var polygon = Factory.CreatePolygon(cwExterior, [ccwHole]);

        return
        [
            Row(1, null),
            Row(2, WkbWriter3D.Write(point)),
            Row(3, WkbWriter3D.Write(Factory.CreatePoint(new CoordinateZ(-155.08, 19.72, 12.5)))),
            Row(4, WkbWriter3D.Write(Factory.CreatePoint())),
            Row(5, WkbWriter3D.Write(line)),
            Row(6, WkbWriter3D.Write(Factory.CreateLineString())),
            Row(7, WkbWriter3D.Write(polygon)),
            Row(8, WkbWriter3D.Write(Factory.CreatePolygon())),
            Row(9, WkbWriter3D.Write(Factory.CreateMultiPointFromCoords([new Coordinate(1, 2), new Coordinate(3, 4)]))),
            Row(10, WkbWriter3D.Write(Factory.CreateMultiLineString([line]))),
            Row(11, WkbWriter3D.Write(Factory.CreateMultiPolygon([polygon]))),
            Row(12, WkbWriter3D.Write(Factory.CreateGeometryCollection([point, line]))),
        ];
    }

    private static void AssertPointAndLineGeometries(JsonElement[] features)
    {
        features[0].GetProperty("id").GetInt64().Should().Be(1);
        features[0].GetProperty("geometry").ValueKind.Should().Be(JsonValueKind.Null);
        features[1].GetProperty("geometry").GetProperty("type").GetString().Should().Be("Point");
        features[1].GetProperty("geometry").GetProperty("coordinates").GetArrayLength().Should().Be(2);
        var coordsZ = features[2].GetProperty("geometry").GetProperty("coordinates");
        coordsZ.GetArrayLength().Should().Be(3);
        coordsZ[2].GetDouble().Should().Be(12.5);
        features[3].GetProperty("geometry").GetProperty("coordinates").GetArrayLength().Should().Be(0);
        features[4].GetProperty("geometry").GetProperty("type").GetString().Should().Be("LineString");
        features[5].GetProperty("geometry").GetProperty("coordinates").GetArrayLength().Should().Be(0);
    }

    private static void AssertPolygonAndCompositeGeometries(JsonElement[] features)
    {
        var polyCoords = features[6].GetProperty("geometry").GetProperty("coordinates");
        polyCoords.GetArrayLength().Should().Be(2);
        Orientation.IsCCW(ReadRing(polyCoords[0])).Should().BeTrue("RFC 7946 exterior rings must be CCW");
        Orientation.IsCCW(ReadRing(polyCoords[1])).Should().BeFalse("RFC 7946 interior rings must be CW");
        features[7].GetProperty("geometry").GetProperty("coordinates").GetArrayLength().Should().Be(0);
        features[8].GetProperty("geometry").GetProperty("type").GetString().Should().Be("MultiPoint");
        features[9].GetProperty("geometry").GetProperty("type").GetString().Should().Be("MultiLineString");
        features[10].GetProperty("geometry").GetProperty("type").GetString().Should().Be("MultiPolygon");
        features[11].GetProperty("geometry").GetProperty("type").GetString().Should().Be("GeometryCollection");
        features[11].GetProperty("geometry").GetProperty("geometries").GetArrayLength().Should().Be(2);
    }

    private static ExportField[] BuildTypedFields() =>
    [
        new ExportField("inspected", ExportFieldType.DateTime, true),
        new ExportField("due", ExportFieldType.Date, true),
        new ExportField("offset_ts", ExportFieldType.DateTime, true),
        new ExportField("exact_dec", ExportFieldType.Double, true),
        new ExportField("nan_val", ExportFieldType.Double, true),
        new ExportField("inf_val", ExportFieldType.Float, true),
        new ExportField("num_str", ExportFieldType.String, true),
        new ExportField("dirty", ExportFieldType.String, true),
        new ExportField("flag", ExportFieldType.Boolean, true),
        new ExportField("raw_json", ExportFieldType.Json, true),
        new ExportField("blob", ExportFieldType.Binary, true),
        new ExportField("uid", ExportFieldType.Uuid, true),
        new ExportField("tod", ExportFieldType.Time, true),
        new ExportField("missing", ExportFieldType.String, true),
        new ExportField("out_of_range", ExportFieldType.DateTime, true)
    ];

    private static Feature BuildTypedRow(Guid uid, JsonElement rawJson) => Feature.Create(
        42,
        WkbWriter3D.Write(Factory.CreatePoint(new Coordinate(1, 2))),
        ImmutableDictionary<string, object?>.Empty
            .Add("inspected", InspectedOnEpochMilliseconds)
            .Add("due", "2024-12-02T00:00:00Z")
            .Add("offset_ts", new DateTimeOffset(2026, 1, 15, 8, 30, 45, TimeSpan.FromHours(-8)))
            .Add("exact_dec", "12345678901234567890123456.7890123456")
            .Add("nan_val", double.NaN)
            .Add("inf_val", float.PositiveInfinity)
            .Add("num_str", "00123")
            .Add("dirty", "a\u0000b\uD800c\uD83D\uDE00d")
            .Add("flag", true)
            .Add("raw_json", rawJson)
            .Add("blob", new byte[] { 1, 2, 3 })
            .Add("uid", uid)
            .Add("tod", new TimeSpan(9, 15, 30))
            .Add("missing", DBNull.Value)
            .Add("out_of_range", long.MaxValue));

    private static void AssertTemporalAndNumericProperties(JsonElement props)
    {
        props.GetProperty("inspected").GetString().Should().Be("2024-12-02T00:00:00.0000000Z");
        props.GetProperty("due").GetString().Should().Be("2024-12-02");
        props.GetProperty("offset_ts").GetString().Should().Be("2026-01-15T08:30:45.0000000-08:00");
        props.GetProperty("exact_dec").ValueKind.Should().Be(JsonValueKind.Number);
        props.GetProperty("exact_dec").GetRawText().Should().Be("12345678901234567890123456.7890123456");
        props.GetProperty("nan_val").ValueKind.Should().Be(JsonValueKind.Null);
        props.GetProperty("inf_val").ValueKind.Should().Be(JsonValueKind.Null);
        props.GetProperty("num_str").GetString().Should().Be("00123");
        props.GetProperty("out_of_range").GetInt64().Should().Be(long.MaxValue);
    }

    private static void AssertTextAndSpecialProperties(JsonElement props, Guid uid)
    {
        props.GetProperty("dirty").GetString().Should().Be("a\u0000b\uFFFDc\uD83D\uDE00d");
        props.GetProperty("flag").GetBoolean().Should().BeTrue();
        props.GetProperty("raw_json").GetProperty("nested")[0].GetInt32().Should().Be(1);
        props.GetProperty("blob").GetString().Should().Be(Convert.ToBase64String([1, 2, 3]));
        props.GetProperty("uid").GetString().Should().Be(uid.ToString());
        props.GetProperty("tod").GetString().Should().Be("09:15:30");
        props.GetProperty("missing").ValueKind.Should().Be(JsonValueKind.Null);
    }

    private static async Task<List<NetTopologySuite.Features.IFeature>> ReadAllAsync(Stream stream)
    {
        var readBack = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var feature in new StreamingGeoJsonReader().ReadFeaturesAsync(stream, CancellationToken.None))
        {
            readBack.Add(feature);
        }

        return readBack;
    }

    private static Coordinate[] ReadRing(JsonElement ring)
        => ring.EnumerateArray().Select(coord => new Coordinate(coord[0].GetDouble(), coord[1].GetDouble())).ToArray();

    private static Feature Row(long id, byte[]? wkb)
        => Feature.Create(id, wkb, ImmutableDictionary<string, object?>.Empty);

    private static async Task<string> ExportAsync(Feature[] rows, ExportField[] fields)
    {
        await using var output = new MemoryStream();
        (await GeoJsonExportWriter.WriteAsync(new GeoJsonExportWriteRequest(output, ToAsyncEnumerable(rows), fields), CancellationToken.None))
            .Should().Be(rows.Length);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static async IAsyncEnumerable<Feature> ToAsyncEnumerable(Feature[] rows)
    {
        foreach (var row in rows)
        {
            yield return row;
        }

        await Task.CompletedTask;
    }
}
