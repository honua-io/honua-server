// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using NetTopologySuite.Features;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private const string MixedSourceCrsMessage = "The file contains multiple source coordinate systems. Import each coordinate system separately or supply a source SRID override.";

    private static bool HasConflictingSourceSrid(IFeature feature, int sourceSrid)
        => feature.Geometry is { SRID: > 0 } geometry && geometry.SRID != sourceSrid;

    // Mapped coordinate or address columns are the only geometry a CSV import reads, so a WKT column's SRID
    // declares nothing about them.
    private static bool ReadsOnlyMappedCsvColumns(SupportedFileFormat format, CsvImportOptions? csvOptions)
        => format == SupportedFileFormat.Csv && CsvFormatReader.MapsGeometryColumns(csvOptions);

    private readonly record struct SourceCrsUniformityCheck(
        SupportedFileFormat Format, int SourceSrid, CsvImportOptions? CsvOptions);

    // Returns the refusal naming the first row whose own SRID disagrees with the file's, or null when every row agrees.
    private static async Task<string?> FindMixedSourceCrsAsync(
        Stream stream, SourceCrsUniformityCheck check, CancellationToken cancellationToken)
    {
        try
        {
            var skippedWkt = new WktGeometryDiagnostics();
            var features = check.Format == SupportedFileFormat.Csv
                ? CsvFormatReader.ReadStreamingAsync(stream, delimiterOverride: null, diagnostics: null,
                    options: check.CsvOptions is null ? null : check.CsvOptions with { AddressGeocoder = null }, cancellationToken)
                : WktFormatReader.ReadStreamingAsync(stream, skippedWkt, cancellationToken);
            var read = 0;
            await foreach (var feature in features.WithCancellation(cancellationToken))
            {
                var row = ++read + skippedWkt.UnparseableRecords;
                if (HasConflictingSourceSrid(feature, check.SourceSrid))
                {
                    return FormattableString.Invariant(
                        $"Row {row} is in EPSG:{feature.Geometry!.SRID}, but the file is read as EPSG:{check.SourceSrid}. ")
                        + "Import each coordinate system separately or supply a source SRID override.";
                }
            }
            return null;
        }
        finally
        {
            stream.Position = 0;
        }
    }

    private async Task<int?> DetectCrsStreamingAsync(
        Stream stream,
        SupportedFileFormat format,
        CancellationToken cancellationToken)
    {
        try
        {
            return format switch
            {
                SupportedFileFormat.GeoJson => await DetectGeoJsonSridAsync(stream, cancellationToken),
                SupportedFileFormat.GeoServicesJson => await GeoServicesJsonFormatReader.TryDetectSridAsync(stream, cancellationToken),
                SupportedFileFormat.Kml => 4326,
                SupportedFileFormat.Gpx => 4326,
                SupportedFileFormat.Csv => await CsvFormatReader.TryDetectGeometrySridAsync(stream, cancellationToken),
                SupportedFileFormat.Gml => await GmlFormatReader.TryDetectSridAsync(stream, cancellationToken),
                SupportedFileFormat.Wkt => await DetectWktSridAsync(stream, cancellationToken),
                SupportedFileFormat.GeoPackage => await DetectGeoPackageSridAsync(stream, cancellationToken),
                SupportedFileFormat.FlatGeobuf => await DetectFlatGeobufCrsAsync(stream, cancellationToken),
                SupportedFileFormat.FileGdb => null, // CRS resolved during preparation via ResolveFileGdbSridAsync
                _ => null
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            // Intentionally generic: best-effort CRS auto-detection — on failure, log and return null
            // so the caller falls back to an explicit source SRID or the format's default rather than
            // failing the import.
            ImportLog.CrsDetectionFailed(_logger, ex, format);
            return null;
        }
        finally
        {
            if (stream.CanSeek)
                stream.Position = 0;
        }
    }

    private async Task<int?> ResolveFileGdbSridAsync(
        Honua.Core.Features.FileImport.Services.FileGdb.FileGdbReader.FileGdbLayerInfo[] layers,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < layers.Length; i++)
        {
            if (layers[i].Srid > 0)
            {
                return layers[i].Srid;
            }
        }

        for (var i = 0; i < layers.Length; i++)
        {
            var wkt = layers[i].SpatialReferenceWkt;
            if (string.IsNullOrWhiteSpace(wkt))
            {
                continue;
            }

            try
            {
                var resolved = await _crsDetectionService.DetectFromPrjAsync(wkt, cancellationToken);
                if (resolved is > 0)
                {
                    return resolved;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
            {
                // Best-effort like every other format's CRS detection: an unresolvable WKT falls
                // through to an explicit SourceSrid or a SourceSridRequired failure.
                ImportLog.CrsDetectionFailed(_logger, ex, SupportedFileFormat.FileGdb);
            }
        }

        return null;
    }

    private async Task<int?> DetectFlatGeobufCrsAsync(Stream stream, CancellationToken cancellationToken = default)
        => (await InspectFlatGeobufCoordinateSystemAsync(stream, cancellationToken)).DetectedSrid;

    private static async Task<int?> DetectGeoJsonSridAsync(Stream stream, CancellationToken cancellationToken)
    {
        var detected = await StreamingGeoJsonReader.InspectCoordinateSystemAsync(stream, cancellationToken);
        return detected.DetectedSrid;
    }

    private static async Task<byte[]?> ReadHeaderAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[CrsDetectionHeaderSize];
        var bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
        if (bytesRead <= 0)
        {
            return null;
        }

        if (bytesRead == buffer.Length)
        {
            return buffer;
        }

        Array.Resize(ref buffer, bytesRead);
        return buffer;
    }

    private async Task<int?> DetectCrsFromHeaderAsync(
        byte[] header,
        SupportedFileFormat format,
        CancellationToken cancellationToken)
    {
        await using var headerStream = new MemoryStream(header, writable: false);

        return format switch
        {
            SupportedFileFormat.GeoJson => await DetectGeoJsonSridAsync(headerStream, cancellationToken),
            SupportedFileFormat.GeoServicesJson => await GeoServicesJsonFormatReader.TryDetectSridAsync(headerStream, cancellationToken),
            SupportedFileFormat.Kml => 4326,
            SupportedFileFormat.Gpx => 4326,
            SupportedFileFormat.Csv => await CsvFormatReader.TryDetectGeometrySridAsync(headerStream, cancellationToken),
            SupportedFileFormat.Gml => await GmlFormatReader.TryDetectSridAsync(headerStream, cancellationToken),
            SupportedFileFormat.Wkt => await DetectWktSridAsync(headerStream, cancellationToken),
            // Defensive: currently unreachable — FlatGeobuf non-seekable paths spill to
            // a seekable temp file before reaching here (see the dedicated FlatGeobuf branch above).
            SupportedFileFormat.FlatGeobuf => await DetectFlatGeobufCrsFromHeaderAsync(header, cancellationToken),
            _ => null
        };
    }

    private async Task<int?> DetectFlatGeobufCrsFromHeaderAsync(byte[] headerBytes, CancellationToken cancellationToken = default)
    {
        var (srid, crsWkt) = FlatGeobufFormatReader.ReadCrsInfoFromHeader(headerBytes);
        if (srid.HasValue) return srid;
        if (!string.IsNullOrEmpty(crsWkt))
            return await _crsDetectionService.DetectFromWktAsync(crsWkt, cancellationToken);
        return null;
    }

    private static async Task<int?> DetectWktSridAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[CrsDetectionHeaderSize];
        var bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
        if (bytesRead <= 0)
        {
            return null;
        }

        var header = Encoding.UTF8.GetString(buffer, 0, bytesRead);
        var match = WktSridRegex().Match(header);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var srid))
        {
            return null;
        }

        return srid;
    }

    private async Task<int?> DetectGeoPackageSridAsync(Stream stream, CancellationToken cancellationToken)
    {
        GeoPackageScratch? scratch = null;
        try
        {
            scratch = await PrepareGeoPackageScratchAsync(stream, cancellationToken);
            var layers = await GetGeoPackageLayersAsync(scratch.FilePath, cancellationToken);
            return layers.Count > 0 ? layers[0].Srid : null;
        }
        finally
        {
            CleanupGeoPackageScratch(scratch);
        }
    }
}
