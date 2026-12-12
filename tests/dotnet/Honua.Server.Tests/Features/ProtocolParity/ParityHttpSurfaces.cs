// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Honua.Server.Tests.Features.ProtocolParity;

public sealed class OgcFeaturesSurface(string format) : IParitySurface
{
    public string Name => $"ogc-features-{format}";

    public bool Serves(ParityQuery query) => true;

    public async Task<ParityOutcome> ReadAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityQuery query)
    {
        var items = $"/ogc/features/collections/{layer.StorageLayerId}/items";
        var request = query switch
        {
            ParityQuery.SingleId => $"{items}/{ParityLayer.SingleFeatureId}?f={format}",
            _ => $"{items}?f={format}&{Parameters(layer, query)}",
        };
        var response = await ParityHttp.GetAsync(fixture.Client, request);
        return format == "csv"
            ? ParityTextOutcome.Csv(response, layer.Layer, ParityNormalizer.Wgs84)
            : ParityHttp.ReadJson(response, root => ParityGeoJson.Collection(layer.Layer, root));
    }

    private static string Parameters(PublishedParityLayer layer, ParityQuery query) => query switch
    {
        ParityQuery.AllFeatures => "limit=100",
        ParityQuery.SubsetBbox => $"limit=100&bbox={layer.Layer.SubsetBbox.ToCsv()}",
        ParityQuery.WorldBbox => $"limit=100&bbox={ParityBbox.World.ToCsv()}",
        ParityQuery.AttributeFilter => $"limit=100&filter-lang=cql2-text&filter={ParityHttp.Escape(PopulationAboveThreshold)}",
        ParityQuery.PageBeyondEnd => $"limit={ParityQueries.PageSize}&offset={ParityQueries.PageBeyondEndOffset}",
        ParityQuery.InvalidLimit => $"limit={ParityQueries.MalformedLimit}",
        _ => throw new ArgumentOutOfRangeException(nameof(query), query, null),
    };

    internal static string PopulationAboveThreshold
        => string.Create(CultureInfo.InvariantCulture, $"{ParityLayer.PopulationField} > {ParityLayer.PopulationThreshold}");
}

// WFS 2.0 GetFeature with the standard key-value encoding. The bbox names CRS84 so its axis order and
// CRS do not depend on the layer's default CRS.
public sealed class WfsSurface(string outputFormat) : IParitySurface
{
    private const string Crs84 = "urn:ogc:def:crs:OGC:1.3:CRS84";

    public string Name => outputFormat == "text/csv" ? "wfs-csv" : "wfs-geojson";

    public bool Serves(ParityQuery query) => true;

    public async Task<ParityOutcome> ReadAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityQuery query)
    {
        var request = "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0"
            + $"&TYPENAMES={ParityHttp.Escape(layer.WfsTypeName)}&OUTPUTFORMAT={ParityHttp.Escape(outputFormat)}&{Parameters(layer, query)}";
        var response = await ParityHttp.GetAsync(fixture.Client, request);
        return outputFormat == "text/csv"
            ? ParityTextOutcome.Csv(response, layer.Layer, layer.Layer.StorageSrid)
            : ParityHttp.ReadJson(response, root => ParityGeoJson.Collection(layer.Layer, root, $"{layer.WfsTypeName.Replace(':', '.')}."));
    }

    private static string Parameters(PublishedParityLayer layer, ParityQuery query) => query switch
    {
        ParityQuery.AllFeatures => "COUNT=100",
        ParityQuery.SubsetBbox => $"COUNT=100&BBOX={layer.Layer.SubsetBbox.ToCsv()},{Crs84}",
        ParityQuery.WorldBbox => $"COUNT=100&BBOX={ParityBbox.World.ToCsv()},{Crs84}",
        ParityQuery.AttributeFilter => $"COUNT=100&FILTER={ParityHttp.Escape(PopulationFilter)}",
        ParityQuery.SingleId => $"RESOURCEID={ParityHttp.Escape(ResourceId(layer))}",
        ParityQuery.PageBeyondEnd => $"COUNT={ParityQueries.PageSize}&STARTINDEX={ParityQueries.PageBeyondEndOffset}",
        ParityQuery.InvalidLimit => $"COUNT={ParityQueries.MalformedLimit}",
        _ => throw new ArgumentOutOfRangeException(nameof(query), query, null),
    };

    private static string ResourceId(PublishedParityLayer layer)
        => string.Create(CultureInfo.InvariantCulture, $"{layer.WfsTypeName.Replace(':', '.')}.{ParityLayer.SingleFeatureId}");

    private static string PopulationFilter => string.Create(CultureInfo.InvariantCulture, $"""
        <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0"><fes:PropertyIsGreaterThan><fes:ValueReference>{ParityLayer.PopulationField}</fes:ValueReference><fes:Literal>{ParityLayer.PopulationThreshold}</fes:Literal></fes:PropertyIsGreaterThan></fes:Filter>
        """);
}

