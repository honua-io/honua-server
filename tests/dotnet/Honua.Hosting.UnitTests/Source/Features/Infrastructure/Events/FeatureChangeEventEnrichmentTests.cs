// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Events;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Infrastructure.Events;

public sealed class FeatureChangeEventEnrichmentTests
{
    [UnitTest]
    public void FromFeature_WithNestedJsonAttributes_SerializesPropertiesJson()
    {
        var attributes = ImmutableDictionary<string, object?>.Empty
            .Add(
                "metadata",
                new Dictionary<string, object?>
                {
                    ["priority"] = 2L,
                    ["tags"] = new object?[] { "alpha", 7L }
                });

        var feature = Feature.Create(42, geometry: null, attributes);

        var (_, propertiesJson) = FeatureChangeEventEnrichment.FromFeature(feature);

        Assert.NotNull(propertiesJson);

        using var document = JsonDocument.Parse(propertiesJson!);
        var metadata = document.RootElement.GetProperty("metadata");
        Assert.Equal(2L, metadata.GetProperty("priority").GetInt64());
        Assert.Equal("alpha", metadata.GetProperty("tags")[0].GetString());
        Assert.Equal(7L, metadata.GetProperty("tags")[1].GetInt64());
    }

    [UnitTest]
    public void FromFeature_WithSupportedRuntimeAttributeTypes_SerializesPropertiesJson()
    {
        var identifier = Guid.Parse("5f9a6f86-89af-4f5a-8a09-5216265fc056");
        var payload = new byte[] { 1, 2, 3, 4 };
        var attributes = ImmutableDictionary<string, object?>.Empty
            .Add("featureId", identifier)
            .Add("effectiveDate", new DateOnly(2026, 3, 31))
            .Add("windowStart", new TimeOnly(9, 30, 0))
            .Add("duration", TimeSpan.FromMinutes(15))
            .Add("payload", payload);

        var feature = Feature.Create(99, geometry: null, attributes);

        var (_, propertiesJson) = FeatureChangeEventEnrichment.FromFeature(feature);

        Assert.NotNull(propertiesJson);

        using var document = JsonDocument.Parse(propertiesJson!);
        var root = document.RootElement;

        Assert.Equal(identifier.ToString(), root.GetProperty("featureId").GetString());
        Assert.Equal("2026-03-31", root.GetProperty("effectiveDate").GetString());
        Assert.Equal(JsonValueKind.String, root.GetProperty("windowStart").ValueKind);
        Assert.Equal(JsonValueKind.String, root.GetProperty("duration").ValueKind);
        Assert.Equal(Convert.ToBase64String(payload), root.GetProperty("payload").GetString());
    }

    [UnitTest]
    public void FromFeature_WithShortUnsignedAndTypedArrayAttributes_SerializesPropertiesJson()
    {
        var attributes = ImmutableDictionary<string, object?>.Empty
            .Add("shortVal", (short)-12)
            .Add("byteVal", (byte)200)
            .Add("sbyteVal", (sbyte)-5)
            .Add("ushortVal", (ushort)50000)
            .Add("uintVal", 3_000_000_000u)
            .Add("ulongVal", 9_000_000_000_000ul)
            .Add("strings", new[] { "a", "b" })
            .Add("ints", new[] { 1, 2 })
            .Add("longs", new[] { 10L, 20L })
            .Add("doubles", new[] { 1.5, 2.5 })
            .Add("bools", new[] { true, false });

        var feature = Feature.Create(100, geometry: null, attributes);

        var (_, propertiesJson) = FeatureChangeEventEnrichment.FromFeature(feature);

        Assert.NotNull(propertiesJson);

        using var document = JsonDocument.Parse(propertiesJson!);
        var root = document.RootElement;

        Assert.Equal(-12, root.GetProperty("shortVal").GetInt16());
        Assert.Equal(200, root.GetProperty("byteVal").GetByte());
        Assert.Equal(-5, root.GetProperty("sbyteVal").GetSByte());
        Assert.Equal(50000, root.GetProperty("ushortVal").GetUInt16());
        Assert.Equal(3_000_000_000u, root.GetProperty("uintVal").GetUInt32());
        Assert.Equal(9_000_000_000_000ul, root.GetProperty("ulongVal").GetUInt64());
        Assert.Equal("""["a","b"]""", root.GetProperty("strings").GetRawText());
        Assert.Equal("[1,2]", root.GetProperty("ints").GetRawText());
        Assert.Equal("[10,20]", root.GetProperty("longs").GetRawText());
        Assert.Equal("[1.5,2.5]", root.GetProperty("doubles").GetRawText());
        Assert.Equal("[true,false]", root.GetProperty("bools").GetRawText());
    }

