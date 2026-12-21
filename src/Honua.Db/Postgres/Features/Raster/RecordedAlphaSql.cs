// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.Raster;

// PostGIS drops a file's band colour interpretation, so import records which band is alpha.
// A mosaic has an alpha band only when every source recorded one.
internal readonly record struct RecordedAlphaSql(string SecondBand, string FourthBand)
{
    public static readonly RecordedAlphaSql None = new("FALSE", "FALSE");

    public static RecordedAlphaSql For(string rasterDataTable, string rasterPredicate)
        => new(
            Select("second_band_is_alpha", rasterDataTable, rasterPredicate),
            Select("fourth_band_is_alpha", rasterDataTable, rasterPredicate));

    private static string Select(string column, string rasterDataTable, string rasterPredicate)
        => $"SELECT COALESCE(bool_and({column}), FALSE) FROM {rasterDataTable} WHERE {rasterPredicate}";
}
