// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Honua.Core.Features.Tiles;

internal sealed class TileMatrixSetCatalogManifest
{
    public string Source { get; set; } = string.Empty;

    public string SourceVersion { get; set; } = string.Empty;

    public string SourceCommit { get; set; } = string.Empty;

    public string SourceUrl { get; set; } = string.Empty;

    public List<TileMatrixSetCatalogManifestEntry> Entries { get; set; } = [];

    public string? UtmTemplate { get; set; }
}

internal sealed class TileMatrixSetCatalogManifestEntry
{
    public string Id { get; set; } = string.Empty;

    public string File { get; set; } = string.Empty;

    public double? PixelSizeMeters { get; set; }
}

internal sealed class OgcTileMatrixSetDocument
{
    public string Id { get; set; } = string.Empty;

    public string? Title { get; set; }

    public string? Uri { get; set; }

    public string Crs { get; set; } = string.Empty;

    public string[]? OrderedAxes { get; set; }

    public List<OgcTileMatrixDocument> TileMatrices { get; set; } = [];
}

internal sealed class OgcTileMatrixDocument
{
    public string Id { get; set; } = string.Empty;

    public double ScaleDenominator { get; set; }

    public double CellSize { get; set; }

    public double[]? PointOfOrigin { get; set; }

    public int TileWidth { get; set; }

    public int TileHeight { get; set; }

    public long MatrixWidth { get; set; }

    public long MatrixHeight { get; set; }

    public JsonElement? VariableMatrixWidths { get; set; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(TileMatrixSetCatalogManifest))]
[JsonSerializable(typeof(OgcTileMatrixSetDocument))]
internal sealed partial class OgcTileMatrixSetJsonContext : JsonSerializerContext;
