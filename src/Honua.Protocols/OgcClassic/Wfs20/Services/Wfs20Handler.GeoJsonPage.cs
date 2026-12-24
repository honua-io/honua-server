// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.GeoJson;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private const int MaxBufferedPageBytes = 256 * 1024;
    private const int MaxBufferedFeatures = 1024;

    private readonly record struct GeoJsonProjection(
        GeoJsonFeatureBuildOptions Options,
        OgcExposedFieldMapping? Exposed,
        HashSet<string>? ComputedFields)
    {
        public static GeoJsonProjection Create(GeoJsonFeatureBuildOptions options, IReadOnlyDictionary<string, string> aliases)
        {
            var schema = options.Schema!;
            HashSet<string>? computed = null;
            foreach (var field in schema.VisibleFields)
            {
                if (OgcExposedFieldMapping.IsComputed(field) &&
                    (options.ProjectedProperties is null || options.ProjectedProperties.Contains(field.Name)) &&
                    (options.IncludeObjectIdProperty || !field.Name.Equals(schema.ObjectIdFieldName, StringComparison.OrdinalIgnoreCase)))
                {
                    (computed ??= new(StringComparer.OrdinalIgnoreCase)).Add(field.Name);
                }
            }

            var exposed = aliases.Count > 0 || computed is not null
                ? OgcExposedFieldMapping.For(schema.Resource, aliases)
                : null;
            return new GeoJsonProjection(options, exposed is { HasAliasesOrComputed: true } ? exposed : null, computed);
        }

        public GeoJsonFeatureBase Apply(GeoJsonFeatureBase feature, IReadOnlyDictionary<string, object?> attributes)
        {
            if (Exposed is not { } exposed)
            {
                return feature;
            }

            var properties = new Dictionary<string, object?>(feature.Properties.Count, StringComparer.Ordinal);
            foreach (var (key, value) in feature.Properties)
            {
                if (ComputedFields?.Contains(key) != true)
                {
                    properties[exposed.ExposedNameOf(key)] = value;
                }
            }

            if (ComputedFields is { } computed)
            {
                // Use the caller-visible source row for dependencies, never the projected subset or stored computed values.
                exposed.AppendComputedProperties(properties, attributes, computed);
                foreach (var field in computed)
                {
                    var name = exposed.ExposedNameOf(field);
                    if (properties.TryGetValue(name, out var result))
                    {
                        properties[name] = GeoJsonFeatureBaseBuilder.CoerceProperty(field, result, Options.Schema!);
                    }
                }
            }

            return feature with { Properties = properties };
        }
    }

    private readonly record struct GeoJsonPageFormat(string ContentType, string IdPrefix, GeoJsonNamedCrs? Crs)
    {
        public required GeoJsonProjection Projection { get; init; }
        public long? NumberMatched { get; init; }
        public ImmutableArray<Link>? Links { get; init; }
    }

    private PooledUtf8ContentResult? TryBufferGeoJsonPage(
        ImmutableArray<Feature> features,
        GeoJsonPageFormat format,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The direct writer uses physical keys. Map exposed fields only once, even for large pages.
        if (format.Projection.Exposed is not null || features.Length > MaxBufferedFeatures)
        {
            return null;
        }

        PooledByteBuffer? buffer = new PooledByteBuffer();
        try
        {
            if (!TryWriteGeoJsonPage(new PageWriter(buffer, cancellationToken), features, format))
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var result = new PooledUtf8ContentResult(buffer, format.ContentType);
            buffer = null; // The result owns the buffer until the response is sent.
            return result;
        }
        catch (PageBufferFullException)
        {
            // No response bytes have been sent. Serialize the same page asynchronously instead.
            return null;
        }
        finally
        {
            buffer?.Dispose();
        }
    }

    private bool TryWriteGeoJsonPage(PageWriter page, ImmutableArray<Feature> features, GeoJsonPageFormat format)
    {
        var options = format.Projection.Options;
        var properties = new GeoJsonFeatureBaseBuilder.PropertyWritePlan(options.Schema!, options);
        var members = new OgcGeoJsonMemberWriter
        {
            AxisOrder = AxisOrder.EastNorth,
            GeometryServices = _geometryServices,
            GeometryType = OgcClassicJsonContext.Default.SimpleGeoJsonGeometry,
            ValueType = OgcClassicJsonContext.Default.Object
        };

        using var writer = new Utf8JsonWriter(page);
        writer.WriteStartObject();
        writer.WriteString("type", "FeatureCollection");
        writer.WriteStartArray("features");
        foreach (var feature in features)
        {
            page.ThrowIfCancellationRequested();
            if (feature.Geometry?.Length > MaxBufferedPageBytes ||
                (format.NumberMatched.HasValue && HasNonFiniteAttribute(feature)))
            {
                return false;
            }

            writer.WriteStartObject();
            writer.WriteString("type", "Feature");
            writer.WriteString("id", BuildFeatureId(format.IdPrefix, feature.Id));
            members.Write(writer, feature, properties);
            writer.WriteEndObject();
        }

        WriteGeoJsonPageFooter(writer, features.Length, format);
        return true;
    }

    // The member writer normalizes non-finite values to null. Keep the exact
    // response's original serializer policy for providers that return them.
    private static bool HasNonFiniteAttribute(Feature feature)
    {
        foreach (var pair in feature.Attributes)
        {
            if (pair.Value is double d && !double.IsFinite(d) || pair.Value is float f && !float.IsFinite(f))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class PageBufferFullException : Exception;

    // Limit each requested segment before the pool can grow, even for a single wide value.
    private sealed class PageWriter(PooledByteBuffer buffer, CancellationToken cancellationToken) : IBufferWriter<byte>
    {
        public void ThrowIfCancellationRequested() => cancellationToken.ThrowIfCancellationRequested();

        public void Advance(int count) => buffer.Advance(count);

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            ThrowIfCancellationRequested();
            var remaining = MaxBufferedPageBytes - (int)buffer.Length;
            if (Math.Max(sizeHint, 1) > remaining)
            {
                throw new PageBufferFullException();
            }

            var memory = buffer.GetMemory(sizeHint);
            return memory[..Math.Min(memory.Length, remaining)];
        }
    }

    private static void WriteGeoJsonPageFooter(Utf8JsonWriter writer, int count, GeoJsonPageFormat format)
    {
        writer.WriteEndArray();
        if (format.NumberMatched is long matched)
        {
            writer.WriteNumber("numberMatched", matched);
        }
        writer.WriteNumber("numberReturned", count);
        if (format.Links is { } links)
        {
            writer.WritePropertyName("links");
            JsonSerializer.Serialize(writer, links, OgcClassicJsonContext.Default.ImmutableArrayLink);
        }
        writer.WriteString("timeStamp", OgcTimestampFormatter.Format(DateTimeOffset.UtcNow));
        if (format.Crs is { } crs)
        {
            writer.WritePropertyName("crs");
            JsonSerializer.Serialize(writer, crs, OgcClassicJsonContext.Default.GeoJsonNamedCrs);
        }
        writer.WriteEndObject();
    }
}
