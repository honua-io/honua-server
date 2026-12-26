// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Shared.Models;

namespace Honua.Protocols.GeoServices.NAServer;

internal static partial class NAServerParameterTranslation
{
    internal static int ParseOutSr(IReadOnlyDictionary<string, string> parameters)
        => SpatialReferenceExtensions.NormalizeWebMercatorSrid(
            ParseSpatialReference(parameters, "outSR", preferLatestWkid: true) ?? DefaultSrid);

    // Input ordinates use the spatial reference declared on the features the operation consumes, latestWkid wins over a legacy wkid PostGIS cannot transform, Web Mercator alias 102100 resolves to EPSG:3857, and conflicting declarations are rejected.
    private static int ParseInSr(
        IReadOnlyDictionary<string, string> parameters,
        int outSrid,
        params string[] inputParameters)
    {
        var explicitInSr = ParseSpatialReference(parameters, "inSR", preferLatestWkid: true);
        int? declaredSrid = null;
        string? declaredBy = null;
        foreach (var parameterName in inputParameters.Concat(BarrierParameters))
        {
            foreach (var srid in ReadDeclaredSpatialReferences(GetValue(parameters, parameterName), parameterName))
            {
                if (declaredSrid is { } existing && existing != srid)
                {
                    throw new NAServerParameterException(
                        $"'{parameterName}' declares spatial reference {srid} but '{declaredBy}' declares {existing}; " +
                        "all input geometries must share one spatial reference.");
                }

                declaredSrid = srid;
                declaredBy ??= parameterName;
            }
        }

        if (declaredSrid is { } declared)
        {
            if (explicitInSr is { } inSr && SpatialReferenceExtensions.NormalizeWebMercatorSrid(inSr) != declared)
            {
                throw new NAServerParameterException(
                    $"'inSR' {inSr} conflicts with spatial reference {declared} declared by '{declaredBy}'.");
            }

            return declared;
        }

        return SpatialReferenceExtensions.NormalizeWebMercatorSrid(explicitInSr ?? outSrid);
    }

    private static readonly string[] BarrierParameters = ["barriers", "polylineBarriers", "polygonBarriers"];

    private static List<int> ReadDeclaredSpatialReferences(string? value, string parameterName)
    {
        var declared = new List<int>();
        if (string.IsNullOrWhiteSpace(value) || value.TrimStart()[0] != '{')
        {
            return declared;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(value);
        }
        catch (JsonException)
        {
            return declared;
        }

        using (doc)
        {
            var root = doc.RootElement;
            AddDeclared(root);
            if (root.TryGetProperty("features", out var features) && features.ValueKind == JsonValueKind.Array)
            {
                foreach (var geometry in features.EnumerateArray()
                             .Where(static feature => feature.ValueKind == JsonValueKind.Object)
                             .Select(static feature => feature.TryGetProperty("geometry", out var geometry) ? geometry : default))
                {
                    AddDeclared(geometry);
                }
            }

            if (root.TryGetProperty("geometries", out var geometries) && geometries.ValueKind == JsonValueKind.Array)
            {
                foreach (var geometry in geometries.EnumerateArray())
                {
                    AddDeclared(geometry);
                }
            }
        }

        return declared;

        void AddDeclared(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object ||
                !element.TryGetProperty("spatialReference", out var spatialReference) ||
                spatialReference.ValueKind == JsonValueKind.Null)
            {
                return;
            }

            if (!TryReadWkid(spatialReference, preferLatestWkid: true, out var wkid))
            {
                throw new NAServerParameterException(
                    $"'{parameterName}' spatialReference must carry a positive 'wkid' or 'latestWkid'.");
            }

            declared.Add(SpatialReferenceExtensions.NormalizeWebMercatorSrid(wkid));
        }
    }

    private static int? ParseSpatialReference(
        IReadOnlyDictionary<string, string> parameters,
        string key,
        bool preferLatestWkid = false)
    {
        var value = GetValue(parameters, key);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bare) && bare > 0)
        {
            return bare;
        }

        if (trimmed[0] == '{')
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (TryReadWkid(doc.RootElement, preferLatestWkid, out var wkid))
                {
                    return wkid;
                }
            }
            catch (JsonException)
            {
                throw new NAServerParameterException(
                    $"'{key}' value '{value}' is not a valid WKID or spatial-reference object.");
            }
        }

        throw new NAServerParameterException(
            $"'{key}' value '{value}' is not a valid WKID or spatial-reference object.");
    }

    // latestWkid is read before wkid because a legacy GSR wkid such as 102067 has no PostGIS transform.
    private static bool TryReadWkid(JsonElement spatialReference, bool preferLatestWkid, out int wkid)
    {
        wkid = 0;
        if (spatialReference.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        ReadOnlySpan<string> names = preferLatestWkid ? ["latestWkid", "wkid"] : ["wkid", "latestWkid"];
        foreach (var name in names)
        {
            if (spatialReference.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out var parsed) && parsed > 0)
            {
                wkid = parsed;
                return true;
            }
        }

        return false;
    }
}
