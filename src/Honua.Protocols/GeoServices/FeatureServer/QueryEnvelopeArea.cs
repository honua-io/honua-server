// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal readonly record struct QueryEnvelope
{
    public required double MinX { get; init; }

    public required double MinY { get; init; }

    public required double MaxX { get; init; }

    public required double MaxY { get; init; }
}

internal static class QueryEnvelopeArea
{
    private const double EarthRadiusKm = 6371.0088;
    private const double WebMercatorRadiusMeters = 6378137.0;

    // Null when the CRS is projected and its linear unit cannot be resolved.
    public static double? AreaSqKm(QueryEnvelope envelope, SpatialReference spatialReference)
    {
        if (spatialReference.IsGeographic)
        {
            return GeographicAreaSqKm(envelope);
        }

        if (spatialReference.Wkid == SpatialReference.WebMercator.Wkid)
        {
            return GeographicAreaSqKm(WebMercatorToGeographic(envelope));
        }

        if (CrsLinearUnitFactor.LinearUnitFromWkt(spatialReference.Wkt) is not { } metersPerUnit)
        {
            return null;
        }

        var width = Math.Abs(envelope.MaxX - envelope.MinX);
        var height = Math.Abs(envelope.MaxY - envelope.MinY);
        return width * height * metersPerUnit * metersPerUnit / 1_000_000.0;
    }

    // Web Mercator stretches area away from the equator, so the planar width times height overstates
    // ground area (about 1.7 times at 40 degrees latitude). The envelope edges map exactly to a
    // longitude and latitude band on the sphere, whose area is the ground area.
    private static QueryEnvelope WebMercatorToGeographic(QueryEnvelope envelope)
        => new QueryEnvelope
        {
            MinX = RadiansToDegrees(envelope.MinX / WebMercatorRadiusMeters),
            MinY = WebMercatorLatitude(envelope.MinY),
            MaxX = RadiansToDegrees(envelope.MaxX / WebMercatorRadiusMeters),
            MaxY = WebMercatorLatitude(envelope.MaxY),
        };

    private static double WebMercatorLatitude(double y)
        => RadiansToDegrees(Math.Atan(Math.Sinh(y / WebMercatorRadiusMeters)));

    private static double GeographicAreaSqKm(QueryEnvelope envelope)
    {
        var minLatRad = DegreesToRadians(Math.Clamp(Math.Min(envelope.MinY, envelope.MaxY), -90.0, 90.0));
        var maxLatRad = DegreesToRadians(Math.Clamp(Math.Max(envelope.MinY, envelope.MaxY), -90.0, 90.0));

        var longitudeSpan = envelope.MaxX >= envelope.MinX
            ? envelope.MaxX - envelope.MinX
            : (360.0 - envelope.MinX) + envelope.MaxX;
        var longitudeSpanRad = DegreesToRadians(Math.Clamp(Math.Abs(longitudeSpan), 0.0, 360.0));

        var sphericalBand = Math.Abs(Math.Sin(maxLatRad) - Math.Sin(minLatRad));
        return EarthRadiusKm * EarthRadiusKm * sphericalBand * longitudeSpanRad;
    }

    private static double DegreesToRadians(double degrees) => degrees * Math.PI / 180.0;

    private static double RadiansToDegrees(double radians) => radians * 180.0 / Math.PI;
}
