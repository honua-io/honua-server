// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using NetTopologySuite.Features;
using FileGdb = Honua.Core.Features.FileImport.Services.FileGdb;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private sealed record FeatureReadContext(Stream Source, SupportedFileFormat Format, ImportLoadMode LoadMode)
    {
        public required ImportRequest Request { get; init; }
        public CsvGeometryDiagnostics? CsvDiagnostics { get; init; }
        public WktGeometryDiagnostics? WktDiagnostics { get; init; }
        public ShapefileScratch? Shapefile { get; init; }
        public string? FileGdbPath { get; init; }
    }

    private IAsyncEnumerable<IFeature> ReadImportFeatures(FeatureReadContext context, CancellationToken cancellationToken)
    {
        if (context.LoadMode == ImportLoadMode.CreateValidated && !SupportsCreateOnly(context.Format))
        {
            throw new NotSupportedException(CreateOnlyFormatMessage);
        }

        var features = context.Format switch
        {
            SupportedFileFormat.GeoJson => ReadGeoJsonFeatures(context.Source, context.LoadMode, cancellationToken),
            SupportedFileFormat.GeoServicesJson => GeoServicesJsonFormatReader.ReadStreamingAsync(context.Source, _limits, cancellationToken),
            SupportedFileFormat.Wkb => WkbFormatReader.ReadStreamingAsync(context.Source, _limits, cancellationToken),
            SupportedFileFormat.Wkt => WktFormatReader.ReadStreamingAsync(
                context.Source,
                new WktReadOptions { Diagnostics = context.WktDiagnostics, MaxRecordBytes = _limits.MaxSingleFeatureBytes },
                cancellationToken),
            SupportedFileFormat.Kml => KmlFormatReader.ReadStreamingAsync(context.Source, cancellationToken),
            SupportedFileFormat.Gpx => GpxFormatReader.ReadStreamingAsync(context.Source, cancellationToken),
            SupportedFileFormat.Gml => GmlFormatReader.ReadStreamingAsync(context.Source, cancellationToken),
            SupportedFileFormat.Csv => CsvFormatReader.ReadStreamingAsync(context.Source, delimiterOverride: null, context.CsvDiagnostics, CsvOptionsFor(context.Request), cancellationToken),
            SupportedFileFormat.FlatGeobuf => FlatGeobufFormatReader.ReadStreamingAsync(context.Source, _limits, cancellationToken),
            SupportedFileFormat.Shapefile => ReadShapefileStreamingAsync(context.Shapefile!, cancellationToken),
            SupportedFileFormat.GeoPackage => ReadGeoPackageStreamingAsync(context.Source, context.Request.SourceLayer, cancellationToken),
            SupportedFileFormat.FileGdb => FileGdb.FileGdbReader.ReadStreamingAsync(context.FileGdbPath!, context.Request.SourceLayer, cancellationToken),
            SupportedFileFormat.GeoParquet => GeoParquetReader.ReadStreamingAsync(context.Source, _limits, cancellationToken),
            _ => throw new NotSupportedException($"Streaming not supported for format: {context.Format}")
        };
        var sourceFeatures = WithoutRejectedRowDiagnostics(features, cancellationToken);
        return context.LoadMode == ImportLoadMode.CreateValidated
            ? EnforceCreateOnlyFeatureLimit(sourceFeatures, cancellationToken)
            : sourceFeatures;
    }

    // Importing a corrected rejected-rows download is the intended way to retry rejected rows; the reasons it
    // carries are diagnostics, not data, and never become columns or published fields.
    private static async IAsyncEnumerable<IFeature> WithoutRejectedRowDiagnostics(
        IAsyncEnumerable<IFeature> features, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var feature in features.WithCancellation(cancellationToken))
        {
            RemoveRejectedRowDiagnostics(feature.Attributes);
            yield return feature;
        }
    }

    private static void RemoveRejectedRowDiagnostics(IAttributesTable? attributes)
    {
        if (attributes is null)
        {
            return;
        }

        foreach (var name in attributes.GetNames().Where(ImportRejectedRowColumns.IsDiagnostic))
        {
            attributes.DeleteAttribute(name);
        }
    }

    // Coordinate columns are longitude/latitude unless the caller names the source CRS; then they are in that CRS.
    private static CsvImportOptions? CsvOptionsFor(ImportRequest request)
        => request.SourceSrid is { } sourceSrid
            ? (request.CsvOptions ?? new CsvImportOptions()) with { CoordinateColumnSrid = sourceSrid }
            : request.CsvOptions;
}
