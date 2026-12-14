// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Server.Tests.Features.ProtocolParity;

// A position in the layer's storage CRS: longitude and latitude on EPSG:4326, easting and northing on
// EPSG:26910. Z, when present, is the height every write must keep.
public sealed record ParityPosition(double X, double Y, double? Z)
{
    private const int UtmZone10 = 10;

    public string Text => Format(X, Y);

    // WFS states EPSG:4326 positions latitude first, as the EPSG axis order does.
    public string NorthingFirstText => Format(Y, X);

    public string GeoJsonCoordinates => $"[{Text.Replace(' ', ',')}]";

    public ParityVertex ToGeographic(int storageSrid) => storageSrid == ParityNormalizer.Wgs84
        ? new ParityVertex(X, Y, Z)
        : UniversalTransverseMercator.ToGeographic(new ParityVertex(X, Y, Z), UtmZone10);

    private string Format(double first, double second) => Z is { } z
        ? string.Create(CultureInfo.InvariantCulture, $"{first} {second} {z}")
        : string.Create(CultureInfo.InvariantCulture, $"{first} {second}");
}

// One kind of layer every write protocol writes to: an editable copy of Source, created at Created and
// moved to Moved, both in Source's storage CRS.
public sealed record ParityWriteShape(string Key, ParityLayer Source)
{
    public required ParityPosition Created { get; init; }

    public required ParityPosition Moved { get; init; }

    // Published as a further layer of that shape's service, so its service layer index is neither 0 nor its catalog id.
    public string? SharesServiceWith { get; init; }

    public override string ToString() => Key;
}

public static class ParityWriteShapes
{
    public static readonly ParityWriteShape Plain = new("plain", ParityLayers.AttributeVariety)
    {
        Created = new(-122.4183, 37.7754, null),
        Moved = new(-122.2711, 37.8044, null),
    };

    public static readonly ParityWriteShape Projected = new("projected", ParityLayers.Utm10Points)
    {
        Created = new(543210.5, 4195432.25, null),
        Moved = new(543300.75, 4195500.5, null),
    };

    public static readonly ParityWriteShape Elevated = new("elevated", ParityLayers.ElevatedUtm10Points)
    {
        Created = new(543210.5, 4195432.25, 24.5),
        Moved = new(543300.75, 4195500.5, 2377.25),
    };

    public static readonly ParityWriteShape SharedService = new("shared_index", ParityLayers.Utm10Points)
    {
        Created = new(550000.25, 4180000.75, null),
        Moved = new(551000.5, 4181000.25, null),
        SharesServiceWith = Projected.Key,
    };

    public static readonly IReadOnlyList<ParityWriteShape> All = [Plain, Projected, Elevated, SharedService];

    public static ParityWriteShape Get(string key) => All.Single(shape => shape.Key == key);
}
