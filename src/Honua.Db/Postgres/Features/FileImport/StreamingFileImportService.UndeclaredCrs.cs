// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private const int WorldGeodeticSrid = 4326;
    private const int MaxPrjBytesRead = 64 * 1024;

    private const string UndeclaredCrsWarning =
        "No coordinate system was declared, so the coordinates were read as WGS 84 longitude/latitude (EPSG:4326). "
        + "If they are in another coordinate system, import again with sourceSrid set to its EPSG code.";

    private readonly record struct UndeclaredCrsSource(Stream Stream, SupportedFileFormat Format, CsvImportOptions? CsvOptions);

    private sealed record UndeclaredCrsDecision
    {
        public int? Srid { get; init; }

        public string? Warning { get; init; }

        public string? RefusalMessage { get; init; }
    }

    private sealed record SourceCrsInputs(ImportRequest Request, SupportedFileFormat Format, Stream Stream)
    {
        public int? DetectedSrid { get; init; }

        public ShapefileScratch? Shapefile { get; init; }

        public required string[] Warnings { get; init; }
    }

    private sealed record SourceCrsResolution(int? Srid, string[] Warnings, string RefusalMessage)
    {
        public bool ChecksUndeclaredCrsInPass { get; init; }
    }

    // Formats whose reader or CRS check reads the source more than once.
    private static bool NeedsSeekableSource(SupportedFileFormat format)
        => format is SupportedFileFormat.FlatGeobuf or SupportedFileFormat.GeoJson or SupportedFileFormat.GeoServicesJson
            or SupportedFileFormat.Csv or SupportedFileFormat.Wkt or SupportedFileFormat.Gml;

    private static SourceCrsResolution ResolveSourceCrs(SourceCrsInputs inputs)
    {
        if (DescribeSourceSridIgnoredForGeocoding(inputs.Format, inputs.Request) is { } geocodedWarning)
        {
            return new SourceCrsResolution(WorldGeodeticSrid, [.. inputs.Warnings, geocodedWarning], string.Empty);
        }

        var sourceSrid = inputs.Request.SourceSrid ?? inputs.DetectedSrid;
        if (sourceSrid.HasValue)
        {
            return new SourceCrsResolution(
                sourceSrid,
                DescribeStatedSourceSridMismatch(inputs) is { } mismatch ? [.. inputs.Warnings, mismatch] : inputs.Warnings,
                string.Empty);
        }

        if (!CanDefaultUndeclaredCrs(inputs.Format))
        {
            return new SourceCrsResolution(null, inputs.Warnings, DescribeMissingSourceCrs(inputs.Format, inputs.Shapefile));
        }

        if (inputs.Format == SupportedFileFormat.Csv && inputs.Request.CsvOptions?.AddressColumn is not null)
        {
            return new SourceCrsResolution(WorldGeodeticSrid, inputs.Warnings, string.Empty);
        }

        return new SourceCrsResolution(WorldGeodeticSrid, inputs.Warnings, string.Empty)
        {
            ChecksUndeclaredCrsInPass = true,
        };
    }

    // A stated sourceSrid wins over the file's declaration, so a plausible wrong pick (a neighbouring State Plane
    // zone) would store shifted geometry silently. For GeoJSON, GeoParquet, KML and GPX a detected WGS 84 can be
    // the format's default rather than a declaration, so only another detected system counts as declared there.
    private static string? DescribeStatedSourceSridMismatch(SourceCrsInputs inputs)
        => inputs.Request.SourceSrid is { } stated
            && inputs.DetectedSrid is { } declared
            && stated != declared
            && !(declared == WorldGeodeticSrid && HasWorldGeodeticDefault(inputs.Format))
                ? FormattableString.Invariant(
                    $"sourceSrid {stated} was used, but the file declares EPSG:{declared}. The coordinates were read as ")
                    + FormattableString.Invariant(
                        $"EPSG:{stated}; if the file's declaration is right, import again without sourceSrid or with sourceSrid {declared}.")
                : null;

    private static bool HasWorldGeodeticDefault(SupportedFileFormat format)
        => format is SupportedFileFormat.GeoJson or SupportedFileFormat.GeoParquet
            or SupportedFileFormat.Kml or SupportedFileFormat.Gpx;

    // Text and GML files often carry plain longitude/latitude without naming a CRS. Those default to WGS 84
    // with a warning; coordinates that cannot be degrees stay refused, because a projected CRS is never guessed.
    private static bool CanDefaultUndeclaredCrs(SupportedFileFormat format)
        => format is SupportedFileFormat.Csv or SupportedFileFormat.Wkt or SupportedFileFormat.Gml;

    private async Task<UndeclaredCrsDecision> DecideUndeclaredCrsAsync(
        UndeclaredCrsSource source, CancellationToken cancellationToken)
    {
        CoordinateScan scan;
        try
        {
            scan = await ScanCoordinatesAsync(ReadUndeclaredCrsSource(source, cancellationToken), cancellationToken);
        }
        finally
        {
            source.Stream.Position = 0;
        }

        return DecideUndeclaredCrs(scan);
    }

    // A file is taken to be projected only when most of its geometries are not degrees: a few impossible rows among
    // longitude/latitude values are bad rows, which the row screen rejects one by one.
    private static UndeclaredCrsDecision DecideUndeclaredCrs(CoordinateScan scan)
    {
        if (scan.GeometryCount == 0)
        {
            return new UndeclaredCrsDecision { Srid = WorldGeodeticSrid };
        }

        if (scan.FirstBeyondDegrees is not { } beyondDegrees || scan.BeyondDegrees * 2 <= scan.GeometryCount)
        {
            return new UndeclaredCrsDecision { Srid = WorldGeodeticSrid, Warning = UndeclaredCrsWarning };
        }

        return new UndeclaredCrsDecision
        {
            RefusalMessage = FormattableString.Invariant(
                $"No coordinate system was declared, and {scan.BeyondDegrees} of {scan.GeometryCount} geometries, such as one at ")
                + FormattableString.Invariant($"({beyondDegrees.X}, {beyondDegrees.Y}), are not longitude/latitude degrees, ")
                + "so the data is probably in a projected coordinate system. Supply the EPSG code of that coordinate system as sourceSrid."
        };
    }

    private IAsyncEnumerable<IFeature> ReadUndeclaredCrsSource(
        UndeclaredCrsSource source, CancellationToken cancellationToken)
        => source.Format switch
        {
            SupportedFileFormat.Csv => CsvFormatReader.ReadStreamingAsync(
                source.Stream, delimiterOverride: null, diagnostics: null,
                LimitedCsvOptions(source.CsvOptions) with { AddressGeocoder = null }, cancellationToken),
            SupportedFileFormat.Wkt => WktFormatReader.ReadStreamingAsync(source.Stream, WktOptionsFor(diagnostics: null), cancellationToken),
            _ => GmlFormatReader.ReadStreamingAsync(source.Stream, new GmlReadOptions(_limits, WorldGeodeticSrid), cancellationToken)
        };

    private sealed class CoordinateScan
    {
        public int GeometryCount { get; private set; }

        public int BeyondDegrees { get; private set; }

        public Coordinate? FirstBeyondDegrees { get; private set; }

        public void Add(IFeature feature)
        {
            if (feature.Geometry is not { IsEmpty: false } geometry)
            {
                return;
            }

            GeometryCount++;
            var beyond = Array.Find(geometry.Coordinates, static coordinate => !GeographicCoordinateRange.Contains(coordinate));
            if (beyond is not null)
            {
                BeyondDegrees++;
                FirstBeyondDegrees ??= beyond;
            }
        }
    }

    // Every geometry is counted, so the decision does not depend on where in the file the out-of-range rows are.
    private static async Task<CoordinateScan> ScanCoordinatesAsync(
        IAsyncEnumerable<IFeature> features, CancellationToken cancellationToken)
    {
        var scan = new CoordinateScan();
        await foreach (var feature in features.WithCancellation(cancellationToken))
        {
            scan.Add(feature);
        }

        return scan;
    }

    // Geocoders answer in WGS 84, so addresses are placed in EPSG:4326 whatever sourceSrid says; storing them
    // under a projected sourceSrid would label degrees as metres or feet.
    private static string? DescribeSourceSridIgnoredForGeocoding(SupportedFileFormat format, ImportRequest request)
        => format == SupportedFileFormat.Csv
            && request.CsvOptions?.AddressColumn is not null
            && request.SourceSrid is { } requested
            && requested != WorldGeodeticSrid
                ? FormattableString.Invariant(
                    $"sourceSrid {requested} does not apply to geocoded addresses: the geocoder answers in WGS 84, ")
                    + "so the addresses were placed in EPSG:4326."
                : null;

    private static string DescribeMissingSourceCrs(SupportedFileFormat format, ShapefileScratch? shapefile)
    {
        var prjPath = shapefile is null ? null : Path.ChangeExtension(shapefile.ShpPath, ".prj");
        if (prjPath is null || !File.Exists(prjPath))
        {
            return $"Source SRID is required for {format} imports when CRS cannot be detected. Supply the EPSG code of the source CRS as sourceSrid.";
        }

        var match = PrjCoordinateSystemName().Match(ReadPrjText(prjPath));
        var kind = match.Groups["kind"].Value.ToUpperInvariant() is "LOCAL_CS" or "ENGCRS"
            ? "the local (engineering) coordinate system"
            : "the coordinate system";
        var name = match.Success ? $" '{ImportMessageText.Excerpt(match.Groups["name"].Value, 80)}'" : string.Empty;
        return $"The shapefile's .prj file describes {kind}{name}, which could not be matched to an EPSG code. "
            + "Supply the EPSG code of the data's coordinate system as sourceSrid.";
    }

    private static string ReadPrjText(string prjPath)
    {
        using var stream = File.OpenRead(prjPath);
        var buffer = new byte[(int)Math.Min(stream.Length, MaxPrjBytesRead)];
        stream.ReadExactly(buffer);
        return System.Text.Encoding.UTF8.GetString(buffer);
    }

    [GeneratedRegex("""^\s*(?<kind>[A-Z_]+)\s*\[\s*"(?<name>[^"]*)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrjCoordinateSystemName();
}
