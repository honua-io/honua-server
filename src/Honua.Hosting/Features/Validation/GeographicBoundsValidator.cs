// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Infrastructure.Validation;

internal readonly record struct GeographicBoundsValidator(double LongitudeLimit, double LatitudeLimit, bool UsesDegrees)
{
    private const double RadiansPerDegree = Math.PI / 180d;

    public static GeographicBoundsValidator FromRadiansPerUnit(double? radiansPerUnit)
    {
        if (radiansPerUnit is not double factor || factor <= 0d || !double.IsFinite(factor)
            || Math.Abs(factor - RadiansPerDegree) < 1e-15)
        {
            return new GeographicBoundsValidator(180d, 90d, UsesDegrees: true);
        }

        // Allow one representable step for rounding during the unit conversion.
        return new GeographicBoundsValidator(
            Math.BitIncrement(Math.PI / factor),
            Math.BitIncrement((Math.PI / 2d) / factor),
            UsesDegrees: false);
    }

    public string? Validate(byte[] wkb, int srid)
    {
        Geometry parsed;
        try
        {
            parsed = new WKBReader().Read(wkb);
        }
        catch (Exception ex) when (ex is ArgumentException or ParseException
            or IOException or InvalidOperationException or IndexOutOfRangeException)
        {
            return null;
        }

        if (parsed.IsEmpty)
        {
            return null;
        }

        var finder = new OutOfRangeCoordinateFinder(this);
        parsed.Apply(finder);
        return finder.HasViolation
            ? FormatOutOfRangeMessage(finder.Longitude, finder.Latitude, srid)
            : null;
    }

    private string FormatOutOfRangeMessage(double longitude, double latitude, int srid)
    {
        var lonOut = !IsValidLongitude(longitude);
        var latOut = !IsValidLatitude(latitude);
        var lonText = longitude.ToString("G", CultureInfo.InvariantCulture);
        var latText = latitude.ToString("G", CultureInfo.InvariantCulture);
        var lonLimit = LongitudeLimit.ToString("G15", CultureInfo.InvariantCulture);
        var latLimit = LatitudeLimit.ToString("G15", CultureInfo.InvariantCulture);
        if (lonOut && latOut)
        {
            return $"Longitude {lonText} is outside [-{lonLimit}, {lonLimit}] and latitude {latText} is outside [-{latLimit}, {latLimit}] for geographic CRS EPSG:{srid}.";
        }

        return lonOut
            ? $"Longitude {lonText} is outside the valid range [-{lonLimit}, {lonLimit}] for geographic CRS EPSG:{srid}."
            : $"Latitude {latText} is outside the valid range [-{latLimit}, {latLimit}] for geographic CRS EPSG:{srid}.";
    }

    private bool IsValidLongitude(double value) => value >= -LongitudeLimit && value <= LongitudeLimit;

    private bool IsValidLatitude(double value) => value >= -LatitudeLimit && value <= LatitudeLimit;

    private sealed class OutOfRangeCoordinateFinder(GeographicBoundsValidator bounds) : ICoordinateSequenceFilter
    {
        public bool HasViolation { get; private set; }

        public double Longitude { get; private set; }

        public double Latitude { get; private set; }

        public bool Done => HasViolation;

        public bool GeometryChanged => false;

        public void Filter(CoordinateSequence seq, int i)
        {
            var x = seq.GetX(i);
            var y = seq.GetY(i);
            if (bounds.IsValidLongitude(x) && bounds.IsValidLatitude(y))
            {
                return;
            }

            HasViolation = true;
            Longitude = x;
            Latitude = y;
        }
    }
}
