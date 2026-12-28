// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json.Serialization;

using Honua.Core.Serialization;

namespace Honua.Core.Features.Metadata.Domain.V2;

public sealed record MetadataV2SpatialReference : ExtensibleJsonRecord
{
    [JsonPropertyName("srid")]
    public int? Srid { get; init; }

    [JsonPropertyName("crs")]
    public string? Crs { get; init; }

    [JsonPropertyName("isGeographic")]
    public bool IsGeographic { get; init; }

    public int? ResolveSrid()
    {
        if (Srid is int srid && srid > 0)
        {
            return srid;
        }

        if (string.IsNullOrWhiteSpace(Crs))
        {
            return Srid == 0 ? 0 : null;
        }

        var trimmed = Crs.Trim();
        var schemeNormalized = trimmed.StartsWith("https://www.opengis.net/", StringComparison.OrdinalIgnoreCase)
            ? "http://" + trimmed["https://".Length..]
            : trimmed;

        // Handle OGC CRS84 / CRS84h URIs that have no numeric SRID.
        if (IsOgcCrs84(schemeNormalized))
        {
            return 4326;
        }

        var code = ExtractEpsgCode(schemeNormalized);
        return code is not null
            && int.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0
            ? parsed
            : Srid == 0 ? 0 : null;
    }

    private static bool IsOgcCrs84(string value)
        => value.Equals("http://www.opengis.net/def/crs/OGC/1.3/CRS84", StringComparison.OrdinalIgnoreCase)
           || value.Equals("http://www.opengis.net/def/crs/OGC/1.3/CRS84h", StringComparison.OrdinalIgnoreCase)
           || value.Equals("urn:ogc:def:crs:OGC:1.3:CRS84", StringComparison.OrdinalIgnoreCase)
           || value.Equals("urn:ogc:def:crs:OGC:1.3:CRS84h", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractEpsgCode(string value)
    {
        if (value.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase))
        {
            return value["EPSG:".Length..];
        }

        const string urnPrefix = "urn:ogc:def:crs:EPSG:";
        if (value.StartsWith(urnPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var rest = value[urnPrefix.Length..];
            var sep = rest.LastIndexOf(':');
            return sep >= 0 ? rest[(sep + 1)..] : null;
        }

        const string httpPrefix = "http://www.opengis.net/def/crs/EPSG/";
        if (value.StartsWith(httpPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var rest = value[httpPrefix.Length..].TrimEnd('/');
            var sep = rest.LastIndexOf('/');
            return sep >= 0 ? rest[(sep + 1)..] : null;
        }

        return null;
    }

    public static MetadataV2SpatialReference Wgs84 { get; } = new()
    {
        Srid = 4326,
        Crs = "EPSG:4326",
        IsGeographic = true
    };

    public static MetadataV2SpatialReference WebMercator { get; } = new()
    {
        Srid = 3857,
        Crs = "EPSG:3857",
        IsGeographic = false
    };
}

public sealed record MetadataV2Bbox : ExtensibleJsonRecord
{
    [JsonPropertyName("west")]
    public double West { get; init; }

    [JsonPropertyName("south")]
    public double South { get; init; }

    [JsonPropertyName("east")]
    public double East { get; init; }

    [JsonPropertyName("north")]
    public double North { get; init; }
}

public sealed record MetadataV2ObjectSpatial : ExtensibleJsonRecord
{
    private IReadOnlyList<MetadataV2SpatialReference> _supportedCrs = Array.Empty<MetadataV2SpatialReference>();

    [JsonPropertyName("spatialReference")]
    public MetadataV2SpatialReference? SpatialReference { get; init; }

    [JsonIgnore]
    public MetadataV2GeometryType GeometryType
    {
        get => GeometryTypeValue.Value;
        init => GeometryTypeValue = value;
    }

    [JsonPropertyName("geometryType")]
    [JsonConverter(typeof(PreservedEnumJsonConverter<MetadataV2GeometryType>))]
    public PreservedEnumValue<MetadataV2GeometryType> GeometryTypeValue { get; init; } = MetadataV2GeometryType.None;

    [JsonPropertyName("bbox")]
    public MetadataV2Bbox? Bbox { get; init; }

    [JsonPropertyName("primaryGeometryField")]
    public string? PrimaryGeometryField { get; init; }

    [JsonPropertyName("supportedCrs")]
    public IReadOnlyList<MetadataV2SpatialReference> SupportedCrs
    {
        get => _supportedCrs;
        init => _supportedCrs = value ?? Array.Empty<MetadataV2SpatialReference>();
    }

    [JsonPropertyName("storageCrs")]
    public MetadataV2SpatialReference? StorageCrs { get; init; }

    [JsonPropertyName("storageCrsCoordinateEpoch")]
    public double? StorageCrsCoordinateEpoch { get; init; }
}
