// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Features;
using FileGdb = Honua.Core.Features.FileImport.Services.FileGdb;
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
    public Task<FilePreview> PreviewFileAsync(
        Stream fileStream,
        string fileName,
        CancellationToken cancellationToken = default)
        => PreviewFileAsync(new FilePreviewRequest(fileStream, fileName), cancellationToken);

    public async Task<FilePreview> PreviewFileAsync(FilePreviewRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (fileStream, fileName) = request;
        var format = DetectFormat(fileName);

        if (!format.HasValue)
        {
            throw new NotSupportedException("Unsupported file format: " + Path.GetExtension(fileName));
        }

        ShapefileScratch? shapefileScratch = null;
        GeoPackageScratch? geoPackageScratch = null;
        KmzScratch? kmzScratch = null;
        FileGdbScratch? fileGdbScratch = null;
        GeoPackageLayerInfo? previewGeoPackageLayer = null;
        FileGdb.FileGdbReader.FileGdbLayerInfo? previewFileGdbLayer = null;
        GeoParquetScratch? geoParquetScratch = null;
        long? geoParquetTotalRows = null;
        FileStream? seekablePreviewStream = null;
        PrefixedReadStream? prefixedPreviewStream = null;
        string[] warnings = [];
        Stream? kmzStream = null;
        try
        {
            if (!fileStream.CanSeek && format.Value is SupportedFileFormat.GeoJson or SupportedFileFormat.GeoServicesJson)
            {
                seekablePreviewStream = await SpillToSeekableTempAsync(fileStream, cancellationToken);
                fileStream = seekablePreviewStream;
            }
            ImportCoordinateSystem? coordinateSystem = null;
            int? detectedSrid;
            string[] availableLayers = [];

            if (format.Value == SupportedFileFormat.GeoPackage)
            {
                geoPackageScratch = await PrepareGeoPackageScratchAsync(fileStream, cancellationToken);
                var layers = await GetGeoPackageLayersAsync(geoPackageScratch.FilePath, cancellationToken);
                if (layers.Count == 0)
                {
                    throw new InvalidDataException("GeoPackage does not contain any feature layers.");
                }

                availableLayers = layers.Select(layer => layer.TableName).ToArray();
                previewGeoPackageLayer = string.IsNullOrWhiteSpace(request.SourceLayer) ? layers[0] : ResolveGeoPackageImportLayer(layers, request.SourceLayer.Trim());
                detectedSrid = previewGeoPackageLayer.Srid;
                coordinateSystem = ImportCoordinateSystem.FromDetection(detectedSrid, ImportCrsProvenance.FileMetadata);
            }
            else if (format.Value == SupportedFileFormat.Shapefile)
            {
                if (!IsZipFileName(fileName))
                {
                    throw new NotSupportedException("Shapefile preview requires a .zip containing .shp and .dbf files.");
                }

                shapefileScratch = await PrepareShapefileScratchAsync(
                    new ShapefileArchiveSource(fileStream, fileName) { SampleRecords = _limits.MaxPreviewFeatures },
                    cancellationToken);
                detectedSrid = await _crsDetectionService.DetectFromShapefilePrjAsync(shapefileScratch.ShpPath, cancellationToken);
                coordinateSystem = GetShapefileCoordinateSystem(shapefileScratch.ShpPath, detectedSrid);
                warnings = shapefileScratch.AddEncodingWarning(warnings);
            }
            else if (format.Value == SupportedFileFormat.Kml && IsKmzFileName(fileName))
            {
                kmzScratch = await PrepareKmzScratchAsync(fileStream, cancellationToken);
                kmzStream = new FileStream(kmzScratch.KmlPath, new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.Read,
                    BufferSize = _limits.StreamBufferSize,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                });
                fileStream = kmzStream;
                detectedSrid = SpatialConstants.DefaultSrid;
            }
            else if (format.Value == SupportedFileFormat.FileGdb)
            {
                fileGdbScratch = await PrepareFileGdbScratchAsync(fileStream, cancellationToken);
                var discovery = FileGdb.FileGdbReader.Discover(fileGdbScratch.GdbPath, cancellationToken);
                var layers = discovery.Layers;
                availableLayers = layers.Select(layer => layer.Name).ToArray();
                var chooseLayer = layers.Length > 0 && FileGdb.FileGdbReader.NeedsLayerChoice(discovery, request.SourceLayer);
                FileGdb.FileGdbReader.FileGdbLayerInfo? chosenLayer = layers.Length == 0 || chooseLayer ? null : FileGdb.FileGdbReader.ResolveImportLayer(discovery, request.SourceLayer);
                previewFileGdbLayer = chosenLayer ?? (layers.Length > 0 ? layers[0] : null);
                detectedSrid = await ResolveFileGdbSridAsync(chosenLayer is { } chosen ? [chosen] : layers, cancellationToken);
                coordinateSystem = ImportCoordinateSystem.FromDetection(
                    detectedSrid,
                    detectedSrid.HasValue || !string.IsNullOrWhiteSpace(previewFileGdbLayer?.SpatialReferenceWkt)
                        ? ImportCrsProvenance.FileMetadata
                        : ImportCrsProvenance.Unknown);

                warnings = [.. discovery.Warnings, .. FileGdb.FileGdbAdvancedConstructs.DetectWarnings(fileGdbScratch.GdbPath)];
                if (chooseLayer)
                {
                    warnings = warnings
                        .Append(FileGdb.FileGdbReader.BuildLayerChoiceMessage(discovery))
                        .ToArray();
                }
            }
            else if (format.Value == SupportedFileFormat.GeoParquet)
            {
                geoParquetScratch = await PrepareGeoParquetScratchAsync(fileStream, cancellationToken);
                var scratchStream = geoParquetScratch.Stream;
                var parquetMeta = await GeoParquetReader.ExtractMetadataAsync(scratchStream, cancellationToken);
                detectedSrid = parquetMeta.Srid;
                coordinateSystem = ImportCoordinateSystem.FromDetection(
                    detectedSrid,
                    parquetMeta.Crs84Implied ? ImportCrsProvenance.FormatDefined : ImportCrsProvenance.FileMetadata);
                warnings = parquetMeta.Warnings;
                geoParquetTotalRows = parquetMeta.TotalRowCount;

                // Refuse unsupported source semantics before sampling, consistently with import.
                if (parquetMeta.UnsupportedReason is { } unsupportedReason)
                {
                    throw new NotSupportedException(
                        unsupportedReason);
                }

                fileStream = scratchStream;
            }
            else if (format.Value == SupportedFileFormat.FlatGeobuf && !fileStream.CanSeek)
            {
                // FlatGeobuf binary headers can exceed the 8 KB CRS-detection buffer when
                // the schema has many columns. Spill to a seekable temp file so full-header
                // CRS detection and the library's Deserialize (which requires seeking) work.
                seekablePreviewStream = await SpillToSeekableTempAsync(fileStream, cancellationToken);
                fileStream = seekablePreviewStream;
                ImportLog.SpilledToTempFile(_logger, seekablePreviewStream.Length);
                coordinateSystem = await InspectSourceCoordinateSystemAsync(fileStream, format.Value, cancellationToken);
                detectedSrid = coordinateSystem.DetectedSrid;
            }
            else
            {
                if (!fileStream.CanSeek)
                {
                    var header = await ReadHeaderAsync(fileStream, cancellationToken);
                    detectedSrid = header == null
                        ? null
                        : await DetectCrsFromHeaderAsync(header, format.Value, cancellationToken);
                    if (header != null && header.Length > 0)
                    {
                        prefixedPreviewStream = PrefixedReadStream.LeavingInnerOpen(header, fileStream);
                        fileStream = prefixedPreviewStream;
                    }
                }
                else
                {
                    // Detect CRS using streaming
                    coordinateSystem = await InspectSourceCoordinateSystemAsync(fileStream, format.Value, cancellationToken);
                    detectedSrid = coordinateSystem.DetectedSrid;
                }
            }

            (detectedSrid, coordinateSystem) = ReadsOnlyMappedCsvColumns(format.Value, request.CsvOptions) ? (null, null) : (detectedSrid, coordinateSystem);

            // FlatGeobuf embeds the total feature count in its binary header.
            // Read it before enumeration so the preview can report the true total
            // even when the file exceeds the sample cap.
            var headerFeatureCount = ReadPreviewHeaderFeatureCount(fileStream, format.Value);

            // Stream features but only collect up to the limit
            IFeature? firstFeature = null;
            var previewed = new CoordinateScan();
            var previewedCount = 0;
            var featureStream = format.Value switch
            {
                SupportedFileFormat.GeoJson => _geoJsonReader.ReadFeaturesAsync(fileStream, cancellationToken),
                SupportedFileFormat.GeoServicesJson => GeoServicesJsonFormatReader.ReadStreamingAsync(fileStream, new(_limits, detectedSrid), cancellationToken),
                SupportedFileFormat.Wkb => WkbFormatReader.ReadStreamingAsync(fileStream, _limits, cancellationToken),
                SupportedFileFormat.Wkt => WktFormatReader.ReadStreamingAsync(fileStream, WktOptionsFor(diagnostics: null), cancellationToken),
                SupportedFileFormat.Kml => KmlFormatReader.ReadStreamingAsync(fileStream, _limits, cancellationToken),
                SupportedFileFormat.Gpx => GpxFormatReader.ReadStreamingAsync(fileStream, _limits, cancellationToken),
                SupportedFileFormat.Gml => GmlFormatReader.ReadStreamingAsync(fileStream, new GmlReadOptions(_limits, detectedSrid ?? WorldGeodeticSrid), cancellationToken),
                SupportedFileFormat.Csv => CsvFormatReader.ReadStreamingAsync(fileStream, delimiterOverride: null, diagnostics: null, LimitedCsvOptions(request.CsvOptions), cancellationToken),
                SupportedFileFormat.FlatGeobuf => FlatGeobufFormatReader.ReadStreamingAsync(fileStream, _limits, cancellationToken),
                SupportedFileFormat.Shapefile => ReadShapefileStreamingAsync(shapefileScratch!, detectedSrid, cancellationToken),
                SupportedFileFormat.GeoPackage => ReadGeoPackageLayerAsync(
                    geoPackageScratch!.FilePath,
                    previewGeoPackageLayer ?? throw new InvalidOperationException("GeoPackage preview layer was not prepared."),
                    cancellationToken),
                SupportedFileFormat.FileGdb => previewFileGdbLayer.HasValue
                    ? FileGdb.FileGdbReader.ReadLayerStreamingAsync(fileGdbScratch!.GdbPath, previewFileGdbLayer.Value with { SourceSrid = detectedSrid }, cancellationToken)
                    : EmptyFeatureStream(cancellationToken),
                SupportedFileFormat.GeoParquet => GeoParquetReader.ReadStreamingAsync(fileStream, _limits, cancellationToken),
                _ => throw new NotSupportedException($"Preview not supported for format: {format}")
            };

            // FlatGeobuf files serialized by some writers (including NTS) set FeaturesCount=0
            // (meaning "unknown"). When the header count is unavailable, continue iterating
            // past the sample cap to count features — but only up to MaxPreviewCountScan to
            // prevent unbounded scans of very large files.
            var needsFullCount = format.Value == SupportedFileFormat.FlatGeobuf
                && !headerFeatureCount.HasValue;
            var totalStreamedCount = 0;

            await foreach (var feature in featureStream.WithCancellation(cancellationToken))
            {
                if (feature is UnreadableSourceFeature or RejectedSourceRow)
                {
                    continue;
                }

                if (needsFullCount && totalStreamedCount >= _limits.MaxPreviewCountScan)
                {
                    break;
                }

                totalStreamedCount++;
                if (previewedCount < _limits.MaxPreviewFeatures)
                {
                    firstFeature ??= feature;
                    previewed.Add(feature);
                    previewedCount++;
                }
                else if (!needsFullCount)
                {
                    break;
                }
            }

            var previewCrs = PreviewCoordinateSystem(format.Value, coordinateSystem ?? FromDetectedSrid(format.Value, detectedSrid), previewed);

            return new FilePreview
            {
                Format = format.Value,
                TotalFeatureCount = geoParquetTotalRows.HasValue
                    ? (int)Math.Min(geoParquetTotalRows.Value, int.MaxValue)
                    : headerFeatureCount ?? (needsFullCount ? totalStreamedCount : previewedCount),
                DetectedSrid = detectedSrid,
                CoordinateSystem = previewCrs.CoordinateSystem,
                SampleProperties = GetPreviewSampleProperties(firstFeature),
                AvailableLayers = availableLayers,
                Warnings = previewCrs.Warning is null ? warnings : [.. warnings, previewCrs.Warning]
            };
        }
        finally
        {
            if (kmzStream != null)
            {
                await kmzStream.DisposeAsync();
            }

            prefixedPreviewStream?.Dispose();
            if (seekablePreviewStream != null)
            {
                await seekablePreviewStream.DisposeAsync();
            }

            CleanupShapefileScratch(shapefileScratch);
            CleanupGeoPackageScratch(geoPackageScratch);
            CleanupKmzScratch(kmzScratch);
            CleanupFileGdbScratch(fileGdbScratch);
            CleanupGeoParquetScratch(geoParquetScratch);
        }
    }

    private static int? ReadPreviewHeaderFeatureCount(Stream stream, SupportedFileFormat format)
    {
        if (format != SupportedFileFormat.FlatGeobuf || !stream.CanSeek)
        {
            return null;
        }
        stream.Position = 0;
        var count = FlatGeobufFormatReader.ReadHeaderFeatureCount(stream);
        stream.Position = 0;
        return count;
    }

    private static Dictionary<string, object?> GetPreviewSampleProperties(IFeature? firstFeature)
    {
        var sampleProperties = new Dictionary<string, object?>();
        if (firstFeature?.Attributes is not null)
        {
            var names = firstFeature.Attributes.GetNames();
            var values = firstFeature.Attributes.GetValues();
            sampleProperties = names.Zip(values).ToDictionary(
                pair => pair.First,
                pair => pair.Second is byte[] bytes
                    ? (object?)Convert.ToBase64String(bytes)
                    : pair.Second);
        }
        return sampleProperties;
    }
}
