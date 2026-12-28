// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Coverages.Models;

internal sealed record OgcCoverageCollections
{
    [JsonPropertyName("collections")]
    public required ImmutableArray<OgcCoverageCollection> Collections { get; init; }

    [JsonPropertyName("links")]
    public required ImmutableArray<Link> Links { get; init; }
}

internal sealed record OgcCoverageCollection
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("itemType")]
    public string ItemType { get; init; } = "coverage";

    [JsonPropertyName("extent")]
    public Extent? Extent { get; init; }

    [JsonPropertyName("links")]
    public required ImmutableArray<Link> Links { get; init; }

    [JsonPropertyName("crs")]
    public required ImmutableArray<string> Crs { get; init; }

    [JsonPropertyName("storageCrs")]
    public string? StorageCrs { get; init; }

    [JsonPropertyName("grid")]
    public CoverageGrid? Grid { get; init; }

    [JsonPropertyName("domain")]
    public CoverageDomain? Domain { get; init; }

    // The coverage domain/range representation understood by desktop OGCAPI
    // clients. Keep the existing grid/domain fields for current consumers.
    [JsonPropertyName("domainset")]
    public CoverageDomainSet? DomainSet { get; init; }

    [JsonPropertyName("rangetype")]
    public CoverageRangeType? RangeType { get; init; }

    [JsonPropertyName("defaultFields")]
    public required ImmutableArray<string> DefaultFields { get; init; }

    [JsonPropertyName("geozarr")]
    public GeoZarrCoverageDescriptor? GeoZarr { get; init; }
}

internal sealed record GeoZarrCoverageDescriptor
{
    [JsonPropertyName("proj:code")]
    public required string ProjCode { get; init; }

    [JsonPropertyName("proj:epsg")]
    public int? ProjEpsg { get; init; }

    [JsonPropertyName("proj:wkt2")]
    public string? ProjWkt2 { get; init; }

    [JsonPropertyName("proj:transform")]
    public ImmutableArray<double>? ProjTransform { get; init; }

    [JsonPropertyName("proj:bbox")]
    public required ImmutableArray<double> ProjBbox { get; init; }

    [JsonPropertyName("spatial:dimensions")]
    public required ImmutableArray<string> SpatialDimensions { get; init; }

    [JsonPropertyName("spatial:registration")]
    public required string Registration { get; init; }

    [JsonPropertyName("roles")]
    public required ImmutableArray<string> AssetRoles { get; init; }

    [JsonPropertyName("resolutionLevels")]
    public required ImmutableArray<GeoZarrCoverageLevelDescriptor> ResolutionLevels { get; init; }

    [JsonPropertyName("tileMatrixSet")]
    public GeoZarrCoverageTileMatrixSet? TileMatrixSet { get; init; }
}

internal sealed record GeoZarrCoverageLevelDescriptor
{
    [JsonPropertyName("asset")]
    public required string AssetPath { get; init; }

    [JsonPropertyName("shape")]
    public ImmutableArray<int>? Shape { get; init; }

    [JsonPropertyName("resolutionX")]
    public double ResolutionX { get; init; }

    [JsonPropertyName("resolutionY")]
    public double ResolutionY { get; init; }

    [JsonPropertyName("resamplingMethod")]
    public string? ResamplingMethod { get; init; }

    [JsonPropertyName("derivedFrom")]
    public string? DerivedFrom { get; init; }
}

internal sealed record GeoZarrCoverageTileMatrixSet
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("crs")]
    public required string Crs { get; init; }

    [JsonPropertyName("orderedAxes")]
    public required ImmutableArray<string> OrderedAxes { get; init; }

    [JsonPropertyName("tileMatrices")]
    public required ImmutableArray<GeoZarrCoverageTileMatrix> TileMatrices { get; init; }
}

internal sealed record GeoZarrCoverageTileMatrix
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("asset")]
    public required string AssetPath { get; init; }

    [JsonPropertyName("scaleDenominator")]
    public double ScaleDenominator { get; init; }

    [JsonPropertyName("cellSize")]
    public double CellSize { get; init; }

    [JsonPropertyName("pointOfOrigin")]
    public required ImmutableArray<double> PointOfOrigin { get; init; }

    [JsonPropertyName("tileWidth")]
    public int TileWidth { get; init; }

    [JsonPropertyName("tileHeight")]
    public int TileHeight { get; init; }

    [JsonPropertyName("matrixWidth")]
    public long MatrixWidth { get; init; }

    [JsonPropertyName("matrixHeight")]
    public long MatrixHeight { get; init; }
}

internal sealed record CoverageDomainSet
{
    [JsonPropertyName("generalGrid")]
    public required CoverageGeneralGrid GeneralGrid { get; init; }
}

internal sealed record CoverageGeneralGrid
{
    [JsonPropertyName("srsName")]
    public required string SrsName { get; init; }

    [JsonPropertyName("axisLabels")]
    public required ImmutableArray<string> AxisLabels { get; init; }

    [JsonPropertyName("axis")]
    public required ImmutableArray<CoverageGridAxis> Axes { get; init; }
}

internal sealed record CoverageGridAxis
{
    [JsonPropertyName("lowerBound")]
    public required double LowerBound { get; init; }

    [JsonPropertyName("upperBound")]
    public required double UpperBound { get; init; }

    [JsonPropertyName("resolution")]
    public required double Resolution { get; init; }
}

internal sealed record CoverageRangeType
{
    [JsonPropertyName("field")]
    public required ImmutableArray<CoverageRangeField> Fields { get; init; }
}

internal sealed record CoverageRangeField
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("definition")]
    public required string Definition { get; init; }
}

internal sealed record CoverageGrid
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "Grid";

    [JsonPropertyName("axisLabels")]
    public required ImmutableArray<string> AxisLabels { get; init; }

    [JsonPropertyName("width")]
    public required int Width { get; init; }

    [JsonPropertyName("height")]
    public required int Height { get; init; }

    [JsonPropertyName("origin")]
    public ImmutableArray<double>? Origin { get; init; }

    [JsonPropertyName("resolution")]
    public ImmutableArray<double>? Resolution { get; init; }
}

internal sealed record CoverageDomain
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "Grid";

    [JsonPropertyName("axes")]
    public required ImmutableDictionary<string, CoverageAxis> Axes { get; init; }
}

internal sealed record CoverageAxis
{
    [JsonPropertyName("start")]
    public required double Start { get; init; }

    [JsonPropertyName("stop")]
    public required double Stop { get; init; }

    [JsonPropertyName("num")]
    public required int Count { get; init; }

    [JsonPropertyName("resolution")]
    public double? Resolution { get; init; }
}

internal sealed record CoverageSchema
{
    [JsonPropertyName("$schema")]
    public string Schema { get; init; } = "https://json-schema.org/draft/2020-12/schema";

    [JsonPropertyName("type")]
    public string Type { get; init; } = "object";

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("properties")]
    public required ImmutableDictionary<string, CoverageSchemaProperty> Properties { get; init; }
}

internal sealed record CoverageSchemaProperty
{
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("minimum")]
    public double? Minimum { get; init; }

    [JsonPropertyName("maximum")]
    public double? Maximum { get; init; }

    [JsonPropertyName("x-ogc-propertySeq")]
    public required int PropertySequence { get; init; }

    [JsonPropertyName("x-ogc-variableType")]
    public string VariableType { get; init; } = "continuous";

    [JsonPropertyName("x-honua-pixelType")]
    public string? PixelType { get; init; }

    [JsonPropertyName("x-honua-noDataValue")]
    public double? NoDataValue { get; init; }
}
