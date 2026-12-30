// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Generic;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Security;
using Honua.Core.Features.Shared.Models;

namespace Honua.Db.Postgres.Features.Geoprocessing;

internal static class GeoJsonPageReader
{
    public static async Task<GeoJsonPage> FetchPageAsync(
        HttpClient httpClient,
        Uri url,
        (string? Username, DestinationBoundSecret? Password) credentials,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/geo+json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        ApplyBasicAuth(request, credentials);

        using var response = await httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var body = await MigrationHttpContentReader
            .ReadStringWithLimitAsync(response, MigrationHttpContentReader.DefaultMaxResponseBytes, cancellationToken)
            .ConfigureAwait(false);

        return ParsePage(body);
    }

    internal static string MergeQueryParameters(string existingQuery, IReadOnlyList<string> managedParameters)
    {
        if (string.IsNullOrWhiteSpace(existingQuery))
        {
            return string.Join("&", managedParameters);
        }

        var managedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in managedParameters)
        {
            managedKeys.Add(ExtractQueryKey(parameter));
        }

        var merged = new List<string>();
        foreach (var segment in existingQuery.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!managedKeys.Contains(ExtractQueryKey(segment)))
            {
                merged.Add(segment);
            }
        }

        merged.AddRange(managedParameters);
        return string.Join("&", merged);
    }

    private static string ExtractQueryKey(string segment)
    {
        var equalsIndex = segment.IndexOf('=', StringComparison.Ordinal);
        return equalsIndex >= 0 ? segment[..equalsIndex] : segment;
    }

    internal static GeoJsonPage ParsePage(string body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("features", out var featureArray)
            || featureArray.ValueKind != JsonValueKind.Array)
        {
            throw new DagSourceIncompleteReadException(
                "Upstream GeoJSON response must be a JSON object containing a 'features' array.");
        }

        var features = new List<DagSourceFeature>();
        string? firstFeatureRaw = null;
        string? nextLink = null;
        long? numberMatched = null;
        var responseSrid = ParseCrsSrid(root);

        foreach (var feature in featureArray.EnumerateArray())
        {
            firstFeatureRaw ??= feature.GetRawText();
            features.Add(ProjectFeature(feature, responseSrid));
        }

        if (root.TryGetProperty("numberMatched", out var matched)
            && matched.ValueKind == JsonValueKind.Number
            && matched.TryGetInt64(out var matchedValue))
        {
            numberMatched = matchedValue;
        }

        if (root.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
        {
            nextLink = links.EnumerateArray()
                .Select(link =>
                    link.TryGetProperty("rel", out var rel) &&
                    rel.ValueKind == JsonValueKind.String &&
                    string.Equals(rel.GetString(), "next", StringComparison.OrdinalIgnoreCase) &&
                    link.TryGetProperty("href", out var href) &&
                    href.ValueKind == JsonValueKind.String
                        ? href.GetString()
                        : null)
                .FirstOrDefault(href => href is not null);
        }

        return new GeoJsonPage(features, firstFeatureRaw, nextLink, numberMatched);
    }

    internal static int? ParseCrsSrid(JsonElement root)
    {
        if (root.TryGetProperty("crs", out var crs)
            && crs.ValueKind == JsonValueKind.Object
            && crs.TryGetProperty("properties", out var properties)
            && properties.ValueKind == JsonValueKind.Object
            && properties.TryGetProperty("name", out var name)
            && name.ValueKind == JsonValueKind.String
            && CrsIdentifier.TryParseEpsgCode(name.GetString(), out var srid))
        {
            return srid;
        }

        return null;
    }

    private static DagSourceFeature ProjectFeature(JsonElement feature, int? responseSrid)
    {
        string? geometryGeoJson = null;
        if (feature.TryGetProperty("geometry", out var geometry)
            && geometry.ValueKind == JsonValueKind.Object)
        {
            geometryGeoJson = geometry.GetRawText();
        }

        var attributes = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (feature.TryGetProperty("properties", out var properties)
            && properties.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in properties.EnumerateObject())
            {
                attributes[property.Name] = ConvertScalar(property.Value);
            }
        }

        return new DagSourceFeature
        {
            GeometryGeoJson = geometryGeoJson,
            Srid = responseSrid,
            Attributes = attributes
        };
    }

    private static object? ConvertScalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        // Box before the conditional can promote Int64 to Double and round large IDs.
        JsonValueKind.Number => value.TryGetInt64(out var l) ? (object)l : value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => value.GetRawText()
    };

    private static void ApplyBasicAuth(
        HttpRequestMessage request, (string? Username, DestinationBoundSecret? Password) credentials)
    {
        if (string.IsNullOrWhiteSpace(credentials.Username) || credentials.Password is null)
        {
            return;
        }

        var password = credentials.Password.RevealFor(request.RequestUri);
        request.Headers.Authorization = BasicAuthenticationHeader.Create(credentials.Username, password);
    }
}

internal sealed record GeoJsonPage(
    IReadOnlyList<DagSourceFeature> Features,
    string? FirstFeatureRaw,
    string? NextLink,
    long? NumberMatched);
