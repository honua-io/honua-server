// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Protocols.GeoServices.UnitTests.Source.FeatureServer.Services;

[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Query)]
public sealed class FeatureServerRawPointEncodingTests
{
    private static readonly FeatureQuery PointQuery = new() { OutputSrid = 4326 };

    private static readonly MetadataV2Object Points = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-points", Name = "points" },
        Spatial = new MetadataV2ObjectSpatial
        {
            GeometryType = MetadataV2GeometryType.Point,
            SpatialReference = MetadataV2SpatialReference.Wgs84
        },
        SchemaFields =
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false },
            new MetadataV2Field { Name = "n", Type = MetadataV2FieldType.Double },
            new MetadataV2Field { Name = "label", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "created_at", Type = MetadataV2FieldType.DateTime },
            new MetadataV2Field { Name = "updated_at", Type = MetadataV2FieldType.TimestampOffset }
        ]
    };

    [UnitTest]
    public void CreateRawGeoServicesPointPayload_WarmPage_DoesNotAllocateAnotherResponseArray()
    {
        var page = Page("""{"n":-17.59,"label":"sample"}""");
        var length = Encode(page).Length;
        length.Should().BeGreaterThan(64 * 1024);
        var bytes = Math.Min(AllocatedBytes(page), AllocatedBytes(page));
        bytes.Should().BeLessThan(length / 2);
    }

    [UnitTheory]
    [InlineData("""{"n":-17.59,"label":"sample"}""")]
    [InlineData("""{"n":true,"label":false}""")]
    [InlineData("""{"label":"a\nb\u0026c"}""")]
    [InlineData("""{"label":[42,{"k":true}]}""")]
    [InlineData("""{"created_at":1000,"updated_at":2000}""")]
    [InlineData("""{"created_at":"1970-01-01T00:00:01Z","updated_at":"1970-01-01T00:00:02+00:00"}""")]
    public void CreateRawGeoServicesPointPayload_RepeatedRows_AvoidsPerRowAllocations(string json)
    {
        var features = Page(json);
        var control = Page(new string(' ', json.Length));
        _ = Encode(features);
        _ = Encode(control);

        var withoutAttributes = AllocatedBytes(control);
        var withAttributes = AllocatedBytes(features);

        // Equal input lengths reserve the same payload buffer. Allow one page of scratch space.
        (withAttributes - withoutAttributes).Should().BeLessThan(16 * 1024);
    }

    [UnitTest]
    public void CreateRawGeoServicesPointPayload_DateFields_NormalizesEpochsAndPreservesInvalidValues()
    {
        const string json = """
            {"created_at":"1970-01-01T00:00:01Z","updated_at":"1970-01-01T01:00:02\u002B01:00",
             "created_at":-0,"updated_at":1.25e+02,"created_at":"not<valid","updated_at":"00007"}
            """;
        const string expected = """
            {"created_at":1000,"updated_at":2000,"created_at":0,"updated_at":1.25e+02,"created_at":"not\u003Cvalid","updated_at":7,"objectid":37}
            """;
        using var payload = JsonDocument.Parse(Encode(Page(json)));
        payload.RootElement.GetProperty("features")[999].GetProperty("attributes").GetRawText().Should().Be(expected);
    }

    [UnitTheory]
    [InlineData("1969-12-31T23:59:59Z", -1000L)]
    [InlineData("1970-01-01T00:00:00+00:00", 0L)]
    [InlineData("1970-01-01T05:30:01+05:30", 1000L)]
    [InlineData("1969-12-31T16:00:02-08:00", 2000L)]
    [InlineData("2038-01-19T03:14:08Z", 2147483648000L)]
    [InlineData("1970-01-01T00:00:01.99999999Z", null)]
    [InlineData("1970-01-01T00:00:01.9999Z", null)]
    [InlineData("1970-01-01T00:00:01", null)]
    [InlineData("1970-01-01T00:00:01.12345", null)]
    [InlineData("1970-01-01 00:00:01Z", null)]
    [InlineData("1970-01-01", null)]
    [InlineData("1970-02-30T00:00:00Z", null)]
    [InlineData("1970-01-01T00:00:01+15:00", null)]
    [InlineData(@"1970-01-01T00:00:01\u005A", null)]
    public void CreateRawGeoServicesPointPayload_TimestampStrings_MatchSharedEpochConversion(
        string raw, long? wholeSecondEpoch)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes($"\"{raw}\""));
        reader.Read();
        RawPointAttributeWriter.ReadWholeSecondEpoch(ref reader).Should().Be(wholeSecondEpoch);

        var text = reader.GetString();
        object? value = GeoServicesFieldConventions.TryParseDateStringToEpochMilliseconds(text, out var epoch) ? epoch : text;
        var expected = JsonSerializer.Serialize(value, FeatureServerJsonContext.Default.Object);
        var row = $$"""{"created_at":"{{raw}}","updated_at":"{{raw}}"}""";
        var page = PagedQueryResult<RawGeoServicesFeature>.Create([RawGeoServicesFeature.Create(1, row, 1.5, 2.5)]);
        using var payload = JsonDocument.Parse(Encode(page));
        payload.RootElement.GetProperty("features")[0].GetProperty("attributes").GetRawText()
            .Should().Be($$"""{"created_at":{{expected}},"updated_at":{{expected}},"objectid":1}""");
    }

    [UnitTest]
    public void CreateRawGeoServicesPointPayload_RepeatedEscapedAndDuplicateKeys_PreservesExactJson()
    {
        const string json = """
            {"label":"a<&é","LABEL":"\u003C\"\uD83D\uDE03","n":-0.000E+17,"N":1234567890123456789012,
             "extra":[{"n":3}],"l\u0061bel":null,"__hidden":true,"objectID":7,"n":false,"n":true}
            """;
        const string expected = """
            {"label":"a\u003C\u0026\u00E9","LABEL":"\u003C\u0022\uD83D\uDE03","n":-0.000E+17,"N":1234567890123456789012,"label":null,"n":0,"n":1,"objectid":37}
            """;
        using var payload = JsonDocument.Parse(Encode(Page(json)));
        payload.RootElement.GetProperty("features")[999].GetProperty("attributes").GetRawText().Should().Be(expected);
    }

    [UnitTest]
    public void CreateRawGeoServicesPointPayload_StructuredValues_PreservesOriginalTextAsStrings()
    {
        const string json = """
            {"label": [ 1, {"n":"é \u003c"} ], "created_at": { "time": -0.5e+7, "time": 1 }, "n": 7}
            """;
        using var source = JsonDocument.Parse(json);
        using var payload = JsonDocument.Parse(Encode(Page(json)));
        var attributes = payload.RootElement.GetProperty("features")[999].GetProperty("attributes");
        foreach (var name in new[] { "label", "created_at" })
        {
            var value = GeoServicesAttributeProjection.ToWireValue(source.RootElement.GetProperty(name));
            var expected = JsonSerializer.Serialize(value, FeatureServerJsonContext.Default.Object);
            attributes.GetProperty(name).GetRawText().Should().Be(expected);
        }

        attributes.GetProperty("n").GetInt32().Should().Be(7);
    }

    [UnitTest]
    public void CreateRawGeoServicesPointPayload_Utf8Attributes_MatchesStringBackedPayload()
    {
        const string json = """{"label":[{"name":"café \u003C"}],"n":true}""";
        var text = RawGeoServicesFeature.Create(1, json, 1.5, 2.5);
        var utf8 = text with { AttributesJson = null, Utf8Attributes = Encoding.UTF8.GetBytes(json) };

        var expected = Encode(PagedQueryResult<RawGeoServicesFeature>.Create([text]));
        var actual = Encode(PagedQueryResult<RawGeoServicesFeature>.Create([utf8]));

        actual.ToArray().Should().Equal(expected.ToArray());
    }

    [UnitTest]
    public void CreateRawGeoServicesPointPayload_InvalidUtf8InSelectedNestedValue_RejectsEntirePayload()
    {
        var bytes = """{"label":[{"name":"!"}]}"""u8.ToArray();
        bytes[Array.IndexOf(bytes, (byte)'!')] = 0xFF;
        var row = new RawGeoServicesFeature { Id = 1, Utf8Attributes = bytes, X = 1.5, Y = 2.5 };
        var page = PagedQueryResult<RawGeoServicesFeature>.Create([row]);

        var encode = () => Encode(page);

        encode.Should().Throw<InvalidOperationException>();
    }

    [UnitTheory]
    [InlineData("""{"label":[1,{"n":2]}""")]
    [InlineData("""{"n":1} true""")]
    [InlineData("""[{"n":3}""")]
    [InlineData("""{"extra":[1,{"n":2]}""")]
    [InlineData("""{"n":3""")]
    public void CreateRawGeoServicesPointPayload_InvalidRow_RejectsEntirePayload(string json)
    {
        var encode = () => Encode(Page(json));
        encode.Should().Throw<JsonException>();
    }

    [UnitTest]
    public void CreateRawGeoServicesPointPayload_VariedRows_PreservesPublicIdsAndFallsBackForNonScalars()
    {
        var longLabel = new string('a', 1024);
        var page = PagedQueryResult<RawGeoServicesFeature>.Create(
        [
            RawGeoServicesFeature.Create(1, " 9.87e+06 ", "[]", 1.5, 2.5),
            RawGeoServicesFeature.Create(2, "\"a\\u003c&\"", $$"""{"label":"{{longLabel}}\n\uD83D\uDE03"}""", 1.5, 2.5),
            RawGeoServicesFeature.Create(3, """{"id":4}""", """{"n":5}""", 1.5, 2.5)
        ]);

        using var payload = JsonDocument.Parse(Encode(page));
        var rows = payload.RootElement.GetProperty("features");
        rows[0].GetProperty("attributes").GetRawText().Should().Be("""{"objectid":9.87e+06}""");
        rows[1].GetProperty("attributes").GetProperty("label").GetString().Should().Be(longLabel + "\n\U0001F603");
        rows[1].GetProperty("attributes").GetProperty("objectid").GetRawText().Should().Be("\"a\\u003C\\u0026\"");
        rows[2].GetProperty("attributes").GetRawText().Should().Be("""{"n":5,"objectid":3}""");
    }

    [UnitTest]
    public void CreateRawGeoServicesPointPayload_InvalidPublicId_RejectsEntirePayload()
    {
        var page = PagedQueryResult<RawGeoServicesFeature>.Create(
            [RawGeoServicesFeature.Create(1, "17 []", "{}", 1.5, 2.5)]);
        var encode = () => Encode(page);
        encode.Should().Throw<JsonException>();
    }

    private static long AllocatedBytes(PagedQueryResult<RawGeoServicesFeature> page)
    {
        var start = GC.GetAllocatedBytesForCurrentThread();
        using var payload = FeatureServerQueryExecutor.CreateRawGeoServicesPointPayload(page, Points, PointQuery);
        return GC.GetAllocatedBytesForCurrentThread() - start;
    }

    private static PagedQueryResult<RawGeoServicesFeature> Page(string json)
        => PagedQueryResult<RawGeoServicesFeature>.Create(
            [.. Enumerable.Repeat(RawGeoServicesFeature.Create(37, json, 1.5, 2.5), 1000)]);

    private static ReadOnlyMemory<byte> Encode(PagedQueryResult<RawGeoServicesFeature> page)
    {
        using var payload = FeatureServerQueryExecutor.CreateRawGeoServicesPointPayload(page, Points, PointQuery);
        return payload.WrittenMemory.ToArray();
    }
}
