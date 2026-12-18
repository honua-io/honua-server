// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;

namespace Honua.Worker.Gdal.Execution;

internal readonly record struct GdalDriverSkipRequest
{
    public required IReadOnlyCollection<string> AllowedDrivers { get; init; }

    public required IReadOnlyCollection<string> ExplicitSkipDrivers { get; init; }

    public required GdalVrtProbeMode VrtProbeMode { get; init; }

    public IReadOnlyCollection<string>? RegisteredDriversOverride { get; init; }
}

internal enum GdalVrtProbeMode
{
    DisallowVrt = 0,

    AllowVrtOutputProbe = 1,
}

// Positive GDAL/OGR driver allowlist engine. Instead of relying on an incomplete
// denylist of known-bad formats, GDAL_SKIP and OGR_SKIP are computed as:
//
//     (AllRegisteredDrivers \ EffectiveAllowedDrivers) U ExplicitSkipDrivers
//
// The worker container image bakes the exact registered driver inventory at build
// time (/opt/honua/gdal-registered-drivers.txt), which is merged with the static
// baseline catalog of GDAL 3.13 drivers so both containerized and host runs keep
// every unneeded raster, label, archive, network, and vector driver unregistered.
internal static class GdalRegisteredDriverCatalog
{
    internal const string DefaultManifestPath = "/opt/honua/gdal-registered-drivers.txt";

    // Comprehensive baseline of GDAL/OGR short driver names shipped by OSGeo
    // ubuntu-full builds, merged with the runtime image manifest when present.
    private static readonly string[] BaselineDrivers =
    [
        // Raster indirection, streaming, network, and service drivers
        "VRT", "GTI", "DERIVED", "GDALG", "MRF", "WMS", "WMTS", "WCS", "HTTP",
        "STACIT", "STACTA", "DAAP", "DODS", "EEDA", "EEDAI", "OGCAPI", "PLMOSAIC",
        "NGW", "SDE", "PostGISRaster", "Rasterlite", "MBTiles", "GPKG", "PDF",
        "KMLSUPEROVERLAY", "BAG", "KEA", "Zarr", "netCDF", "HDF4", "HDF4Image",
        "HDF5", "HDF5Image", "GRIB",
        // Label-based and sidecar-referencing raster drivers
        "PDS", "PDS4", "ISIS2", "ISIS3", "VICAR", "ENVI", "EHdr", "EIR", "ESRIC",
        "FAST", "GENBIN", "GSAG", "GSBG", "GS7BG", "HFA", "IDA", "ILWIS", "INGR",
        "ISCE", "LAN", "LCP", "Leveller", "MFF", "MFF2", "NDF", "NITF", "PAux",
        "PCIDSK", "PNM", "R", "RMF", "ROI_PAC", "ROIPAC", "RPFTOC", "RS2", "RST",
        "SAFE", "SAGA", "SAR_CEOS", "CEOS", "SDTS", "SENTINEL2", "SGI", "SNODAS",
        "SRP", "Terragen", "TIL", "USGSDEM", "XPM", "XYZ", "ZMap", "DIMAP",
        "COSAR", "TSX", "CALS", "CTable2", "NTv2", "GTX", "NOAA_B", "BYN",
        "NWT_GRD", "NWT_GRC", "ADRG", "BLX", "BT", "COASP", "CPG", "DIPEx",
        "DOQ1", "DOQ2", "DTED", "ECRGTOC", "FIT", "GFF", "GSC", "GXF", "HF2",
        "IRIS", "JAXAPALSAR", "JDEM", "KRO", "LOSLAS", "MAP", "MSGN", "NGSGEOID",
        "NSIDCbin", "OZI", "PCRASTER", "PRF", "RIK", "SEGY", "SIGDEM", "TGA",
        "ERS", "FITS", "EXR", "AVIF", "HEIF", "WEBP", "LERC", "LCP", "ARG",
        "AAIGrid", "AIG", "ACE2", "AirSAR", "BMP", "BIGGIF", "GIF", "GTiff",
        "COG", "PNG", "JPEG", "JPEG2000", "JP2OpenJPEG", "JP2ECW", "JP2KAK",
        "JP2MrSID", "JP2Lura", "MEM", "WMS", "SENTINEL2", "SRTMHGT", "VRT",
        "GPKG", "SQLite", "GeoTIFF", "RRASTER", "Conda", "MIRAMON", "LIBERTIFF",
        "SNAP_TIFF", "NOAA_B", "VSI", "NULL",
        // Vector indirection, network, database, and file drivers
        "OGR_VRT", "WFS", "OAPIF", "Carto", "Cloudant", "CouchDB", "Elasticsearch",
        "ESRIJSON", "GFT", "GMLAS", "GeoRSS", "AMIGOCLOUD", "CSW", "OGR_OGDI",
        "PostgreSQL", "MySQL", "MSSQLSpatial", "OCI", "ODBC", "PGeo", "SQLite",
        "Parquet", "Arrow", "DuckDB", "Adbc", "XLSX", "ODS", "XLS", "OSM",
        "DXF", "DGN", "DWG", "CAD", "AVCBin", "AVCE00", "S57", "VFK", "SVG",
        "LVBAG", "WAsP", "GPX", "TopoJSON", "GeoJSONSeq", "GeoJSON", "GML",
        "LIBKML", "KML", "FlatGeobuf", "MapInfo File", "CSV", "ESRI Shapefile",
        "OpenFileGDB", "FileGDB", "Memory", "PCIDSK", "PDS", "Interlis 1",
        "Interlis 2", "TIGER", "UK .NTF", "OGR_SDTS", "Idrisi", "BNA", "REC",
        "SXF", "OpenAir", "SEGUKOOA", "SEGY", "Selafin", "JML", "VDV", "MVT",
        "PMTiles", "GTFS", "S102", "S104", "S111", "S101", "FlatGeobuf", "ODS",
        "OGR_PDS", "OGR_GMT", "GMT", "EDIGEO", "Geoconcept", "GPSTrackMaker",
        "PGDUMP", "NAS", "PLSCENES", "JSONFG", "MiraMonVector",
    ];

