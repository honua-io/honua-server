// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Server.Tests.Features.ProtocolParity;

// GeoServices REST FeatureServer query. The wire protocol reports errors inside an HTTP 200 envelope,
// so the envelope's own code is the refusal status.
public sealed class GeoServicesQuerySurface(string format) : IParitySurface
{
    public string Name => $"gsr-query-{format}";

    public bool Serves(ParityQuery query) => true;

    public async Task<ParityOutcome> ReadAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityQuery query)
    {
        var request = $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.ServiceLayerIndex}/query"
            + $"?f={format}&outFields=*&returnZ=true&{Parameters(layer, query)}";
        var response = await ParityHttp.GetAsync(fixture.Client, request);
        if (response.Status < 400 && TryReadEnvelopeCode(response.Body) is { } code)
        {
            return ParityHttp.Refused(response, code);
        }

        return format == "geojson"
            ? ParityHttp.ReadJson(response, root => ParityGeoJson.Collection(layer.Layer, root))
            : ParityHttp.ReadJson(response, root => GeoServicesJsonFeatures(layer.Layer, root));
    }

    private static string Parameters(PublishedParityLayer layer, ParityQuery query) => query switch
    {
        ParityQuery.AllFeatures => "where=1%3D1",
        ParityQuery.SubsetBbox => $"where=1%3D1&{Envelope(layer.Layer.SubsetBbox)}",
        ParityQuery.WorldBbox => $"where=1%3D1&{Envelope(ParityBbox.World)}",
        ParityQuery.AttributeFilter => $"where={ParityHttp.Escape(OgcFeaturesSurface.PopulationAboveThreshold)}",
        ParityQuery.SingleId => string.Create(CultureInfo.InvariantCulture, $"objectIds={ParityLayer.SingleFeatureId}"),
        ParityQuery.PageBeyondEnd => $"where=1%3D1&resultRecordCount={ParityQueries.PageSize}&resultOffset={ParityQueries.PageBeyondEndOffset}",
        ParityQuery.InvalidLimit => $"where=1%3D1&resultRecordCount={ParityQueries.MalformedLimit}",
        _ => throw new ArgumentOutOfRangeException(nameof(query), query, null),
    };

    public bool Raises(ParityError error) => true;

    public async Task<ParityErrorAnswer> ProvokeAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityError error)
    {
        var featureLayer = $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.ServiceLayerIndex}";
        var request = error switch
        {
            ParityError.MalformedParameter => new ParityErrorRequest(HttpMethod.Get, $"{featureLayer}/query?f={format}&{Parameters(layer, ParityQuery.InvalidLimit)}"),
            ParityError.UnknownResource => new(HttpMethod.Get, $"/rest/services/{layer.ServiceName}/FeatureServer/{ParityErrors.UnknownServiceLayerIndex}/query?f={format}&where=1%3D1"),
            ParityError.MethodNotAllowed => new(HttpMethod.Delete, $"{featureLayer}/query?f={format}"),
            ParityError.PayloadTooLarge => new(HttpMethod.Post, $"{featureLayer}/query?f={format}"),
            _ => throw new ArgumentOutOfRangeException(nameof(error), error, null),
        };
        var answer = await ParityErrors.SendAsync(fixture.Client, error, request);
        return answer.Status < 400 && TryReadEnvelopeCode(answer.Body) is { } code ? answer with { Status = code } : answer;
    }

    private static string Envelope(ParityBbox bbox)
        => $"geometry={bbox.ToCsv()}&geometryType=esriGeometryEnvelope&inSR={ParityNormalizer.Wgs84}&spatialRel=esriSpatialRelIntersects";

    private static int? TryReadEnvelopeCode(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.TryGetProperty("code", out var code) && code.TryGetInt32(out var value)
                    ? value
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static CanonicalFeature[] GeoServicesJsonFeatures(ParityLayer layer, JsonElement root)
    {
        var srid = root.TryGetProperty("spatialReference", out var reference) ? SpatialReferenceCode(reference) : ParityNormalizer.Wgs84;
        var idField = root.TryGetProperty("objectIdFieldName", out var name) ? name.GetString()! : ParityLayer.IdField;
        return root.GetProperty("features").EnumerateArray().Select(feature =>
        {
            var attributes = feature.GetProperty("attributes");
            return new CanonicalFeature(
                attributes.TryGetProperty(idField, out var id) ? ParityNormalizer.ParseFeatureId(id) ?? -1 : -1,
                ParityNormalizer.Attributes(layer, field =>
                    attributes.TryGetProperty(field.Name, out var value) ? (true, ParityNormalizer.FromJson(field, value)) : (false, null)),
                feature.TryGetProperty("geometry", out var geometry) ? GeoServicesJsonVertices(geometry, srid) : []);
        }).ToArray();
    }

    internal static int SpatialReferenceCode(JsonElement reference)
        => reference.TryGetProperty("latestWkid", out var latest) && latest.TryGetInt32(out var latestCode) ? latestCode
            : reference.TryGetProperty("wkid", out var wkid) && wkid.TryGetInt32(out var code) ? code
            : ParityNormalizer.Wgs84;

    private static ParityVertex[] GeoServicesJsonVertices(JsonElement geometry, int srid)
    {
        if (geometry.TryGetProperty("x", out var x))
        {
            double? z = geometry.TryGetProperty("z", out var elevation) && elevation.ValueKind == JsonValueKind.Number ? elevation.GetDouble() : null;
            return [ParityNormalizer.ToWgs84(new(x.GetDouble(), geometry.GetProperty("y").GetDouble(), z), srid)];
        }

        var parts = geometry.TryGetProperty("paths", out var paths) ? paths : geometry.GetProperty("rings");
        return parts.EnumerateArray()
            .SelectMany(static part => part.EnumerateArray())
            .Select(position => ParityNormalizer.ToWgs84(
                new(position[0].GetDouble(),
                    position[1].GetDouble(),
                    position.GetArrayLength() > 2 && position[2].ValueKind == JsonValueKind.Number ? position[2].GetDouble() : null),
                srid))
            .ToArray();
    }
}

