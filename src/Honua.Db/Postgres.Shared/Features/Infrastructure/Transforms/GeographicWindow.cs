// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.Infrastructure.Transforms;

// A longitude and latitude range in degrees. Longitudes may run past 180 so that a range over the antimeridian
// stays in one piece.
internal sealed record GeographicWindow(
    (double West, double East) Longitudes,
    (double South, double North) Latitudes)
{
    private const double PoleLimit = 89.5;

    internal static GeographicWindow World { get; } = new((-180, 180), (-90, 90));

    internal double West => Longitudes.West;

    internal double East => Longitudes.East;

    internal double South => Latitudes.South;

    internal double North => Latitudes.North;

    internal double Span => Math.Max(East - West, North - South);

    // Widened by the margin on every side, but no closer to a pole than the area itself reaches.
    internal GeographicWindow Widen(double margin)
    {
        var east = East < West ? East + 360 : East;
        return new(
            east - West + (2 * margin) >= 360 ? World.Longitudes : (West - margin, east + margin),
            (Math.Max(South - margin, Math.Min(South, -PoleLimit)), Math.Min(North + margin, Math.Max(North, PoleLimit))));
    }

    internal bool Contains(GeographicWindow other)
    {
        var (west, east) = (West, East);
        return other.South >= South && other.North <= North
               && Turns(other).Any(turned => turned.West >= west && turned.East <= east);
    }

    internal IEnumerable<GeographicWindow> Intersect(GeographicWindow other)
    {
        var (south, north) = (Math.Max(South, other.South), Math.Min(North, other.North));
        if (south > north)
        {
            yield break;
        }

        var turns = Turns(other);
        for (var index = 0; index < turns.Length; index++)
        {
            var turned = turns[index];
            var (west, east) = (Math.Max(West, turned.West), Math.Min(East, turned.East));
            if (index == 0 ? west <= east : west < east)
            {
                yield return new((west, east), (south, north));
            }
        }
    }

    // The range of the ring of points around a box. The longitudes of a ring around a pole do not return to
    // where they started, and the ring then holds every longitude up to that pole.
    internal static GeographicWindow AroundRing(ReadOnlySpan<double> longitudes, ReadOnlySpan<double> latitudes)
    {
        var (west, east, south, north) = (longitudes[0], longitudes[0], latitudes[0], latitudes[0]);
        var longitude = longitudes[0];
        for (var index = 1; index <= longitudes.Length; index++)
        {
            var next = index % longitudes.Length;
            longitude += Math.IEEERemainder(longitudes[next] - longitude, 360);
            (west, east) = (Math.Min(west, longitude), Math.Max(east, longitude));
            (south, north) = (Math.Min(south, latitudes[next]), Math.Max(north, latitudes[next]));
        }

        if (Math.Abs(longitude - longitudes[0]) < 180)
        {
            return new((west, east), (south, north));
        }

        return south + north >= 0 ? new(World.Longitudes, (south, World.North)) : new(World.Longitudes, (World.South, north));
    }

    private static GeographicWindow[] Turns(GeographicWindow window)
        => [
            window,
            window with { Longitudes = (window.West - 360, window.East - 360) },
            window with { Longitudes = (window.West + 360, window.East + 360) },
        ];
}
