// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Exports;
using Honua.Core.Features.FeatureExport;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Io.Export.Writers;
using Microsoft.Extensions.Logging;

namespace Honua.Io.Export;

internal sealed class FeatureBinaryExporter(ILogger<FeatureBinaryExporter> logger) : IFeatureBinaryExporter
{
    private sealed class BinaryWriterInput
    {
        public required FeatureBinaryExportRequest Request { get; init; }
        public required Stream Output { get; init; }
        public required ExportField[] Fields { get; init; }
        public required ExportGeometryType GeometryType { get; init; }
        public required IAsyncEnumerable<Feature> Features { get; init; }
    }

    public Task<FeatureBinaryExportResult> WriteAsync(
        FeatureBinaryExportRequest request,
        Stream output,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(output);

        var fields = MapFields(request.Fields);
        var geometryType = MapGeometryType(request.GeometryType);
        var objectIdField = ExportObjectIds.ResolveExportedFieldName(request.Resource, fields);
        var prepared = ExportObjectIds.Fill(request.Features, objectIdField);
        var input = new BinaryWriterInput
        {
            Request = request,
            Output = output,
            Fields = fields,
            GeometryType = geometryType,
            Features = prepared
        };

        return request.Format switch
        {
            FeatureBinaryExportFormat.Shapefile => WriteShapefileAsync(input, cancellationToken),
            FeatureBinaryExportFormat.GeoPackage => WriteGeoPackageAsync(input, cancellationToken),
            FeatureBinaryExportFormat.FlatGeobuf => WriteFlatGeobufAsync(request, output, cancellationToken),
            _ => throw new NotSupportedException($"Unsupported binary export format '{request.Format}'.")
        };
    }

    private async Task<FeatureBinaryExportResult> WriteShapefileAsync(
        BinaryWriterInput input,
        CancellationToken cancellationToken)
    {
        var result = await ShapefileExportWriter
            .WriteAsync(
                input.Output,
                input.Features,
                input.Fields,
                input.GeometryType,
                input.Request.PrjWkt,
                logger,
                cancellationToken)
            .ConfigureAwait(false);
        return new FeatureBinaryExportResult("application/zip", ".zip", result.WrittenCount);
    }

    private async Task<FeatureBinaryExportResult> WriteGeoPackageAsync(
        BinaryWriterInput input,
        CancellationToken cancellationToken)
    {
        var scratchDir = Path.Join(Path.GetTempPath(), "honua-export", Guid.NewGuid().ToString("N"));
        ExportScratch.Create(scratchDir);
        var gpkgPath = Path.Join(scratchDir, "export.gpkg");
        try
        {
            var result = await GeoPackageExportWriter
                .WriteAsync(
                    gpkgPath,
                    input.Features,
                    input.Fields,
                    input.GeometryType,
                    input.Request.Srid,
                    input.Request.SrsName,
                    input.Request.PrjWkt,
                    cancellationToken)
                .ConfigureAwait(false);
            result.OutOfRange.LogIfAny(logger, "GeoPackage");

            await using var fileStream = File.OpenRead(gpkgPath);
            await fileStream.CopyToAsync(input.Output, cancellationToken).ConfigureAwait(false);
            return new FeatureBinaryExportResult("application/geopackage+sqlite3", ".gpkg", result.WrittenCount);
        }
        finally
        {
            CleanupScratchDirectory(scratchDir);
        }
    }

    private async Task<FeatureBinaryExportResult> WriteFlatGeobufAsync(
        FeatureBinaryExportRequest request,
        Stream output,
        CancellationToken cancellationToken)
    {
        var collected = new List<Feature>();
        await foreach (var feature in request.Features.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            collected.Add(feature);
        }

        var order = request.Ordering == FeatureBinaryExportOrder.PreserveInput
            ? FlatGeobufFeatureWriter.OutputOrder.PreserveInput
            : FlatGeobufFeatureWriter.OutputOrder.SpatialIndex;
        var bytes = FlatGeobufFeatureWriter.Write(
            collected,
            new FlatGeobufFeatureWriter.ExportOptions
            {
                Resource = request.Resource,
                Query = new FeatureQuery { IncludeZ = true, IncludeM = true },
                ProjectedFields = request.Fields,
                OutputSrid = request.Srid,
                Order = order,
                Logger = logger
            },
            cancellationToken);
        await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        return new FeatureBinaryExportResult("application/flatgeobuf", ".fgb", collected.Count);
    }

    private static void CleanupScratchDirectory(string scratchDir)
    {
        try
        {
            if (Directory.Exists(scratchDir))
            {
                Directory.Delete(scratchDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort temp cleanup.
        }
    }

    private static ExportField[] MapFields(IReadOnlyList<MetadataV2Field> fields)
    {
        var mapped = new ExportField[fields.Count];
        for (var i = 0; i < fields.Count; i++)
        {
            mapped[i] = new ExportField(fields[i].Name, ExportEndpoints.MapFieldType(fields[i].Type), fields[i].Nullable);
        }

        return mapped;
    }

    private static ExportGeometryType MapGeometryType(MetadataV2GeometryType type)
        => type switch
        {
            MetadataV2GeometryType.Point => ExportGeometryType.Point,
            MetadataV2GeometryType.MultiPoint => ExportGeometryType.MultiPoint,
            MetadataV2GeometryType.LineString => ExportGeometryType.LineString,
            MetadataV2GeometryType.MultiLineString => ExportGeometryType.MultiLineString,
            MetadataV2GeometryType.Polygon => ExportGeometryType.Polygon,
            MetadataV2GeometryType.MultiPolygon => ExportGeometryType.MultiPolygon,
            MetadataV2GeometryType.GeometryCollection => ExportGeometryType.GeometryCollection,
            MetadataV2GeometryType.Mixed => ExportGeometryType.Mixed,
            _ => ExportGeometryType.None
        };
}
