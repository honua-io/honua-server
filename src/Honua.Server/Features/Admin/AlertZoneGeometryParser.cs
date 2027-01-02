// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Geometries;
using Honua.Server.Features.Admin.Models;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Features.Admin;

internal static class AlertZoneGeometryParser
{
    private static readonly WKBReader _wkbReader = new();
    private static readonly GeometryWkbWriter _wkbWriter = new();

    public static bool TryParseWkt(
        string? wkt,
        int srid,
        IGeometryService geometryService,
        out byte[]? wkb,
        out string error)
    {
        if (string.IsNullOrWhiteSpace(wkt))
        {
            wkb = null;
            error = "Zone WKT geometry is required.";
            return false;
        }

        try
        {
            wkb = geometryService.ConvertWktToWkb(wkt, srid);
            if (wkb is null)
            {
                error = "Invalid WKT geometry.";
                return false;
            }

            Geometry geometry = _wkbReader.Read(wkb);
            geometry.SRID = srid;

            if (geometry is Polygon polygon)
            {
                geometry = new MultiPolygon(new[] { polygon }) { SRID = srid };
            }

            if (geometry is not MultiPolygon)
            {
                wkb = null;
                error = "Zone geometry must be Polygon or MultiPolygon.";
                return false;
            }

            if (geometry.IsEmpty)
            {
                wkb = null;
                error = "Zone geometry must not be empty.";
                return false;
            }

            wkb = _wkbWriter.Write(geometry);
            error = string.Empty;
            return true;
        }
        catch (ArgumentException ex)
        {
            wkb = null;
            error = ex.Message;
            return false;
        }
        catch (ParseException)
        {
            wkb = null;
            error = "Invalid WKT geometry.";
            return false;
        }
    }

    public static async Task<(AlertZoneDefinition? Zone, string? Error, bool NotFound)> ResolveZoneForUpdateAsync(
        (long ZoneId, AlertZoneRequest Request) input,
        (IAlertAdminStore Store, IGeometryService GeometryService) services,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(input.Request.Wkt))
        {
            var existing = await services.Store.GetZoneAsync(input.ZoneId, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                return (null, null, true);
            }

            var (preserved, preserveError) = CreateZonePreservingGeometry(input.ZoneId, input.Request, existing);
            return (preserved, preserveError, false);
        }

        return TryParseZoneDefinition(input.ZoneId, input.Request, services.GeometryService);
    }

    public static (AlertZoneDefinition? Zone, string? Error, bool NotFound) TryParseZoneDefinition(
        long zoneId,
        AlertZoneRequest request,
        IGeometryService geometryService)
    {
        if (string.IsNullOrWhiteSpace(request.ServiceId))
        {
            return (null, "ServiceId is required.", false);
        }

        if (string.IsNullOrWhiteSpace(request.ZoneName))
        {
            return (null, "ZoneName is required.", false);
        }

        if (!TryParseWkt(request.Wkt, request.Srid ?? 4326, geometryService, out var geometry, out var error))
        {
            return (null, error, false);
        }

        return (BuildZone(zoneId, request, (geometry, request.Srid ?? 4326)), null, false);
    }

    public static async Task<(string CanonicalServiceId, string? UnknownServiceWarning)> ResolveRuleServiceIdAsync(
        HttpContext context,
        string serviceId,
        CancellationToken cancellationToken)
    {
        var graphProvider = context.RequestServices.GetService<IMetadataV2GraphProvider>();
        if (graphProvider is null)
        {
            return (serviceId, null);
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot.Graph.Services.Count == 0)
        {
            return (serviceId, null);
        }

        var matched = snapshot.Graph.Services.FirstOrDefault(service =>
            string.Equals(service.Metadata.Name, serviceId, StringComparison.OrdinalIgnoreCase));
        if (matched is not null)
        {
            return (matched.Metadata.Name, null);
        }

        return (serviceId, $"Service '{serviceId}' was not found in the service catalog; the rule will not evaluate until a matching service is published.");
    }

    public static void ValidateZoneHasGeometry(AlertZoneDefinition zone, string message, List<string> errors)
    {
        if (zone.Geometry is null || zone.Geometry.Length == 0)
        {
            errors.Add(message);
        }
    }

    private static (AlertZoneDefinition? Zone, string? Error) CreateZonePreservingGeometry(
        long zoneId,
        AlertZoneRequest request,
        AlertZoneDefinition existing)
    {
        if (string.IsNullOrWhiteSpace(request.ServiceId))
        {
            return (null, "ServiceId is required.");
        }

        if (string.IsNullOrWhiteSpace(request.ZoneName))
        {
            return (null, "ZoneName is required.");
        }

        if (existing.Geometry is null || existing.Geometry.Length == 0)
        {
            return (null, "Zone WKT geometry is required.");
        }

        return (BuildZone(zoneId, request, (existing.Geometry, existing.GeometrySrid)), null);
    }

    private static AlertZoneDefinition BuildZone(
        long zoneId,
        AlertZoneRequest request,
        (byte[]? Geometry, int? GeometrySrid) spatial)
        => new()
        {
            ZoneId = zoneId,
            ServiceId = request.ServiceId.Trim(),
            ZoneName = request.ZoneName.Trim(),
            Geometry = spatial.Geometry,
            GeometrySrid = spatial.GeometrySrid,
            Metadata = (request.Metadata ?? new Dictionary<string, string?>()).ToImmutableDictionary(StringComparer.OrdinalIgnoreCase),
            IsActive = request.IsActive
        };
}
