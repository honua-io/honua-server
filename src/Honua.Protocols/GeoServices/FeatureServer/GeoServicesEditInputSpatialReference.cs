// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer;

// inSR names the spatial reference of edit geometries that carry none of their own.
internal static class GeoServicesEditInputSpatialReference
{
    private const string InvalidInSrMessage = "inSR must be a well-known ID or a spatial reference object with a wkid.";

    public static bool TryApply(ApplyEditsRequest request, [NotNullWhen(false)] out string? error)
        => TryApply(request.InSr, (request.Adds ?? []).Concat(request.Updates ?? []), out error);

    public static bool TryApply(ServiceLayerEdits[] layerEdits, string? inSr, [NotNullWhen(false)] out string? error)
        => TryApply(inSr, layerEdits.SelectMany(static layer => (layer.Adds ?? []).Concat(layer.Updates ?? [])), out error);

    private static bool TryApply(string? inSr, IEnumerable<GeoServicesFeature> features, [NotNullWhen(false)] out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(inSr))
        {
            return true;
        }

        var inputSpatialReference = Parse(inSr.Trim());
        if (inputSpatialReference is null)
        {
            error = InvalidInSrMessage;
            return false;
        }

        var geometries = features.Select(static feature => feature.Geometry).OfType<GeoServicesGeometry>();
        foreach (var geometry in geometries.Where(static geometry => geometry.SpatialReference is null))
        {
            geometry.SpatialReference = inputSpatialReference;
        }

        return true;
    }

    private static GeoServicesSpatialReference? Parse(string value)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var wkid))
        {
            return wkid > 0 ? new GeoServicesSpatialReference { Wkid = wkid } : null;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize(value, FeatureServerJsonContext.Default.GeoServicesSpatialReference);
            return parsed is { Wkid: > 0 } or { LatestWkid: > 0 } ? parsed : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
