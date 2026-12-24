// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.GeoJson;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

public sealed partial class OgcFeaturesGeometryServicesTests
{
    private static MetadataV2Object CreatePropertyResource() => new()
    {
        SchemaFields =
        [
            new() { Name = "public_id", Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] },
            new() { Name = "created", Type = MetadataV2FieldType.DateTime },
            new() { Name = "updated", Type = MetadataV2FieldType.TimestampOffset },
            new() { Name = "epoch", Type = MetadataV2FieldType.DateTime },
            new() { Name = "json_time", Type = MetadataV2FieldType.TimestampOffset },
            new() { Name = "fractional", Type = MetadataV2FieldType.TimestampOffset },
            new() { Name = "malformed", Type = MetadataV2FieldType.DateTime },
            new() { Name = "empty", Type = MetadataV2FieldType.DateTime },
            new() { Name = "missing", Type = MetadataV2FieldType.DateTime },
            new() { Name = "hidden", Type = MetadataV2FieldType.TimestampOffset, Hidden = true },
            new() { Name = "unselected", Type = MetadataV2FieldType.DateTime },
            new() { Name = "day", Type = MetadataV2FieldType.Date },
            new() { Name = "amount", Type = MetadataV2FieldType.Decimal }
        ]
    };

    [UnitTest]
    public void Write_ProjectedProperties_MatchesMaterializedGeoJsonBytes()
    {
        var resource = CreatePropertyResource();
        var projection = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "public_id", "CREATED", "updated", "epoch", "json_time", "fractional", "malformed",
            "empty", "missing", "hidden", "day", "amount"
        };
        var feature = Feature.Create(7, null, new Dictionary<string, object?>
        {
            ["created"] = "2024-03-01T00:00:00+00:00",
            ["UPDATED"] = "2024-03-01T00:30:00+02:00",
            ["epoch"] = -1000L,
            ["json_time"] = JsonSerializer.SerializeToElement("2024-02-29T23:30:00-02:00"),
            ["fractional"] = "2024-03-01T00:30:00.1234+02:00",
            ["malformed"] = "invalid timestamp",
            ["empty"] = null,
            ["hidden"] = 0L,
            ["unselected"] = 0L,
            ["day"] = 0L,
            ["amount"] = "12345678901234567890123456789.50"
        }.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase));

        var properties = WriteProperties(feature, resource, projection);
        properties.GetProperty("public_id").GetInt64().Should().Be(7);
        properties.GetProperty("created").GetString().Should().Be("2024-03-01T00:00:00Z");
        properties.GetProperty("updated").GetString().Should().Be("2024-02-29T22:30:00Z");
        properties.GetProperty("epoch").GetString().Should().Be("1969-12-31T23:59:59Z");
        properties.GetProperty("json_time").GetString().Should().Be("2024-03-01T01:30:00Z");
        properties.GetProperty("fractional").GetString().Should().Be("2024-02-29T22:30:00.1234000Z");
        properties.GetProperty("malformed").GetString().Should().Be("invalid timestamp");
        properties.GetProperty("empty").ValueKind.Should().Be(JsonValueKind.Null);
        properties.GetProperty("day").GetString().Should().Be("1970-01-01");
        properties.GetProperty("amount").GetRawText().Should().Be("12345678901234567890123456789.50");
        properties.EnumerateObject().Select(property => property.Name).Should().NotIntersectWith(["missing", "hidden", "unselected"]);
    }

    private static JsonElement WriteProperties(Feature feature, MetadataV2Object resource, IReadOnlySet<string> projection)
    {
        var members = CreateMembers(CreateSut(), AxisOrder.EastNorth);
        var schema = new GeoJsonFeatureBaseBuilder.PreparedSchema(resource, false);
        var plan = OgcGeoJsonFeatureBuilder.PreparePropertyWritePlan(schema, projection);
        var expected = OgcGeoJsonFeatureBuilder.Create(feature, resource, members.AxisOrder, members.GeometryServices, projection);
        var expectedJson = JsonSerializer.SerializeToElement(expected, OgcJsonContext.Default.GeoJsonFeature);
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        members.Write(writer, feature, plan);
        writer.WriteEndObject();
        writer.Flush();
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        var properties = document.RootElement.GetProperty("properties");
        properties.GetRawText().Should().Be(expectedJson.GetProperty("properties").GetRawText());
        return properties.Clone();
    }

    [UnitTest]
    public void Write_WholeSecondTimestamps_AvoidsIntermediateStrings()
    {
        var members = CreateMembers(CreateSut(), AxisOrder.EastNorth);
        var schema = new GeoJsonFeatureBaseBuilder.PreparedSchema(CreatePropertyResource(), false);
        var plan = OgcGeoJsonFeatureBuilder.PreparePropertyWritePlan(schema, new HashSet<string> { "created", "updated" });
        var feature = Feature.Create(7, null, new Dictionary<string, object?>
        {
            ["created"] = "2024-03-01T00:00:00+00:00",
            ["updated"] = "2024-04-01T01:02:03+00:00"
        }.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase));
        var buffer = new ArrayBufferWriter<byte>(512);
        using var writer = new Utf8JsonWriter(buffer);
        void WriteRow()
        {
            buffer.ResetWrittenCount();
            writer.Reset(buffer);
            writer.WriteStartObject();
            members.Write(writer, feature, plan);
            writer.WriteEndObject();
            writer.Flush();
        }

        for (var i = 0; i < 32; i++)
        {
            WriteRow();
        }

        const int iterations = 512;
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            WriteRow();
        }

        var bytes = (GC.GetAllocatedBytesForCurrentThread() - start) / iterations;
        output.WriteLine($"Allocated {bytes} bytes per row with two timestamps");
        bytes.Should().BeLessThan(48, "even one 20-character timestamp string exceeds the per-row budget");
    }
}
