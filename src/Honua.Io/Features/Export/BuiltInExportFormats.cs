// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Infrastructure.Services;

namespace Honua.Io.Export;

internal enum BuiltInExportFormat
{
    Csv,
    GeoJson,
    Shapefile,
    GeoPackage,
    GeoParquet
}

internal static class BuiltInExportFormats
{
    internal const string GeoParquet11Token = "geoparquet-1.1";

    internal static readonly FrozenDictionary<string, BuiltInExportFormat> Dispatch =
        new Dictionary<string, BuiltInExportFormat>(StringComparer.OrdinalIgnoreCase)
        {
            ["csv"] = BuiltInExportFormat.Csv,
            ["geojson"] = BuiltInExportFormat.GeoJson,
            ["shapefile"] = BuiltInExportFormat.Shapefile,
            ["gpkg"] = BuiltInExportFormat.GeoPackage,
            ["geoparquet"] = BuiltInExportFormat.GeoParquet,
            [GeoParquet11Token] = BuiltInExportFormat.GeoParquet,
            ["parquet"] = BuiltInExportFormat.GeoParquet
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    internal static BuiltInExportFormat? Resolve(string? token) =>
        token is not null && Dispatch.TryGetValue(token, out var format) ? format : null;

    // GeoParquet exports write 2.0 unless the caller asks for 1.1 for a reader without Parquet GEOMETRY support.
    internal static GeoParquetOutputVersion GeoParquetVersion(string token) =>
        token.Equals(GeoParquet11Token, StringComparison.OrdinalIgnoreCase)
            ? GeoParquetOutputVersion.V1_1
            : GeoParquetOutputVersion.V2_0;
}
