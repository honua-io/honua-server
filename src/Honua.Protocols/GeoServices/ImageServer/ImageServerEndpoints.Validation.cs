// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Read-only GeoServices REST ImageServer surface; anonymous by design. POST
// variants of exportImage/identify/query/computeStatistics mirror the GET form
// and perform no server-side mutation. Each route group opts into
// AllowAnonymous explicitly so authorization-policy tooling can see the intent
// rather than treating it as an accidental gap.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Caching;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Middleware;
using Microsoft.Extensions.Primitives;
using Honua.Infrastructure.SharedCaching;

namespace Honua.Protocols.GeoServices.ImageServer;

internal static partial class ImageServerEndpoints
{
    private static bool TryReadJsonDouble(JsonElement obj, string propertyName, out double value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDouble(out value) && double.IsFinite(value))
                {
                    return true;
                }

                if (prop.Value.ValueKind == JsonValueKind.String &&
                    double.TryParse(prop.Value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                    double.IsFinite(value))
                {
                    return true;
                }
            }
        }

        value = 0;
        return false;
    }

    private static bool? TryGetBool(IReadOnlyDictionary<string, StringValues> values, string key)
        => bool.TryParse(ImageServerRequestValues.GetString(values, key), out var value) ? value : null;

    // geometry is optional here: a COG-only layer answers without one, and the handler refuses a
    // catalog layer whose request has none. A supplied geometry must be complete and valid.
    private static bool TryValidateComputeStatisticsHistogramsRequest(
        IReadOnlyDictionary<string, StringValues> values,
        out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(ImageServerRequestValues.GetString(values, "geometry")))
        {
            return true;
        }

        var geometryType = ImageServerRequestValues.GetString(values, "geometryType");
        if (string.IsNullOrWhiteSpace(geometryType))
        {
            error = "geometryType is required.";
            return false;
        }

        if (!TryValidateEsriGeometry(ImageServerRequestValues.GetString(values, "geometry"), geometryType, out error))
        {
            return false;
        }

        return true;
    }

    private static bool TryValidateGetSamplesRequest(
        IReadOnlyDictionary<string, StringValues> values,
        out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(ImageServerRequestValues.GetString(values, "geometry")))
        {
            error = "geometry is required.";
            return false;
        }

        return true;
    }

    private static bool TryValidateComputeClassStatisticsRequest(
        IReadOnlyDictionary<string, StringValues> values,
        out string? error)
    {
        error = null;

        var classDescriptions = ImageServerRequestValues.GetString(values, "classDescriptions");
        if (string.IsNullOrWhiteSpace(classDescriptions))
        {
            error = "classDescriptions is required.";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(classDescriptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("classes", out var classesElement) ||
                classesElement.ValueKind != JsonValueKind.Array)
            {
                error = "classDescriptions must be a JSON object containing a classes array.";
                return false;
            }
        }
        catch (JsonException)
        {
            error = "classDescriptions must be valid JSON.";
            return false;
        }

        return true;
    }

    private static bool TryValidateEsriGeometry(
        string? geometry,
        string geometryType,
        out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(geometry))
        {
            error = "geometry is required.";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(geometry);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "geometry must be a JSON object.";
                return false;
            }

            if (string.Equals(geometryType, "esriGeometryEnvelope", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasNumericProperty(document.RootElement, "xmin") ||
                    !HasNumericProperty(document.RootElement, "ymin") ||
                    !HasNumericProperty(document.RootElement, "xmax") ||
                    !HasNumericProperty(document.RootElement, "ymax"))
                {
                    error = "geometry must be an envelope JSON object with xmin, ymin, xmax, and ymax.";
                    return false;
                }

                return true;
            }

            if (string.Equals(geometryType, "esriGeometryPolygon", StringComparison.OrdinalIgnoreCase))
            {
                if (!document.RootElement.TryGetProperty("rings", out var ringsElement) ||
                    ringsElement.ValueKind != JsonValueKind.Array)
                {
                    error = "geometry must be a polygon JSON object with rings.";
                    return false;
                }

                return true;
            }

            error = "geometryType must be esriGeometryEnvelope or esriGeometryPolygon.";
            return false;
        }
        catch (JsonException)
        {
            error = "geometry must be valid JSON.";
            return false;
        }
    }

    private static bool HasNumericProperty(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.Number;

    private static IResult CreateUnsupportedJsonFormatResult(HttpContext context)
        => StandardErrorHelpers.CreateBadRequest(context, "Only JSON format is supported. Use f=json or f=pjson");

    private static IResult CreateUnsupportedExportFormatResult(HttpContext context)
        => StandardErrorHelpers.CreateBadRequest(context, "Only JSON and image formats are supported. Use f=json, f=pjson, or f=image");
}
