// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.Raster;

// PostGIS reads and writes raster files through GDAL, and postgis.gdal_enabled_drivers disables
// every driver until the operator enables it. ST_GDALDrivers lists only the enabled drivers.
internal static class PostgresRasterGdalDriverProbe
{
    public const string GeoTiff = "GTiff";
    public const string Png = "PNG";
    public const string Jpeg = "JPEG";

    public static IReadOnlyList<string> ImportAndRenderDrivers { get; } = [GeoTiff, Png, Jpeg];

    public static async Task<IReadOnlyList<string>> FindDisabledAsync(
        DbConnection connection,
        IReadOnlyCollection<string> requiredDrivers,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT short_name FROM ST_GDALDrivers() WHERE short_name = ANY(@requiredDrivers)";
        command.AddParameter("@requiredDrivers", requiredDrivers.ToArray());

        var enabled = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            enabled.Add(reader.GetString(0));
        }

        return [.. requiredDrivers.Where(driver => !enabled.Contains(driver))];
    }
}
