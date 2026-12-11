// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Server.Tests.Features.ProtocolParity;

public enum ParityFieldKind
{
    Text,
    WholeNumber,
    Timestamp,
    Date,
}

// Name is the published field name every protocol answers with; publishing turns a source column name
// with spaces into an underscored field name, so such a column states its source name separately.
public sealed record ParityField(string Name, string SqlType, ParityFieldKind Kind, string? SourceColumn = null)
{
    public string Column => SourceColumn ?? Name;
}

public sealed record ParityVertex(double X, double Y, double? Z = null);

public sealed record ParitySeedFeature(long Id, string Wkt, IReadOnlyList<ParityVertex> Vertices, IReadOnlyDictionary<string, object?> Attributes);

public sealed record ParityBbox(double MinX, double MinY, double MaxX, double MaxY)
{
    public static readonly ParityBbox World = new(-180, -90, 180, 90);

    public string ToCsv() => string.Join(',', new[] { MinX, MinY, MaxX, MaxY }.Select(static value => value.ToString("R", CultureInfo.InvariantCulture)));

    public string ToWktPolygon() => string.Create(CultureInfo.InvariantCulture,
        $"POLYGON(({MinX} {MinY}, {MaxX} {MinY}, {MaxX} {MaxY}, {MinX} {MaxY}, {MinX} {MinY}))");
}

// One published layer of the parity fixture: its source table, its seed rows and the expected answer to
// every logical query. Vertices are stated in EPSG:4326 (lon/lat) whatever the storage CRS.
public sealed record ParityLayer(
    string Key,
    string GeometryType,
    int StorageSrid,
    bool HasZ,
    IReadOnlyList<ParityField> Fields,
    IReadOnlyList<ParitySeedFeature> Features,
    ParityBbox SubsetBbox)
{
    public const string IdField = "id";
    public const string NameField = "name";
    public const string PopulationField = "population";
    public const int PopulationThreshold = 1000;
    public const long SingleFeatureId = 2;

    public string ColumnType => $"geometry({GeometryType}{(HasZ ? "Z" : string.Empty)},{StorageSrid})";

    public IEnumerable<string> SourceColumnNames => Fields.Select(static column => column.Column).Prepend(IdField);

    public IReadOnlyList<long> IdsInside(ParityBbox bbox) => Features
        .Where(feature => feature.Vertices.Any(vertex =>
            vertex.X >= bbox.MinX && vertex.X <= bbox.MaxX && vertex.Y >= bbox.MinY && vertex.Y <= bbox.MaxY))
        .Select(static feature => feature.Id)
        .ToArray();

    public IReadOnlyList<long> IdsAbovePopulationThreshold() => Features
        .Where(static feature => feature.Attributes[PopulationField] is int population && population > PopulationThreshold)
        .Select(static feature => feature.Id)
        .ToArray();
}

public static class ParityLayers
{
    private static readonly ParityField Name = new(ParityLayer.NameField, "text", ParityFieldKind.Text);
    private static readonly ParityField Population = new(ParityLayer.PopulationField, "integer", ParityFieldKind.WholeNumber);
    private static readonly ParityBbox Oahu = new(-158.3, 21.2, -157.6, 21.75);

    public static readonly ParityLayer ElevatedPoints = new(
        "z_point",
        "Point",
        4326,
        HasZ: true,
        [Name, Population],
        [
            Point(1, -157.8583, 21.3069, 4.5, "Honolulu", 345064),
            Point(2, -156.2533, 20.7097, 3055.0, "Haleakala", 0),
            Point(3, -155.0868, 19.7241, 12.25, "Hilo", 44186),
        ],
        Oahu);

    public static readonly ParityLayer ElevatedLines = new(
        "z_line",
        "LineString",
        4326,
        HasZ: true,
        [Name, Population],
        [
            Path(1, "LineString", ("Nimitz", 120), (-157.95, 21.33, 1.5), (-157.90, 21.31, 2.5), (-157.86, 21.30, 3.5)),
            Path(2, "LineString", ("Saddle", 2400), (-155.55, 19.70, 1200.0), (-155.40, 19.68, 1950.75)),
        ],
        Oahu);

