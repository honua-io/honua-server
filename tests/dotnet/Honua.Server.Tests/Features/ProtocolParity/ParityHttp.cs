// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Xml.Linq;

namespace Honua.Server.Tests.Features.ProtocolParity;

public interface IParitySurface
{
    string Name { get; }

    bool Serves(ParityQuery query);

    Task<ParityOutcome> ReadAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityQuery query);
}

public sealed record ParityHttpResponse(string Request, int Status, string Body)
{
    public string? CorrelationId { get; init; }
}

public static class ParityHttp
{
    public const string CorrelationHeader = "X-Correlation-ID";

    public static async Task<ParityHttpResponse> GetAsync(HttpClient client, string request)
    {
        using var response = await client.GetAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var correlationId = response.Headers.TryGetValues(CorrelationHeader, out var values) ? values.FirstOrDefault() : null;
        return new(request, (int)response.StatusCode, body) { CorrelationId = correlationId };
    }

    // Reads a JSON answer, or returns the refusal when the surface refused the request.
    public static ParityOutcome ReadJson(ParityHttpResponse response, Func<JsonElement, IReadOnlyList<CanonicalFeature>> canonicalize)
    {
        if (response.Status >= 400)
        {
            return Refused(response, response.Status);
        }

        using var document = JsonDocument.Parse(response.Body);
        return ParityOutcome.Answered(response.Request, response.Body, canonicalize(document.RootElement));
    }

    public static ParityOutcome Refused(ParityHttpResponse response, int status)
        => ParityOutcome.Refused(response.Request, new(status, response.Body, response.CorrelationId) { IsStructured = IsStructured(response.Body) });

    public static bool IsStructured(string body)
    {
        var trimmed = body.TrimStart();
        try
        {
            if (trimmed.StartsWith('{'))
            {
                using var document = JsonDocument.Parse(trimmed);
                return document.RootElement.EnumerateObject().Any();
            }

            return trimmed.StartsWith('<') && XDocument.Parse(trimmed).Root is { } root && root.Descendants().Any();
        }
        catch (Exception exception) when (exception is JsonException or System.Xml.XmlException)
        {
            return false;
        }
    }

    public static string Escape(string value) => Uri.EscapeDataString(value);
}

// Reads GeoJSON features, FeatureCollections and the GeoJSON-shaped records of OData and MCP.
public static class ParityGeoJson
{
    public static IReadOnlyList<CanonicalFeature> Collection(ParityLayer layer, JsonElement root, string featuresProperty = "features")
    {
        var srid = ParityNormalizer.GeoJsonSrid(root);
        if (root.TryGetProperty("type", out var type) && type.GetString() == "Feature")
        {
            return [Feature(layer, root, srid)];
        }

        return root.GetProperty(featuresProperty).EnumerateArray().Select(feature => Feature(layer, feature, srid)).ToArray();
    }

    // MCP names the property bag "attributes"; GeoJSON names it "properties".
    public static CanonicalFeature Feature(ParityLayer layer, JsonElement feature, int srid)
    {
        var hasProperties = (feature.TryGetProperty("properties", out var properties) || feature.TryGetProperty("attributes", out properties))
            && properties.ValueKind == JsonValueKind.Object;
        var id = (feature.TryGetProperty("id", out var featureId) ? ParityNormalizer.ParseFeatureId(featureId) : null)
            ?? (hasProperties && properties.TryGetProperty(ParityLayer.IdField, out var propertyId) ? ParityNormalizer.ParseFeatureId(propertyId) : null)
            ?? -1;
        var attributes = ParityNormalizer.Attributes(layer, field =>
            hasProperties && properties.TryGetProperty(field.Name, out var value)
                ? (true, ParityNormalizer.FromJson(field, value))
                : (false, null));
        var vertices = feature.TryGetProperty("geometry", out var geometry)
            ? ParityNormalizer.FromGeoJson(geometry, srid)
            : [];
        return new(id, attributes, vertices);
    }
}
