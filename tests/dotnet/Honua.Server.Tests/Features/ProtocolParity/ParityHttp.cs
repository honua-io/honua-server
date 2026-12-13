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

    bool Raises(ParityError error);

    Task<ParityErrorAnswer> ProvokeAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityError error);
}

public sealed record ParityHttpResponse(string Request, int Status, string Body)
{
    public string? CorrelationId { get; init; }

    public string MediaType { get; init; } = string.Empty;
}

public static class ParityHttp
{
    public const string CorrelationHeader = "X-Correlation-ID";

    public static Task<ParityHttpResponse> GetAsync(HttpClient client, string request)
        => SendAsync(client, new ParityRequest(HttpMethod.Get, request));

    public static async Task<ParityHttpResponse> SendAsync(HttpClient client, ParityRequest parityRequest)
    {
        var request = parityRequest.Path;
        using var message = new HttpRequestMessage(parityRequest.Method, request) { Content = parityRequest.Content };
        using var response = await client.SendAsync(message);
        var body = await response.Content.ReadAsStringAsync();
        var correlationId = response.Headers.TryGetValues(CorrelationHeader, out var values) ? values.FirstOrDefault() : null;
        return new(request, (int)response.StatusCode, body)
        {
            CorrelationId = correlationId,
            MediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty,
        };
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

// Reads GeoJSON features, FeatureCollections and the GeoJSON-shaped records of MCP. WFS qualifies each
// feature id with its type name ("<prefix>.<local name>.<key>"); every other surface writes the bare key.
public static class ParityGeoJson
{
    public static IReadOnlyList<CanonicalFeature> Collection(ParityLayer layer, JsonElement root, string? idPrefix = null)
    {
        var srid = ParityNormalizer.GeoJsonSrid(root);
        if (root.TryGetProperty("type", out var type) && type.GetString() == "Feature")
        {
            return [Feature(layer, root, new(srid, idPrefix))];
        }

        return root.GetProperty("features").EnumerateArray().Select(feature => Feature(layer, feature, new(srid, idPrefix))).ToArray();
    }

    // MCP names the property bag "attributes"; GeoJSON names it "properties".
    public static CanonicalFeature Feature(ParityLayer layer, JsonElement feature, GeoJsonReading reading)
    {
        var hasProperties = (feature.TryGetProperty("properties", out var properties) || feature.TryGetProperty("attributes", out properties))
            && properties.ValueKind == JsonValueKind.Object;
        var id = feature.TryGetProperty("id", out var featureId)
            ? reading.ParseId(featureId)
            : hasProperties && properties.TryGetProperty(ParityLayer.IdField, out var propertyId) ? ParityNormalizer.ParseFeatureId(propertyId) : null;
        var attributes = ParityNormalizer.Attributes(layer, field =>
            hasProperties && properties.TryGetProperty(field.Name, out var value)
                ? (true, ParityNormalizer.FromJson(field, value))
                : (false, null));
        var vertices = feature.TryGetProperty("geometry", out var geometry)
            ? ParityNormalizer.FromGeoJson(geometry, reading.Srid)
            : [];
        return new(id ?? -1, attributes, vertices);
    }
}

public sealed record GeoJsonReading(int Srid, string? IdPrefix)
{
    public long? ParseId(JsonElement id)
    {
        if (IdPrefix is null)
        {
            return ParityNormalizer.ParseFeatureId(id);
        }

        var text = id.ValueKind == JsonValueKind.String ? id.GetString()! : string.Empty;
        return text.StartsWith(IdPrefix, StringComparison.Ordinal) ? ParityNormalizer.ParseFeatureId(text[IdPrefix.Length..]) : null;
    }
}