    private static readonly Lazy<FrozenSet<string>> CachedRegisteredDrivers = new(LoadDefaultCatalog);

    public static FrozenSet<string> RegisteredDrivers => CachedRegisteredDrivers.Value;

    public static FrozenSet<string> LoadFromManifest(string manifestPath)
    {
        var merged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddNormalized(merged, BaselineDrivers);
        if (!string.IsNullOrWhiteSpace(manifestPath) && File.Exists(manifestPath))
        {
            foreach (var line in File.ReadLines(manifestPath))
            {
                AddSingle(merged, line);
            }
        }

        return merged.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<string> ComputeSkipList(GdalDriverSkipRequest request)
    {
        var allowed = BuildAllowedSet(request);
        var universe = request.RegisteredDriversOverride ?? RegisteredDrivers;
        var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var driver in universe)
        {
            var trimmed = driver?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && !allowed.Contains(trimmed))
            {
                skipped.Add(trimmed);
            }
        }

        foreach (var driver in request.ExplicitSkipDrivers)
        {
            var trimmed = driver?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && !ShouldOmitForVrtProbe(trimmed, request.VrtProbeMode))
            {
                skipped.Add(trimmed);
            }
        }

        return skipped.OrderBy(static name => name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static string FormatSkipEnvironmentValue(IReadOnlyList<string> skippedDrivers)
    {
        ArgumentNullException.ThrowIfNull(skippedDrivers);
        if (skippedDrivers.Count == 0)
        {
            return string.Empty;
        }

        // GDAL splits GDAL_SKIP / OGR_SKIP on commas whenever a comma is present,
        // preserving driver names that contain spaces (such as "ESRI Shapefile").
        if (skippedDrivers.Count == 1 && skippedDrivers[0].Contains(' ', StringComparison.Ordinal))
        {
            return skippedDrivers[0] + ",";
        }

        return string.Join(',', skippedDrivers);
    }

    private static HashSet<string> BuildAllowedSet(GdalDriverSkipRequest request)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddNormalized(allowed, request.AllowedDrivers);
        if (request.VrtProbeMode == GdalVrtProbeMode.AllowVrtOutputProbe)
        {
            allowed.Add("VRT");
        }

        return allowed;
    }

    private static bool ShouldOmitForVrtProbe(string driver, GdalVrtProbeMode mode)
        => mode == GdalVrtProbeMode.AllowVrtOutputProbe
            && string.Equals(driver, "VRT", StringComparison.OrdinalIgnoreCase);

    private static FrozenSet<string> LoadDefaultCatalog()
        => LoadFromManifest(DefaultManifestPath);

    private static void AddNormalized(HashSet<string> target, IEnumerable<string> drivers)
    {
        foreach (var driver in drivers)
        {
            AddSingle(target, driver);
        }
    }

    private static void AddSingle(HashSet<string> target, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > 0 && !trimmed.StartsWith('#'))
        {
            target.Add(trimmed);
        }
    }
}