    [UnitTest]
    public void FromFeatureSnapshot_WithUnsupportedRuntimeAttribute_LogsWarningAndReturnsNullProperties()
    {
        var logger = new RecordingLogger();
        var attributes = ImmutableDictionary<string, object?>.Empty
            .Add("unsupported", new UnsupportedAttributeValue("x"));
        var feature = Feature.Create(101, geometry: null, attributes);

        var enrichment = FeatureChangeEventEnrichment.FromFeatureSnapshot(feature, fallbackSrid: null, logger);

        Assert.Null(enrichment.PropertiesJson);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.IsType<NotSupportedException>(entry.Exception);
    }

    [UnitTest]
    public void FromFeatureSnapshot_WithUndefinedJsonElement_LogsWarningAndReturnsNullProperties()
    {
        var logger = new RecordingLogger();
        var attributes = ImmutableDictionary<string, object?>.Empty
            .Add("undefined", default(JsonElement));
        var feature = Feature.Create(102, geometry: null, attributes);

        var enrichment = FeatureChangeEventEnrichment.FromFeatureSnapshot(feature, fallbackSrid: null, logger);

        Assert.Null(enrichment.PropertiesJson);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.IsType<InvalidOperationException>(entry.Exception);
    }

    private sealed record UnsupportedAttributeValue(string Value);

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, exception));
    }

    [UnitTest]
    public void FromFeatureSnapshot_WhenWkbHasSrid_EmitsGeometryJsonAndSrid()
    {
        var point = new Point(-157.8583, 21.3069) { SRID = 4326 };
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: true).Write(point);
        var feature = Feature.Create(7, geometry: wkb, attributes: ImmutableDictionary<string, object?>.Empty);

        var enrichment = FeatureChangeEventEnrichment.FromFeatureSnapshot(feature);

        Assert.NotNull(enrichment.GeometryEnvelope);
        Assert.NotNull(enrichment.GeometryJson);
        Assert.Equal(4326, enrichment.GeometrySrid);
    }

    [UnitTest]
    public void FromFeatureSnapshot_WhenWkbHasNoSrid_OmitsGeometryJsonToPreserveCrsInvariant()
    {
        // WKB without SRID metadata (handleSRID: false). Geometry coordinates
        // alone are ambiguous to clients, so the enrichment must drop the JSON
        // while keeping the envelope for broadcast-time bbox filter evaluation.
        var point = new Point(-157.8583, 21.3069);
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false).Write(point);
        var feature = Feature.Create(8, geometry: wkb, attributes: ImmutableDictionary<string, object?>.Empty);

        var enrichment = FeatureChangeEventEnrichment.FromFeatureSnapshot(feature);

        Assert.NotNull(enrichment.GeometryEnvelope);
        Assert.Null(enrichment.GeometryJson);
        Assert.Null(enrichment.GeometrySrid);
    }

    [UnitTest]
    public void FromFeatureSnapshot_WhenWkbHasNoSridButFallbackProvided_UsesFallbackForGeometryAndCrs()
    {
        var point = new Point(-157.8583, 21.3069);
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false).Write(point);
        var feature = Feature.Create(9, geometry: wkb, attributes: ImmutableDictionary<string, object?>.Empty);

        var enrichment = FeatureChangeEventEnrichment.FromFeatureSnapshot(feature, fallbackSrid: 4326);

        Assert.NotNull(enrichment.GeometryEnvelope);
        Assert.NotNull(enrichment.GeometryJson);
        Assert.Equal(4326, enrichment.GeometrySrid);
    }

    [UnitTest]
    public void FromFeatureSnapshot_WhenWkbHasSridAndFallbackProvided_PrefersWkbSrid()
    {
        // The fallback must not override an SRID that the WKB itself carries —
        // the per-feature CRS is authoritative when present.
        var point = new Point(-157.8583, 21.3069) { SRID = 3857 };
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: true).Write(point);
        var feature = Feature.Create(10, geometry: wkb, attributes: ImmutableDictionary<string, object?>.Empty);

        var enrichment = FeatureChangeEventEnrichment.FromFeatureSnapshot(feature, fallbackSrid: 4326);

        Assert.NotNull(enrichment.GeometryJson);
        Assert.Equal(3857, enrichment.GeometrySrid);
    }

    [UnitTest]
    public void FromFeatureSnapshot_WhenFallbackIsZeroOrNegative_TreatsAsAbsent()
    {
        // 0 and negative SRIDs are not valid CRS identifiers, so the fallback
        // must be ignored to preserve the geodesy invariant.
        var point = new Point(-157.8583, 21.3069);
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false).Write(point);
        var feature = Feature.Create(11, geometry: wkb, attributes: ImmutableDictionary<string, object?>.Empty);

        var enrichmentZero = FeatureChangeEventEnrichment.FromFeatureSnapshot(feature, fallbackSrid: 0);
        var enrichmentNegative = FeatureChangeEventEnrichment.FromFeatureSnapshot(feature, fallbackSrid: -1);

        Assert.Null(enrichmentZero.GeometryJson);
        Assert.Null(enrichmentZero.GeometrySrid);
        Assert.Null(enrichmentNegative.GeometryJson);
        Assert.Null(enrichmentNegative.GeometrySrid);
    }
}
