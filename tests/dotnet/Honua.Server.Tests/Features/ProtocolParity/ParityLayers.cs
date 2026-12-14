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
public sealed record ParityField(string Name, string SqlType, ParityFieldKind Kind)
{
    public string? SourceColumn { get; init; }

    public string Column => SourceColumn ?? Name;
}

public sealed record ParityVertex(double X, double Y, double? Z = null)
{
    public string ToWktPosition() => Z is { } z
        ? string.Create(CultureInfo.InvariantCulture, $"{X} {Y} {z}")
        : string.Create(CultureInfo.InvariantCulture, $"{X} {Y}");
}

public sealed record ParitySeedFeature(long Id, IReadOnlyList<ParityVertex> Vertices, IReadOnlyDictionary<string, object?> Attributes);

public sealed record ParityBbox(ParityVertex Min, ParityVertex Max)
{
    public static readonly ParityBbox World = new(new ParityVertex(-180, -90), new ParityVertex(180, 90));

    public bool Contains(ParityVertex vertex)
        => vertex.X >= Min.X && vertex.X <= Max.X && vertex.Y >= Min.Y && vertex.Y <= Max.Y;

    public IReadOnlyList<ParityVertex> Ring() => [Min, new(Max.X, Min.Y), Max, new(Min.X, Max.Y), Min];

    public string ToCsv() => string.Join(',', new[] { Min.X, Min.Y, Max.X, Max.Y }.Select(static value => value.ToString("R", CultureInfo.InvariantCulture)));

    public string ToWktPolygon() => $"POLYGON(({string.Join(", ", Ring().Select(static corner => corner.ToWktPosition()))}))";
}

// One published layer of the parity fixture: its source table, its seed rows and the expected answer to
// every logical query. Vertices are stated in EPSG:4326 (lon/lat) whatever the storage CRS.
public sealed record ParityLayer
{
    public const string IdField = "id";
    public const string NameField = "name";
    public const string PopulationField = "population";
    public const int PopulationThreshold = 1000;
    public const long SingleFeatureId = 2;

    public required string Key { get; init; }

    public required string GeometryType { get; init; }

    public int StorageSrid { get; init; } = ParityNormalizer.Wgs84;

    public bool HasZ => Features.Any(static feature => feature.Vertices.Any(static vertex => vertex.Z is not null));

    public required IReadOnlyList<ParityField> Fields { get; init; }

    public required IReadOnlyList<ParitySeedFeature> Features { get; init; }

    public required ParityBbox SubsetBbox { get; init; }

    // Published as a further layer of that layer's service, so its service layer index is neither 0 nor its catalog id.
    public string? SharesServiceWith { get; init; }

    public string ColumnType => $"geometry({GeometryType}{(HasZ ? "Z" : string.Empty)},{StorageSrid})";

    public IEnumerable<string> SourceColumnNames => Fields.Select(static column => column.Column).Prepend(IdField);

    public string ToWkt(ParitySeedFeature feature)
    {
        var positions = string.Join(", ", feature.Vertices.Select(static vertex => vertex.ToWktPosition()));
        var dimension = HasZ ? " Z" : string.Empty;
        return GeometryType switch
        {
            "Point" => $"POINT{dimension} ({positions})",
            "LineString" => $"LINESTRING{dimension} ({positions})",
            _ => $"POLYGON{dimension} (({positions}))",
        };
    }

    public IReadOnlyList<long> IdsInside(ParityBbox bbox) => Features
        .Where(feature => feature.Vertices.Any(bbox.Contains))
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
    private static readonly ParityBbox Oahu = new(new ParityVertex(-158.3, 21.2), new ParityVertex(-157.6, 21.75));
    private static readonly ParityBbox SanFranciscoBay = new(new ParityVertex(-122.6, 37.6), new ParityVertex(-122.1, 38.0));
    private const int UtmZone10North = 26910;

    public static readonly ParityLayer ElevatedPoints = new()
    {
        Key = "z_point",
        GeometryType = "Point",
        Fields = [Name, Population],
        Features =
        [
            Feature(1, Town("Honolulu", 345064), new ParityVertex(-157.8583, 21.3069, 4.5)),
            Feature(2, Town("Haleakala", 0), new ParityVertex(-156.2533, 20.7097, 3055.0)),
            Feature(3, Town("Hilo", 44186), new ParityVertex(-155.0868, 19.7241, 12.25)),
        ],
        SubsetBbox = Oahu,
    };

    public static readonly ParityLayer ElevatedLines = new()
    {
        Key = "z_line",
        GeometryType = "LineString",
        Fields = [Name, Population],
        Features =
        [
            Feature(1, Town("Nimitz", 120), new ParityVertex(-157.95, 21.33, 1.5), new ParityVertex(-157.90, 21.31, 2.5), new ParityVertex(-157.86, 21.30, 3.5)),
            Feature(2, Town("Saddle", 2400), new ParityVertex(-155.55, 19.70, 1200.0), new ParityVertex(-155.40, 19.68, 1950.75)),
        ],
        SubsetBbox = Oahu,
    };

