// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal static class ODataCrsUtilities
{
    private const string CrsTypeName = "name";

    public static async ValueTask<AxisOrder> ResolveAxisOrderAsync(
        ICrsRegistry crsRegistry,
        int? srid,
        CancellationToken cancellationToken)
    {
        if (!srid.HasValue || srid.Value <= 0)
        {
            return AxisOrder.EastNorth;
        }

        var definition = await crsRegistry.ResolveBySridAsync(srid.Value, cancellationToken).ConfigureAwait(false);
        var axisOrder = definition?.AxisOrder ?? AxisOrder.EastNorth;
        return axisOrder == AxisOrder.NorthEast ? AxisOrder.EastNorth : axisOrder;
    }

    public static ValueTask<(bool IsValid, CrsDefinition? Definition, string? ErrorMessage)> TryResolveGeometryCrsAsync(
        ICrsRegistry crsRegistry,
        ODataSpatialGeometry? geometry,
        CancellationToken cancellationToken)
        => TryResolveGeometryCrsAsync(crsRegistry, geometry, null, cancellationToken);

    public static async ValueTask<(bool IsValid, CrsDefinition? Definition, string? ErrorMessage)> TryResolveGeometryCrsAsync(
        ICrsRegistry crsRegistry,
        ODataSpatialGeometry? geometry,
        int? requiredSrid,
        CancellationToken cancellationToken)
    {
        if (geometry?.Crs == null)
        {
            return (true, null, null);
        }

        if (!string.IsNullOrWhiteSpace(geometry.Crs.Type) &&
            !string.Equals(geometry.Crs.Type, CrsTypeName, StringComparison.OrdinalIgnoreCase))
        {
            return (false, null, "CRS type must be 'name'.");
        }

        var crsName = geometry.Crs.Properties?.Name;
        if (string.IsNullOrWhiteSpace(crsName))
        {
            return (false, null, "CRS name is required.");
        }

        var normalizedCrsName = NormalizeCrsIdentifier(crsName);
        var definition = await crsRegistry.ResolveAsync(normalizedCrsName, cancellationToken).ConfigureAwait(false);
        if (!definition.HasValue && !string.Equals(normalizedCrsName, crsName, StringComparison.Ordinal))
        {
            definition = await crsRegistry.ResolveAsync(crsName, cancellationToken).ConfigureAwait(false);
        }

        if (!definition.HasValue && CrsIdentifier.TryParseEpsgCode(CrsIdentifier.Unwrap(crsName), out var parsedSrid))
        {
            definition = await crsRegistry.ResolveBySridAsync(parsedSrid, cancellationToken).ConfigureAwait(false);
        }

        if (!definition.HasValue)
        {
            return (false, null, $"Unsupported geometry CRS '{crsName}'.");
        }

        if (requiredSrid.HasValue && requiredSrid.Value > 0 && definition.Value.Srid != requiredSrid.Value)
        {
            return (false, null, $"Geometry CRS SRID {definition.Value.Srid} does not match layer SRID {requiredSrid.Value}.");
        }

        var normalizedDefinition = definition.Value with
        {
            AxisOrder = definition.Value.AxisOrder == AxisOrder.NorthEast ? AxisOrder.EastNorth : definition.Value.AxisOrder
        };

        return (true, normalizedDefinition, null);
    }

    public static void SetFeatureResponseHeaders(HttpContext context, int? srid)
    {
        ODataUtilityService.SetODataHeaders(context);
        SetContentCrsHeader(context, srid);
    }

    public static void SetContentCrsHeader(HttpContext context, int? srid)
    {
        if (srid is > 0)
        {
            context.Response.Headers["Content-Crs"] = GeoParquetFeatureWriter.FormatContentCrsHeader(srid.Value);
        }
    }

    internal static string NormalizeCrsIdentifier(string crsName)
    {
        var unwrapped = CrsIdentifier.Unwrap(crsName);
        if (CrsIdentifier.IsCrs84(unwrapped))
        {
            return "http://www.opengis.net/def/crs/OGC/1.3/CRS84";
        }

        if (unwrapped.StartsWith("SRID=", StringComparison.OrdinalIgnoreCase))
        {
            unwrapped = unwrapped["SRID=".Length..];
        }

        if (CrsIdentifier.TryParseEpsgCode(unwrapped, out var srid))
        {
            return $"EPSG:{srid}";
        }

        return unwrapped;
    }
}