// The admin layer export writes the whole layer; it takes no query, so it answers only AllFeatures.
public sealed class LayerExportCsvSurface : IParitySurface
{
    public string Name => "export-csv";

    public bool Serves(ParityQuery query) => query == ParityQuery.AllFeatures;

    public async Task<ParityOutcome> ReadAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityQuery query)
    {
        var response = await ParityHttp.GetAsync(
            fixture.Client, $"/api/v1/admin/services/{layer.ServiceName}/layers/{layer.ServiceLayerIndex}/export?format=csv");
        return ParityTextOutcome.Csv(response, layer.Layer, layer.Layer.StorageSrid);
    }

    public bool Raises(ParityError error) => true;

    public Task<ParityErrorAnswer> ProvokeAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityError error)
    {
        var layers = $"/api/v1/admin/services/{layer.ServiceName}/layers";
        var request = error switch
        {
            ParityError.MalformedParameter => new ParityErrorRequest(HttpMethod.Get, $"{layers}/{layer.ServiceLayerIndex}/export?format={ParityErrors.UnknownSegment}"),
            ParityError.UnknownResource => new(HttpMethod.Get, $"{layers}/{ParityErrors.UnknownServiceLayerIndex}/export?format=csv"),
            ParityError.MethodNotAllowed => new(HttpMethod.Delete, $"{layers}/{layer.ServiceLayerIndex}/export?format=csv"),
            ParityError.PayloadTooLarge => new(HttpMethod.Post, $"{layers}/{layer.ServiceLayerIndex}/export?format=csv"),
            _ => throw new ArgumentOutOfRangeException(nameof(error), error, null),
        };
        return ParityErrors.SendAsync(fixture.Client, error, request);
    }
}
