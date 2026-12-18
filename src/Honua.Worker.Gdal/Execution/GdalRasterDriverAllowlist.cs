// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Worker.Gdal.Execution;

// Positive GDAL driver restriction for raster tools that accept the -if
// input-format flag (gdal_translate, gdalwarp, and non-multidim gdalinfo).
// Tools that do not accept -if (gdaldem, gdal_viewshed, gdal_contour,
// gdal_polygonize.py, gdal_calc.py, gdal_proximity.py, gdal_rasterize,
// gdal_grid) are positively restricted through GdalDriverAllowlistScope (which
// computes GDAL_SKIP / OGR_SKIP as all registered drivers minus the per-tool
// allowlist) and, for Python helper scripts, through explicit allowed_drivers
// passed to gdal.OpenEx. Every raster input is additionally verified by the
// pre-flight byte guard and post-open gdalinfo -json inspection.
internal static class GdalRasterDriverAllowlist
{
    public static Task<GdalCommandResult> RunAsync(
        IGdalCommandRunner runner,
        string tool,
        IReadOnlyList<string> arguments,
        GdalWorkerOptions options,
        string workingDirectory,
        CancellationToken cancellationToken)
        => runner.RunAsync(tool, Prefix(tool, arguments, options), workingDirectory, cancellationToken);

    // gdal_translate and gdalwarp always get the allowlisted input drivers; gdalinfo
    // does too unless an argument is an executor-declared object-store path. Every
    // other tool, including gdal_contour, is returned unchanged.
    public static IReadOnlyList<string> Prefix(
        string tool,
        IReadOnlyList<string> arguments,
        GdalWorkerOptions options)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(options);

        if (!ShouldRestrict(tool, arguments))
        {
            return arguments;
        }

        var drivers = ResolveDrivers(options);
        if (drivers.Count == 0)
        {
            throw new InvalidOperationException(
                $"GDAL raster input allowlist is empty. Refusing to run '{tool}' without -if drivers.");
        }

        var prefixed = new List<string>(arguments.Count + (drivers.Count * 2));
        foreach (var driver in drivers)
        {
            prefixed.Add("-if");
            prefixed.Add(driver);
        }

        prefixed.AddRange(arguments);
        return prefixed;
    }

    private static bool ShouldRestrict(string tool, IReadOnlyList<string> arguments)
    {
        if (tool is "gdal_translate" or "gdalwarp")
        {
            return true;
        }

        if (!string.Equals(tool, "gdalinfo", StringComparison.Ordinal))
        {
            return false;
        }

        // Only an executor-declared object-store input (a trusted COG read through
        // GdalRemoteInputScope) leaves gdalinfo unrestricted; a job value that merely
        // contains "/vsi" does not.
        return !GdalRemoteInputScope.Classify(arguments).Remote;
    }

    internal static string FormatAllowedDriversOption(GdalWorkerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var drivers = ResolveDrivers(options);
        if (drivers.Count == 0)
        {
            throw new InvalidOperationException(
                "GDAL raster input allowlist is empty. Refusing to open untrusted raster without allowed drivers.");
        }

        return string.Join(',', drivers);
    }

    internal static IReadOnlyList<string> ResolveDrivers(GdalWorkerOptions options)
    {
        var drivers = new List<string>();
        if (options.AllowedRasterInputFormats is null)
        {
            return drivers;
        }

        foreach (var allowed in options.AllowedRasterInputFormats)
        {
            if (string.IsNullOrWhiteSpace(allowed))
            {
                continue;
            }

            var driver = ToGdalDriver(allowed.Trim());
            if (driver is null || drivers.Contains(driver, StringComparer.Ordinal))
            {
                continue;
            }

            drivers.Add(driver);
        }

        return drivers;
    }

    private static string? ToGdalDriver(string format) => format.ToUpperInvariant() switch
    {
        "TIFF" => "GTiff",
        "PNG" => "PNG",
        "JPEG" => "JPEG",
        "JPEG2000" => "JP2OpenJPEG",
        "GIF" => "GIF",
        "BMP" => "BMP",
        "NITF" => "NITF",
        "HFA" => "HFA",
        _ => null,
    };
}
