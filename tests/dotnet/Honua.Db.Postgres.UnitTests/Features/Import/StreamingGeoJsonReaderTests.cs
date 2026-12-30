// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Services;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed class StreamingGeoJsonReaderTests
{
    private const string FirstFeaturePrefix = """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":null,"properties":{"n":1}}""";

    [Theory]
    [InlineData("created_at")]
    [InlineData("CREATED_AT")]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task ValidateAsync_SourceCreatedAt_IsAcceptedAndRewinds(string field)
    {
        var json = $$$"""
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},
               "properties":{"{{{field}}}":"2026-10-30T00:00:00.000Z","due_at":"2026-11-02T00:00:00.000Z"}}]}
            """;
        await using var stream = new FragmentedStream(Encoding.UTF8.GetBytes(json), 7);

        var result = await new StreamingGeoJsonReader().ValidateAsync(stream);

        result.IsValid.Should().BeTrue();
        result.Issues.Should().BeEmpty();
        stream.Position.Should().Be(0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task ValidateAsync_NullGeometryFeature_IsValidWithIndexedWarning()
    {
        const string json = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"n":1}},
              {"type":"Feature","geometry":null,"properties":{"n":2}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[3,4]},"properties":{"n":3}}]}
            """;
        await using var stream = new FragmentedStream(Encoding.UTF8.GetBytes(json), 7);

        var result = await new StreamingGeoJsonReader().ValidateAsync(stream);

        result.IsValid.Should().BeTrue();
        result.FeatureCount.Should().Be(3);
        result.Issues.Should().ContainSingle(issue =>
            issue.Severity == ImportValidationSeverity.Warning &&
            issue.Code == ImportValidationErrorCodes.GeometryMissing &&
            issue.FeatureIndex == 1 &&
            issue.Field == "geometry");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task ValidateAsync_AbsentGeometryMember_StillFails()
    {
        const string json = """{"type":"FeatureCollection","features":[{"type":"Feature","properties":{"n":1}}]}""";
        await using var stream = new FragmentedStream(Encoding.UTF8.GetBytes(json), 7);

        var result = await new StreamingGeoJsonReader().ValidateAsync(stream);

        result.IsValid.Should().BeFalse();
        result.Issues.Should().ContainSingle(issue =>
            issue.Severity == ImportValidationSeverity.Error && issue.Code == ImportValidationErrorCodes.GeometryMissing);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task ValidateAsync_ManyNullGeometryWarnings_DoNotHideALaterError()
    {
        var unlocated = string.Join(',', Enumerable.Repeat("""{"type":"Feature","geometry":null,"properties":{}}""", 150));
        var json = """{"type":"FeatureCollection","features":[""" + unlocated +
            """,{"type":"Feature","geometry":{"type":"Nope","coordinates":[]},"properties":{}}]}""";
        await using var stream = new FragmentedStream(Encoding.UTF8.GetBytes(json), 64);

        var result = await new StreamingGeoJsonReader().ValidateAsync(stream);

        result.IsValid.Should().BeFalse();
        result.Issues.Should().Contain(issue =>
            issue.Severity == ImportValidationSeverity.Error && issue.FeatureIndex == 150);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(7, false)]
    [InlineData(127, false)]
    [InlineData(4096, false)]
    [InlineData(1, true)]
    [InlineData(7, true)]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task ReadFeaturesAsync_ShortReads_PreservesEveryFeatureAndOrdinate(int chunkSize, bool bom)
    {
        var padding = new string('x', 4096);
        var json = JsonSerializer.Serialize(new
        {
            type = "FeatureCollection",
            features = Enumerable.Range(0, 3).Select(index => new
            {
                type = "Feature",
                geometry = new { type = "Point", coordinates = new[] { 1 + index, 2 + index, 3 + index } },
                properties = new { ordinal = index, padding }
            })
        });
        var bytes = Encoding.UTF8.GetBytes(json);
        await using var stream = new FragmentedStream(bom ? [0xEF, 0xBB, 0xBF, .. bytes] : bytes, chunkSize);
        var validation = await new StreamingGeoJsonReader().ValidateAsync(stream);
        validation.IsValid.Should().BeTrue();
        validation.FeatureCount.Should().Be(3);
        validation.Issues.Should().BeEmpty();
        stream.Position.Should().Be(0);
        var features = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var feature in new StreamingGeoJsonReader().ReadFeaturesAsync(stream)) features.Add(feature);
        features.Should().HaveCount(3);
        for (var index = 0; index < 3; index++)
        {
            Convert.ToInt32(features[index].Attributes["ordinal"], System.Globalization.CultureInfo.InvariantCulture).Should().Be(index);
            features[index].Attributes["padding"].Should().Be(padding);
            features[index].Geometry.Coordinate.X.Should().Be(1 + index);
            features[index].Geometry.Coordinate.Y.Should().Be(2 + index);
            features[index].Geometry.Coordinate.Z.Should().Be(3 + index);
        }
    }

    [Theory]
    [InlineData("{\"type\":\"FeatureCollection\",\"features\":[null]}", ImportValidationErrorCodes.InvalidGeoJson)]
    [InlineData("{\"type\":\"wrong\",\"features\":[]}", ImportValidationErrorCodes.InvalidGeoJson)]
    [InlineData("{\"type\":\"FeatureCollection\",\"features\":{}}", ImportValidationErrorCodes.EmptyDataset)]
    [InlineData("{\"type\":\"FeatureCollection\",\"features\":[]", ImportValidationErrorCodes.InvalidGeoJson)]
    [InlineData("{\"type\":\"FeatureCollection\",\"features\":[]} trailing", ImportValidationErrorCodes.InvalidGeoJson)]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task ValidateAsync_FragmentedInvalidDocument_RejectsAndRewinds(string json, string code)
    {
        await using var stream = new FragmentedStream(Encoding.UTF8.GetBytes(json), 7);
        var result = await new StreamingGeoJsonReader().ValidateAsync(stream);
        result.IsValid.Should().BeFalse();
        result.Issues.Should().Contain(issue => issue.Code == code);
        stream.Position.Should().Be(0);
    }

    [Theory]
    [InlineData(1024, 1024)]
    [InlineData(1024, 1500)]
    [InlineData(4096, 1500)]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task ValidateAsync_OversizedToken_StopsReadingAtConfiguredBudget(int bufferSize, int budget)
    {
        // A root string token cannot be consumed until its closing quote arrives.
        // Independently bound the bytes read, including non-power-of-two limits.
        await using var stream = new FragmentedStream(
            Encoding.UTF8.GetBytes("\"" + new string('x', budget * 4) + "\""), int.MaxValue);
        var reader = new StreamingGeoJsonReader(new ImportLimits
        {
            StreamBufferSize = bufferSize,
            MaxSingleFeatureBytes = budget
        });
        var act = () => reader.ValidateAsync(stream);
        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*preflight memory budget*");
        stream.BytesRead.Should().Be(budget);
        stream.Position.Should().Be(0);
    }

    [UnitTest]
    public async Task ValidateAsync_SeekableFileLargerThanMemoryLimit_ValidatesByStreaming()
    {
        var features = string.Join(",", Enumerable.Range(1, 200).Select(index =>
            $$$"""{"type":"Feature","geometry":{"type":"Point","coordinates":[{{{index}}},1]},"properties":{"n":{{{index}}}}}"""));
        var bytes = Encoding.UTF8.GetBytes($$"""{"type":"FeatureCollection","features":[{{features}}]}""");
        var limits = new ImportLimits { MaxMemoryBytes = bytes.Length / 4, StreamBufferSize = 1024 };
        await using var stream = new MemoryStream(bytes);

        var result = await new StreamingGeoJsonReader(limits).ValidateAsync(stream);

        result.IsValid.Should().BeTrue();
        result.FeatureCount.Should().Be(200);
        stream.Position.Should().Be(0);
    }

    [Theory]
    [InlineData("{\"type\":\"FeatureCollecti", 1)]
    [InlineData("{\"type\":\"FeatureCollecti", 7)]
    [InlineData("{", 7)]
    [InlineData("{\"type\":", 7)]
    [InlineData("{\"type\":\"FeatureCollection\",\"features\":[", 7)]
    [InlineData("{\"type\":\"FeatureCollection\",\"features\":[{\"type\":\"Feature\",\"properties\":{\"value\":1", 7)]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task ReadFeaturesAsync_TruncatedDocument_RejectsAtEndOfStream(string json, int chunkSize)
    {
        await using var stream = new EofGuardedStream(Encoding.UTF8.GetBytes(json), chunkSize);
        var reader = new StreamingGeoJsonReader();

        var act = async () =>
        {
            await foreach (var _ in reader.ReadFeaturesAsync(stream))
            {
                // Fully enumerate so malformed input must be rejected at EOF.
            }
        };

        await act.Should().ThrowAsync<JsonException>();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task ReadFeaturesAsync_FeatureLimit_StopsBeforeUnreadTruncatedFeature()
    {
        var bytes = Encoding.UTF8.GetBytes(FirstFeaturePrefix + ",{\"type\":\"Feature\",\"properties\":");
        await using var stream = new FragmentedStream(bytes, FirstFeaturePrefix.Length);
        var reader = new StreamingGeoJsonReader(new ImportLimits { MaxFeaturesPerFile = 1 });
        var features = new List<NetTopologySuite.Features.IFeature>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await foreach (var feature in reader.ReadFeaturesAsync(stream, timeout.Token))
        {
            features.Add(feature);
        }

        features.Should().ContainSingle();
        stream.BytesRead.Should().Be(FirstFeaturePrefix.Length);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task ReadFeaturesAsync_ConsumerStops_DoesNotReadTruncatedRemainder()
    {
        var bytes = Encoding.UTF8.GetBytes(FirstFeaturePrefix + ",{\"type\":\"Feature\",\"properties\":");
        await using var stream = new FragmentedStream(bytes, 1);
        var reader = new StreamingGeoJsonReader();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await foreach (var _ in reader.ReadFeaturesAsync(stream, timeout.Token))
        {
            break;
        }

        stream.BytesRead.Should().Be(FirstFeaturePrefix.Length);
    }

    [Theory]
    [InlineData("""{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,1]]]}""")]
    [InlineData("""{"type":"LineString","coordinates":[]}""")]
    [InlineData("""{"type":"Circle","coordinates":[1,2]}""")]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task ReadFeaturesAsync_OneBadFeatureAmongGood_FailsOnlyThatFeatureAtItsIndex(string badGeometry)
    {
        var json = $$$"""
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"n":0}},
              {"type":"Feature","geometry":{{{badGeometry}}},"properties":{"n":1}},
              {"type":"Feature","properties":{"n":2}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[3,4]},"properties":{"n":3}}]}
            """;
        await using var stream = new FragmentedStream(Encoding.UTF8.GetBytes(json), 7);

        var features = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var feature in new StreamingGeoJsonReader().ReadFeaturesAsync(stream)) features.Add(feature);

        features.Should().HaveCount(4);
        features.OfType<UnreadableSourceFeature>().Select(feature => feature.FeatureIndex).Should().Equal(1, 2);
        features[2].As<UnreadableSourceFeature>().Reason.Should().Be("GeoJSON feature is missing geometry.");
        features[3].Attributes["n"].Should().Be(3L);
    }

    [Theory]
    [InlineData("""[null,{"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{}}]""")]
    [InlineData("""{"type":"FeatureCollection","features":[7,{"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{}}]}""")]
    [InlineData("""{"features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{}}],"type":"Feature","geometry":{"type":"Point","coordinates":[3,4]}}""")]
    [InlineData("""{"features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{}}],"features":null,"type":"Feature","geometry":{"type":"Point","coordinates":[3,4]}}""")]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task ValidateAsync_EntryTheReaderCannotPlaceAsARow_RefusesTheWholeFile(string json)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var result = await new StreamingGeoJsonReader().ValidateAsync(stream);

        result.IsValid.Should().BeFalse();
        result.Issues.Should().Contain(issue =>
            issue.Severity == ImportValidationSeverity.Error && issue.FeatureIndex == null);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task ValidateAsync_NonObjectEntryAfterTheErrorCap_StillRefusesTheWholeFile()
    {
        var badFeatures = string.Join(',', Enumerable.Repeat("""{"type":"Feature","properties":{}}""", 150));
        var json = """{"type":"FeatureCollection","features":[""" + badFeatures + ",null]}";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var result = await new StreamingGeoJsonReader().ValidateAsync(stream);

        result.Issues.Should().Contain(issue =>
            issue.Severity == ImportValidationSeverity.Error && issue.FeatureIndex == null);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task ReadFeaturesAsync_VertexCountOverLimit_FailsOnlyThatFeature()
    {
        const string json = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"LineString","coordinates":[[0,0],[1,1],[2,2]]},"properties":{}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[3,4]},"properties":{}}]}
            """;
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var features = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var feature in new StreamingGeoJsonReader(new ImportLimits { MaxVertices = 2 }).ReadFeaturesAsync(stream)) features.Add(feature);

        features[0].Should().BeOfType<UnreadableSourceFeature>().Which.Reason.Should().Contain("vertex count");
        features[1].Should().NotBeOfType<UnreadableSourceFeature>();
    }

    [Theory]
    [InlineData("""{"type":"Feature","properties":{"name":"a"},"geometry":{"type":"Point","coordinates":[1,2]}}""", "single GeoJSON Feature", "a")]
    [InlineData("""{"type":"Point","coordinates":[1,2]}""", "bare GeoJSON geometry", null)]
    [InlineData("""[{"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"a"}}]""", "top-level array", "a")]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task ReadAndValidate_RootThatIsNotACollection_ReadsItAsOneWithAWarning(string json, string warning, string? name)
    {
        await using var stream = new FragmentedStream(Encoding.UTF8.GetBytes("﻿" + json), 5);
        var reader = new StreamingGeoJsonReader();

        var validation = await reader.ValidateAsync(stream);
        var features = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var feature in reader.ReadFeaturesAsync(stream)) features.Add(feature);

        validation.IsValid.Should().BeTrue(string.Join("; ", validation.Issues.Select(issue => issue.Message)));
        validation.FeatureCount.Should().Be(1);
        validation.RootShapeWarning.Should().Contain(warning);
        var only = features.Should().ContainSingle().Subject;
        only.Should().NotBeOfType<UnreadableSourceFeature>();
        only.Geometry.Coordinate.X.Should().Be(1);
        (only.Attributes.Exists("name") ? only.Attributes["name"] : null).Should().Be(name);
    }

    private sealed class EofGuardedStream(byte[] bytes, int chunkSize) : MemoryStream(bytes)
    {
        private int _endOfStreamReads;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_endOfStreamReads > 0)
            {
                throw new InvalidOperationException("The reader requested more data after end of stream.");
            }

            var read = await base.ReadAsync(buffer[..Math.Min(chunkSize, buffer.Length)], cancellationToken);
            if (read == 0)
            {
                _endOfStreamReads++;
            }

            return read;
        }
    }

    private sealed class FragmentedStream(byte[] bytes, int chunkSize) : MemoryStream(bytes)
    {
        public int BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer[..Math.Min(chunkSize, buffer.Length)], cancellationToken);
            BytesRead += read;
            return read;
        }
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadFeaturesAsync_WithNestedObjectAndArrayProperties_PreservesStructuredJson()
    {
        const string geoJson = """
            {
              "type": "FeatureCollection",
              "features": [
                {
                  "type": "Feature",
                  "geometry": {
                    "type": "Point",
                    "coordinates": [-157.8583, 21.3069]
                  },
                  "properties": {
                    "name": "Honolulu Harbor",
                    "metadata": {
                      "depth": 42,
                      "active": true
                    },
                    "tags": ["port", {"kind": "commercial"}]
                  }
                }
              ]
            }
            """;

        var reader = new StreamingGeoJsonReader();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(geoJson));

        var features = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var feature in reader.ReadFeaturesAsync(stream))
        {
            features.Add(feature);
        }

        features.Should().ContainSingle();
        var attributes = features[0].Attributes;
        attributes.Should().NotBeNull();

        attributes["name"].Should().Be("Honolulu Harbor");

        var metadata = attributes["metadata"].Should().BeOfType<JsonElement>().Subject;
        metadata.ValueKind.Should().Be(JsonValueKind.Object);
        metadata.GetProperty("depth").GetInt64().Should().Be(42);
        metadata.GetProperty("active").GetBoolean().Should().BeTrue();

        var tags = attributes["tags"].Should().BeOfType<JsonElement>().Subject;
        tags.ValueKind.Should().Be(JsonValueKind.Array);
        tags[0].GetString().Should().Be("port");
        tags[1].GetProperty("kind").GetString().Should().Be("commercial");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task ValidateAsync_WithSelfIntersectingPolygon_ReportsNonFatalRepairWarning()
    {
        // A bowtie polygon is topologically invalid but structurally well-formed. The validate/
        // preview surface must report it as a NON-fatal, row-level warning (repaired on import by
        // the shared validity gate) rather than failing the whole file.
        const string geoJson = """
            {
              "type": "FeatureCollection",
              "features": [
                { "type": "Feature",
                  "geometry": { "type": "Polygon", "coordinates": [[[0,0],[2,2],[2,0],[0,2],[0,0]]] },
                  "properties": { "name": "bowtie" } }
              ]
            }
            """;

        var reader = new StreamingGeoJsonReader();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(geoJson));

        var result = await reader.ValidateAsync(stream);

        // Warning severity does not fail the document.
        result.IsValid.Should().BeTrue();
        result.Issues.Should().ContainSingle();
        var issue = result.Issues[0];
        issue.Code.Should().Be(ImportValidationErrorCodes.GeometryInvalidRepairable);
        issue.Severity.Should().Be(ImportValidationSeverity.Warning);
        issue.FeatureIndex.Should().Be(0);
    }

    [UnitTheory]
    [InlineData("[[[170,0],[-170,0],[-170,10],[170,10],[170,0]],[[172,2],[178,2],[178,8],[172,8],[172,2]]]", 0)]
    [InlineData("[[[170,0],[-170,10],[-170,0],[170,10],[170,0]]]", 1)]
    [InlineData("[[[400000,0],[402000,2000],[402000,0],[400000,2000],[400000,0]]]", 1)]
    [InlineData("[[[-180,-90],[180,-90],[180,90],[-180,90],[-180,-90]]]", 0)]
    [InlineData("[[[-180,-90],[180,-90],[180,-60],[-180,-60],[-180,-90]]]", 0)]
    public async Task ValidateAsync_PolygonAcrossTheAntimeridian_IsCheckedAsItIsStored(string coordinates, int issues)
    {
        var geoJson = $$$"""{"type":"FeatureCollection","features":[{"type":"Feature","properties":{},"geometry":{"type":"Polygon","coordinates":{{{coordinates}}}}}]}""";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(geoJson));

        var result = await new StreamingGeoJsonReader().ValidateAsync(stream);

        result.Issues.Count(issue => issue.Code == ImportValidationErrorCodes.GeometryInvalidRepairable).Should().Be(issues);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task ValidateAsync_WithValidPolygon_ReportsNoIssues()
    {
        const string geoJson = """
            {
              "type": "FeatureCollection",
              "features": [
                { "type": "Feature",
                  "geometry": { "type": "Polygon", "coordinates": [[[0,0],[0,2],[2,2],[2,0],[0,0]]] },
                  "properties": { "name": "square" } }
              ]
            }
            """;

        var reader = new StreamingGeoJsonReader();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(geoJson));

        var result = await reader.ValidateAsync(stream);

        result.IsValid.Should().BeTrue();
        result.Issues.Should().BeEmpty();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void ImportJsonContext_DictionaryStringObject_SerializesNestedJsonElements()
    {
        using var metadataDocument = JsonDocument.Parse("""{"depth":42,"active":true}""");
        using var tagsDocument = JsonDocument.Parse("""["port",{"kind":"commercial"}]""");

        var properties = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["metadata"] = metadataDocument.RootElement.Clone(),
            ["tags"] = tagsDocument.RootElement.Clone()
        };

        var json = JsonSerializer.Serialize(properties, ImportJsonContext.Default.DictionaryStringObject);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        root.GetProperty("metadata").ValueKind.Should().Be(JsonValueKind.Object);
        root.GetProperty("metadata").GetProperty("depth").GetInt64().Should().Be(42);
        root.GetProperty("tags").ValueKind.Should().Be(JsonValueKind.Array);
        root.GetProperty("tags")[1].GetProperty("kind").GetString().Should().Be("commercial");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void ImportJsonContext_DictionaryStringObject_SerializesGuidAndTypedArrays()
    {
        var id = Guid.Parse("9d21f23c-76a4-4e20-b6f0-90b33864b8d1");
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = id,
            ["strings"] = new[] { "alpha", "beta" },
            ["ints"] = new[] { 1, 2 },
            ["longs"] = new[] { 10L, 20L },
            ["doubles"] = new[] { 1.5, 2.5 },
            ["bools"] = new[] { true, false },
            ["objects"] = new object?[] { "x", 3 },
            ["list"] = new List<object?> { "y", 4 },
            ["duration"] = TimeSpan.FromMinutes(5)
        };

        var json = JsonSerializer.Serialize(properties, ImportJsonContext.Default.DictionaryStringObject);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        root.GetProperty("id").GetString().Should().Be(id.ToString());
        root.GetProperty("strings").GetRawText().Should().Be("""["alpha","beta"]""");
        root.GetProperty("ints").GetRawText().Should().Be("[1,2]");
        root.GetProperty("longs").GetRawText().Should().Be("[10,20]");
        root.GetProperty("doubles").GetRawText().Should().Be("[1.5,2.5]");
        root.GetProperty("bools").GetRawText().Should().Be("[true,false]");
        root.GetProperty("objects").GetRawText().Should().Be("""["x",3]""");
        root.GetProperty("list").GetRawText().Should().Be("""["y",4]""");
        root.GetProperty("duration").GetString().Should().Be("00:05:00");
    }

    [UnitTheory]
    [InlineData("""{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[1,2],},"properties":{"name":"a",},},]}""")]
    [InlineData("""{"type":"FeatureCollection","features":[{"type":"Feature",/* comment */"geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"a"}}]}""")]
    public async Task ReadAndValidate_FeatureWithTrailingCommaOrComment_ValidatesAndReadsCleanly(string json)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var reader = new StreamingGeoJsonReader();

        var validation = await reader.ValidateAsync(stream);
        var features = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var feature in reader.ReadFeaturesAsync(stream))
        {
            features.Add(feature);
        }

        validation.IsValid.Should().BeTrue();
        validation.FeatureCount.Should().Be(1);
        var only = features.Should().ContainSingle().Subject;
        only.Should().NotBeOfType<UnreadableSourceFeature>();
        only.Geometry.Coordinate.X.Should().Be(1);
        only.Geometry.Coordinate.Y.Should().Be(2);
        only.Attributes["name"].Should().Be("a");
    }

    [UnitTheory]
    [InlineData("urn:ogc:def:crs:EPSG:8.9:32633", 32633)]
    [InlineData("http://www.opengis.net/def/crs/EPSG/0/32633", 32633)]
    [InlineData("https://www.opengis.net/def/crs/EPSG/0/4326", 4326)]
    [InlineData("urn:ogc:def:crs:OGC:1.3:CRS84", 4326)]
    [InlineData("urn:ogc:def:crs:OGC::CRS84h", 4326)]
    [InlineData("http://www.opengis.net/def/crs/OGC/0/CRS84h", 4326)]
    [InlineData("urn:ogc:def:crs:EPSG:32633", 32633)]
    [InlineData("EPSG 32633", 32633)]
    public async Task InspectCoordinateSystemAsync_NamedCrs_DetectsExpectedSrid(string crsName, int expectedSrid)
    {
        var json = $$$"""{"type":"FeatureCollection","crs":{"type":"name","properties":{"name":"{{{crsName}}}"}},"features":[]}""";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var coordinateSystem = await StreamingGeoJsonReader.InspectCoordinateSystemAsync(stream, CancellationToken.None);

        coordinateSystem.DetectedSrid.Should().Be(expectedSrid);
        coordinateSystem.SourceCrsDeclared.Should().BeTrue();
        coordinateSystem.RequiresSourceOverride.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("""{"version":"8","name":"EPSG:32633"}""")]
    [InlineData("""{"name":"EPSG:32633","version":"8"}""")]
    public async Task InspectCoordinateSystemAsync_BareNumberBesideCrsName_ReadsOnlyTheName(string properties)
    {
        var json = $$$"""{"type":"FeatureCollection","crs":{"type":"name","properties":{{{properties}}}},"features":[]}""";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var coordinateSystem = await StreamingGeoJsonReader.InspectCoordinateSystemAsync(stream, CancellationToken.None);

        coordinateSystem.DetectedSrid.Should().Be(32633);
    }
}