    public static readonly ParityLayer ElevatedPolygons = new(
        "z_polygon",
        "Polygon",
        4326,
        HasZ: true,
        [Name, Population],
        [
            Path(1, "Polygon", ("Kakaako", 7500), (-157.87, 21.29, 1.0), (-157.85, 21.29, 2.0), (-157.85, 21.31, 3.0), (-157.87, 21.31, 4.0), (-157.87, 21.29, 1.0)),
            Path(2, "Polygon", ("Kilauea", 0), (-155.29, 19.40, 1100.0), (-155.25, 19.40, 1150.0), (-155.27, 19.43, 1200.0), (-155.29, 19.40, 1100.0)),
        ],
        Oahu);

    public static readonly ParityLayer ProjectedPoints = new(
        "mercator",
        "Point",
        3857,
        HasZ: false,
        [Name, Population],
        [
            Point(1, -157.8583, 21.3069, null, "Honolulu", 345064),
            Point(2, -156.2533, 20.7097, null, "Haleakala", 0),
            Point(3, -155.0868, 19.7241, null, "Hilo", 44186),
        ],
        Oahu);

    public static readonly ParityLayer UtmPoints = new(
        "utm",
        "Point",
        26904,
        HasZ: false,
        [Name, Population],
        [
            Point(1, -157.8583, 21.3069, null, "Honolulu", 345064),
            Point(2, -156.2533, 20.7097, null, "Haleakala", 0),
            Point(3, -155.0868, 19.7241, null, "Hilo", 44186),
        ],
        Oahu);

    public static readonly ParityLayer AttributeVariety = new(
        "attributes",
        "Point",
        4326,
        HasZ: false,
        [
            Name,
            Population,
            new("street_name", "text", ParityFieldKind.Text, SourceColumn: "street name"),
            new("größe", "integer", ParityFieldKind.WholeNumber),
            new("observed_at", "timestamptz", ParityFieldKind.Timestamp, SourceColumn: "observed at"),
            new("survey_date", "date", ParityFieldKind.Date),
        ],
        [
            Point(1, -157.8167, 21.3000, null, "Mānoa", 900, ("street_name", "Ōʻahu Ave"), ("größe", 12),
                ("observed_at", new DateTimeOffset(2024, 3, 1, 10, 15, 30, TimeSpan.Zero)), ("survey_date", new DateOnly(2024, 2, 29))),
            Point(2, -46.6333, -23.5505, null, "São Paulo", 12325232, ("street_name", null), ("größe", null),
                ("observed_at", null), ("survey_date", null)),
            Point(3, 8.5417, 47.3769, null, "Zürich ☕", 421878, ("street_name", "Bahnhofstraße 1"), ("größe", 7),
                ("observed_at", new DateTimeOffset(1999, 12, 31, 23, 59, 59, TimeSpan.Zero)), ("survey_date", new DateOnly(2000, 1, 1))),
        ],
        Oahu);

    public static readonly IReadOnlyList<ParityLayer> All =
        [ElevatedPoints, ElevatedLines, ElevatedPolygons, ProjectedPoints, UtmPoints, AttributeVariety];

    public static ParityLayer Get(string key) => All.Single(layer => layer.Key == key);

    private static ParitySeedFeature Point(
        long id, double x, double y, double? z, string name, int population, params (string Name, object? Value)[] extras)
    {
        (string Name, object? Value)[] attributes =
            [(ParityLayer.NameField, name), (ParityLayer.PopulationField, population), .. extras];
        var position = z is null
            ? Invariant($"{x} {y}")
            : Invariant($"{x} {y} {z}");
        return new(id, $"POINT{(z is null ? string.Empty : " Z")} ({position})", [new(x, y, z)], ToAttributes(attributes));
    }

    private static ParitySeedFeature Path(long id, string kind, (string Name, int Population) attributes, params (double X, double Y, double Z)[] vertices)
    {
        var positions = string.Join(", ", vertices.Select(static vertex => Invariant($"{vertex.X} {vertex.Y} {vertex.Z}")));
        var wkt = kind == "Polygon" ? $"POLYGON Z (({positions}))" : $"LINESTRING Z ({positions})";
        return new(
            id,
            wkt,
            vertices.Select(static vertex => new ParityVertex(vertex.X, vertex.Y, vertex.Z)).ToArray(),
            ToAttributes([(ParityLayer.NameField, attributes.Name), (ParityLayer.PopulationField, attributes.Population)]));
    }

    private static Dictionary<string, object?> ToAttributes(IEnumerable<(string Name, object? Value)> attributes)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in attributes)
        {
            values[name] = value;
        }

        return values;
    }

    private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
