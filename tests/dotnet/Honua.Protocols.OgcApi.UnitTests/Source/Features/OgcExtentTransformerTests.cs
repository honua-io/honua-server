// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

public sealed class OgcExtentTransformerTests
{
    [UnitTest]
    public void TryTransformToCrs84_WithWebMercatorOrigin_ReturnsLonLat()
    {
        var success = OgcExtentTransformer.TryTransformToCrs84(0d, 0d, 3857, out var coordinate);

        success.Should().BeTrue();
        coordinate.Lon.Should().BeApproximately(0d, 1e-9);
        coordinate.Lat.Should().BeApproximately(0d, 1e-9);
    }

    [UnitTest]
    public void ExpandCrs84Outward_ContainsRoundedWebMercatorVertices()
    {
        // Candidate 532565b: EPSG:3857 points whose CRS84 image, rounded to the default
        // 8-decimal GeoJSON precision, falls outside the unpadded envelope.
        (double X, double Y)[] storage =
        [
            (-8238310.24, 4970071.58),
            (-14226.63, 6711542.47)
        ];
        var transformed = storage
            .Select(point =>
            {
                OgcExtentTransformer.TryTransformToCrs84(point.X, point.Y, 3857, out var coordinate)
                    .Should().BeTrue();
                return coordinate;
            })
            .ToArray();
        var minLon = transformed.Min(point => point.Lon);
        var minLat = transformed.Min(point => point.Lat);
        var maxLon = transformed.Max(point => point.Lon);
        var maxLat = transformed.Max(point => point.Lat);

        var roundedOutside = transformed.Any(point =>
        {
            var lon = Math.Round(point.Lon, 8, MidpointRounding.AwayFromZero);
            var lat = Math.Round(point.Lat, 8, MidpointRounding.AwayFromZero);
            return lon < minLon || lat < minLat || lon > maxLon || lat > maxLat;
        });
        roundedOutside.Should().BeTrue();

        var padded = OgcExtentTransformer.ExpandCrs84Outward(minLon, minLat, maxLon, maxLat);
        foreach (var point in transformed)
        {
            var lon = Math.Round(point.Lon, 8, MidpointRounding.AwayFromZero);
            var lat = Math.Round(point.Lat, 8, MidpointRounding.AwayFromZero);
            lon.Should().BeGreaterThanOrEqualTo(padded.MinLon);
            lon.Should().BeLessThanOrEqualTo(padded.MaxLon);
            lat.Should().BeGreaterThanOrEqualTo(padded.MinLat);
            lat.Should().BeLessThanOrEqualTo(padded.MaxLat);
        }

        padded.MinLon.Should().BeGreaterThanOrEqualTo(-180d);
        padded.MaxLat.Should().BeLessThanOrEqualTo(90d);
    }

    [UnitTest]
    public void TryTransformToCrs84_WithUnsupportedSrid_ReturnsFalse()
    {
        var success = OgcExtentTransformer.TryTransformToCrs84(500_000d, 4_100_000d, 26910, out var coordinate);

        success.Should().BeFalse();
        coordinate.Should().Be(default((double Lon, double Lat)));
    }

    [UnitTest]
    public async Task TryTransformExtentToCrs84Async_WithUnsupportedSrid_UsesCoordinateTransformService()
    {
        var transformService = new StubCoordinateTransformService(
            transformedExtent: (-123.2, 37.6, -122.8, 38.1));

        var transformed = await OgcExtentTransformer.TryTransformExtentToCrs84Async(
            500_000d,
            4_100_000d,
            600_000d,
            4_200_000d,
            26910,
            transformService);

        transformed.Should().Be((-123.2, 37.6, -122.8, 38.1));
    }

    [UnitTest]
    public void ToFeatureExtent_WithInvalidCrs_ThrowsArgumentException()
    {
        var extent = new SpatialExtent
        {
            BoundingBox = ImmutableArray.Create(ImmutableArray.Create(1d, 2d, 3d, 4d)),
            Crs = "invalid-crs"
        };

        var act = () => extent.ToFeatureExtent();

        act.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    public void ToSrid_WithInvalidCrs_ThrowsFormatException()
    {
        var act = () => "invalid-crs".ToSrid();

        act.Should().Throw<FormatException>();
    }

    private sealed class StubCoordinateTransformService((double MinX, double MinY, double MaxX, double MaxY)? transformedExtent)
        : ICoordinateTransformService
    {
        public ValueTask<(double MinX, double MinY, double MaxX, double MaxY)?> TransformExtentAsync(
            double minX,
            double minY,
            double maxX,
            double maxY,
            int fromSrid,
            int toSrid,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(transformedExtent);

        public ValueTask<(double X, double Y)?> TransformPointAsync(
            double x,
            double y,
            int fromSrid,
            int toSrid,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<(double X, double Y)?>(null);
    }
}
