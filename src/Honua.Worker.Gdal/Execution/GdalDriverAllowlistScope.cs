// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Worker.Gdal.Execution;

// Scoped per-invocation positive GDAL/OGR driver allowlist. Mirrors
// GdalRemoteInputScope and GdalVrtProbeScope: flows across async continuations,
// constrains the subprocess's GDAL_SKIP / OGR_SKIP environment to skip every
// registered driver outside this minimal allowlist, and restores the prior scope
// on disposal.
internal static class GdalDriverAllowlistScope
{
    private static readonly string[] MultidimDrivers =
    [
        "netCDF",
        "HDF5",
        "HDF5Image",
        "Zarr",
        "GRIB",
        "GTiff",
        "COG",
    ];

    private static readonly AsyncLocal<IReadOnlyList<string>?> ActiveDrivers = new();

    public static IReadOnlyList<string>? CurrentAllowedDrivers => ActiveDrivers.Value;

    public static IDisposable Allow(params string[] drivers)
        => Allow((IEnumerable<string>)drivers);

    public static IDisposable Allow(IEnumerable<string> drivers)
    {
        ArgumentNullException.ThrowIfNull(drivers);
        var normalized = Normalize(drivers);
        if (normalized.Count == 0)
        {
            throw new InvalidOperationException(
                "GDAL driver allowlist scope requires at least one driver.");
        }

        var previous = ActiveDrivers.Value;
        ActiveDrivers.Value = normalized;
        return new Restore(previous);
    }

    public static IDisposable AllowRasterRead(GdalWorkerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var drivers = GdalRasterDriverAllowlist.ResolveDrivers(options);
        if (drivers.Count == 0)
        {
            throw new InvalidOperationException(
                "GDAL raster input allowlist is empty. Refusing to open untrusted raster without allowed drivers.");
        }

        return Allow(drivers);
    }

    public static IDisposable AllowRasterTool(GdalWorkerOptions options, params string[] extraDrivers)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(extraDrivers);

        var combined = new List<string>(GdalRasterDriverAllowlist.ResolveDrivers(options));
        if (combined.Count == 0)
        {
            throw new InvalidOperationException(
                "GDAL raster input allowlist is empty. Refusing to run raster tool without allowed drivers.");
        }

        foreach (var extra in extraDrivers)
        {
            if (string.IsNullOrWhiteSpace(extra))
            {
                continue;
            }

            var trimmed = extra.Trim();
            combined.Add(trimmed);
            // GDAL's COG driver builds its temporary raster through GTiff.
            if (string.Equals(trimmed, "COG", StringComparison.OrdinalIgnoreCase))
            {
                combined.Add("GTiff");
            }
        }

        return Allow(combined);
    }

    public static IDisposable AllowMultidim() => Allow(MultidimDrivers);

    private static List<string> Normalize(IEnumerable<string> drivers)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var driver in drivers)
        {
            if (string.IsNullOrWhiteSpace(driver))
            {
                continue;
            }

            var trimmed = driver.Trim();
            if (seen.Add(trimmed))
            {
                list.Add(trimmed);
            }
        }

        return list;
    }

    private sealed class Restore(IReadOnlyList<string>? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ActiveDrivers.Value = previous;
        }
    }
}