public static class ParityTextOutcome
{
    // WFS and OGC report a refused request as an exception document or problem details, never as CSV.
    public static ParityOutcome Csv(ParityHttpResponse response, ParityLayer layer, int srid)
    {
        if (response.Status >= 400)
        {
            return ParityHttp.Refused(response, response.Status);
        }

        if (response.Status != 200 || !response.MediaType.Contains("csv", StringComparison.OrdinalIgnoreCase))
        {
            var unexpected = $"answered {response.Status} {response.MediaType} instead of CSV: {response.Body}";
            return ParityOutcome.Refused(response.Request, new(response.Status, unexpected, response.CorrelationId) { IsStructured = false });
        }

        return ParityOutcome.Answered(response.Request, response.Body, ParityCsv.Parse(layer, response.Body, srid));
    }
}

public sealed class ODataSurface : IParitySurface
{
    public string Name => "odata";

    public bool Serves(ParityQuery query) => true;

    public async Task<ParityOutcome> ReadAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityQuery query)
    {
        var features = $"/odata/Layers({layer.StorageLayerId})/Features";
        var request = query switch
        {
            ParityQuery.AllFeatures => features,
            ParityQuery.SubsetBbox => $"{features}?$filter={ParityHttp.Escape(Intersects(layer.Layer.SubsetBbox))}",
            ParityQuery.WorldBbox => $"{features}?$filter={ParityHttp.Escape(Intersects(ParityBbox.World))}",
            ParityQuery.AttributeFilter => $"{features}?$filter={ParityHttp.Escape($"{ParityLayer.PopulationField} gt {ParityLayer.PopulationThreshold}")}",
            ParityQuery.SingleId => $"{features}({ParityLayer.SingleFeatureId})",
            ParityQuery.PageBeyondEnd => $"{features}?$top={ParityQueries.PageSize}&$skip={ParityQueries.PageBeyondEndOffset}",
            ParityQuery.InvalidLimit => $"{features}?$top={ParityQueries.MalformedLimit}",
            _ => throw new ArgumentOutOfRangeException(nameof(query), query, null),
        };
        var response = await ParityHttp.GetAsync(fixture.Client, request);
        return ParityHttp.ReadJson(response, root => Entities(layer.Layer, root));
    }

    private static string Intersects(ParityBbox bbox) => $"geo.intersects(Geometry, geography'{bbox.ToWktPolygon()}')";

    private static CanonicalFeature[] Entities(ParityLayer layer, JsonElement root)
    {
        var srid = ParityNormalizer.GeoJsonSrid(root);
        var entities = root.TryGetProperty("value", out var value) ? value.EnumerateArray().ToArray() : [root];
        return entities.Select(entity => Entity(layer, entity, srid)).ToArray();
    }

    private static CanonicalFeature Entity(ParityLayer layer, JsonElement entity, int srid)
    {
        var id = entity.TryGetProperty("ObjectId", out var objectId) ? ParityNormalizer.ParseFeatureId(objectId) ?? -1 : -1;
        var attributes = ParityNormalizer.Attributes(layer, field =>
            entity.TryGetProperty(field.Name, out var attribute) ? (true, ParityNormalizer.FromJson(field, attribute)) : (false, null));
        var geometry = entity.TryGetProperty("Geometry", out var shape) ? shape : default;
        var crsSrid = geometry.ValueKind == JsonValueKind.Object ? ParityNormalizer.GeoJsonSrid(geometry, srid) : srid;
        return new(id, attributes, geometry.ValueKind == JsonValueKind.Object ? ParityNormalizer.FromGeoJson(geometry, crsSrid) : []);
    }
}

public sealed class StacSurface : IParitySurface
{
    public string Name => "stac";

    // The collection item listing has no STAC filter extension, so it takes no attribute filter.
    public bool Serves(ParityQuery query) => query != ParityQuery.AttributeFilter;

    public async Task<ParityOutcome> ReadAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityQuery query)
    {
        if (layer.StacCollectionId is not { } collectionId)
        {
            var refusal = new ParityRefusal((int)HttpStatusCode.NotFound, "The published layer is not advertised as a STAC collection.", null)
            {
                IsStructured = false,
            };
            return ParityOutcome.Refused("/stac/collections", refusal);
        }

        var items = $"/stac/collections/{ParityHttp.Escape(collectionId)}/items";
        var request = query switch
        {
            ParityQuery.AllFeatures => $"{items}?limit=100",
            ParityQuery.SubsetBbox => $"{items}?limit=100&bbox={layer.Layer.SubsetBbox.ToCsv()}",
            ParityQuery.WorldBbox => $"{items}?limit=100&bbox={ParityBbox.World.ToCsv()}",
            ParityQuery.SingleId => $"{items}/{ParityLayer.SingleFeatureId}",
            ParityQuery.PageBeyondEnd => $"{items}?limit={ParityQueries.PageSize}&offset={ParityQueries.PageBeyondEndOffset}",
            ParityQuery.InvalidLimit => $"{items}?limit={ParityQueries.MalformedLimit}",
            _ => throw new ArgumentOutOfRangeException(nameof(query), query, null),
        };
        var response = await ParityHttp.GetAsync(fixture.Client, request);
        return ParityHttp.ReadJson(response, root => ParityGeoJson.Collection(layer.Layer, root));
    }
}