    public static readonly ParityLayer ElevatedPolygons = new()
    {
        Key = "z_polygon",
        GeometryType = "Polygon",
        Fields = [Name, Population],
        Features =
        [
            Feature(1, Town("Kakaako", 7500),
                new ParityVertex(-157.87, 21.29, 1.0), new ParityVertex(-157.85, 21.29, 2.0), new ParityVertex(-157.85, 21.31, 3.0), new ParityVertex(-157.87, 21.31, 4.0), new ParityVertex(-157.87, 21.29, 1.0)),
            Feature(2, Town("Kilauea", 0),
                new ParityVertex(-155.29, 19.40, 1100.0), new ParityVertex(-155.25, 19.40, 1150.0), new ParityVertex(-155.27, 19.43, 1200.0), new ParityVertex(-155.29, 19.40, 1100.0)),
        ],
        SubsetBbox = Oahu,
    };

    public static readonly ParityLayer ProjectedPoints = ProjectedTowns("mercator", 3857);

    public static readonly ParityLayer UtmPoints = ProjectedTowns("utm", 26904);

    public static readonly ParityLayer Utm10Points = new()
    {
        Key = "utm10",
        GeometryType = "Point",
        StorageSrid = UtmZone10North,
        Fields = [Name, Population],
        Features =
        [
            Feature(1, Town("San Francisco", 808437), new ParityVertex(-122.4194, 37.7749)),
            Feature(2, Town("Point Reyes Station", 350), new ParityVertex(-122.8069, 38.0688)),
            Feature(3, Town("Sacramento", 524943), new ParityVertex(-121.4944, 38.5816)),
        ],
        SubsetBbox = SanFranciscoBay,
    };

    public static readonly ParityLayer ElevatedUtm10Points = new()
    {
        Key = "z_utm10",
        GeometryType = "Point",
        StorageSrid = UtmZone10North,
        SharesServiceWith = Utm10Points.Key,
        Fields = [Name, Population],
        Features =
        [
            Feature(1, Town("Mill Valley", 14231), new ParityVertex(-122.5450, 37.9060, 24.5)),
            Feature(2, Town("Kirkwood", 158), new ParityVertex(-120.0717, 38.7036, 2377.0)),
            Feature(3, Town("Truckee", 16180), new ParityVertex(-120.1833, 39.3280, 1817.25)),
        ],
        SubsetBbox = SanFranciscoBay,
    };

    public static readonly ParityLayer AttributeVariety = new()
    {
        Key = "attributes",
        GeometryType = "Point",
        Fields =
        [
            Name,
            Population,
            new("street_name", "text", ParityFieldKind.Text) { SourceColumn = "street name" },
            new("größe", "integer", ParityFieldKind.WholeNumber),
            new("observed_at", "timestamptz", ParityFieldKind.Timestamp) { SourceColumn = "observed at" },
            new("survey_date", "date", ParityFieldKind.Date),
        ],
        Features =
        [
            Feature(1, [.. Town("Mānoa", 900), ("street_name", "Ōʻahu Ave"), ("größe", 12),
                ("observed_at", new DateTimeOffset(2024, 3, 1, 10, 15, 30, TimeSpan.Zero)), ("survey_date", new DateOnly(2024, 2, 29))],
                new ParityVertex(-157.8167, 21.3000)),
            Feature(2, [.. Town("São Paulo", 12325232), ("street_name", null), ("größe", null), ("observed_at", null), ("survey_date", null)],
                new ParityVertex(-46.6333, -23.5505)),
            Feature(3, [.. Town("Zürich ☕", 421878), ("street_name", "Bahnhofstraße 1"), ("größe", 7),
                ("observed_at", new DateTimeOffset(1999, 12, 31, 23, 59, 59, TimeSpan.Zero)), ("survey_date", new DateOnly(2000, 1, 1))],
                new ParityVertex(8.5417, 47.3769)),
        ],
        SubsetBbox = Oahu,
    };

    public static readonly IReadOnlyList<ParityLayer> All =
        [ElevatedPoints, ElevatedLines, ElevatedPolygons, ProjectedPoints, UtmPoints, Utm10Points, ElevatedUtm10Points, AttributeVariety];

    public static ParityLayer Get(string key) => All.Single(layer => layer.Key == key);

    private static ParityLayer ProjectedTowns(string key, int storageSrid) => new()
    {
        Key = key,
        GeometryType = "Point",
        StorageSrid = storageSrid,
        Fields = [Name, Population],
        Features =
        [
            Feature(1, Town("Honolulu", 345064), new ParityVertex(-157.8583, 21.3069)),
            Feature(2, Town("Haleakala", 0), new ParityVertex(-156.2533, 20.7097)),
            Feature(3, Town("Hilo", 44186), new ParityVertex(-155.0868, 19.7241)),
        ],
        SubsetBbox = Oahu,
    };

    private static (string Name, object? Value)[] Town(string name, int population)
        => [(ParityLayer.NameField, name), (ParityLayer.PopulationField, population)];

    private static ParitySeedFeature Feature(long id, (string Name, object? Value)[] attributes, params ParityVertex[] vertices)
        => new(id, vertices, attributes.ToDictionary(static pair => pair.Name, static pair => pair.Value, StringComparer.Ordinal));
}
