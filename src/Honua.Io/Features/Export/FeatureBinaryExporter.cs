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
    public Task<FeatureBinaryExportResult> WriteAsync(
        FeatureBinaryExportRequest request,
        Stream output,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(output);

        var fields = MapFields(request.Fields);
        var geometryType = MapGeometryType(request.GeometryType);

        return request.Format switch
        {
            FeatureBinaryExportFormat.Shapefile => WriteShapefileAsync(request, output, fields, geometryType, cancellationToken),
            FeatureBinaryExportFormat.GeoPackage => WriteGeoPackageAsync(request, output, fields, geometryType, cancellationToken),
            FeatureBinaryExportFormat.FlatGeobuf => WriteFlatGeobufAsync(request, output, cancellationToken),
            _ => throw new NotSupportedException($"Unsupported binary export format '{request.Format}'.")
        };
    }

    private async Task<FeatureBinaryExportResult> WriteShapefileAsync(
        FeatureBinaryExportRequest request,
        Stream output,
        ExportField[] fields,
        ExportGeometryType geometryType,
        CancellationToken cancellationToken)
    {
        var result = await ShapefileExportWriter
            .WriteAsync(output, request.Features, fields, geometryType, request.PrjWkt, logger, cancellationToken)
            .ConfigureAwait(false);
        return new FeatureBinaryExportResult("application/zip", ".zip", result.WrittenCount);
    }

    private async Task<FeatureBinaryExportResult> WriteGeoPackageAsync(
        FeatureBinaryExportRequest request,
        Stream output,
        ExportField[] fields,
        ExportGeometryType geometryType,
        CancellationToken cancellationToken)
    {
        var scratchDir = Path.Join(Path.GetTempPath(), "honua-export", Guid.NewGuid().ToString("N"));
        ExportScratch.Create(scratchDir);
        var gpkgPath = Path.Join(scratchDir, "export.gpkg");
        try
        {
            var result = await GeoPackageExportWriter
                .WriteAsync(gpkgPath, request.Features, fields, geometryType, request.Srid, request.SrsName, request.PrjWkt, cancellationToken)
                .ConfigureAwait(false);
            result.OutOfRange.LogIfAny(logger, "GeoPackage");

            await using var fileStream = File.OpenRead(gpkgPath);
            await fileStream.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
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

        var metadataFields = request.Fields
            .Select(field => new MetadataV2Field { Name = field.Name, Type = field.Type, Nullable = field.Nullable })
            .ToArray();
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = request.LayerName, Name = request.LayerName },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = metadataFields
        };
        var bytes = FlatGeobufFeatureWriter.Write(
            collected,
            new FlatGeobufFeatureWriter.ExportOptions
            {
                Resource = resource,
                Query = new FeatureQuery { IncludeZ = true, IncludeM = true },
                ProjectedFields = metadataFields,
                OutputSrid = request.Srid,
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

    private static ExportField[] MapFields(IReadOnlyList<FeatureBinaryExportField> fields)
    {
        var mapped = new ExportField[fields.Count];
        for (var i = 0; i < fields.Count; i++)
        {
            mapped[i] = new ExportField(fields[i].Name, MapFieldType(fields[i].Type), fields[i].Nullable);
        }

        return mapped;
    }

    private static ExportFieldType MapFieldType(MetadataV2FieldType type)
        => type switch
        {
            MetadataV2FieldType.String => ExportFieldType.String,
            MetadataV2FieldType.Integer => ExportFieldType.Integer,
            MetadataV2FieldType.BigInteger => ExportFieldType.BigInteger,
            MetadataV2FieldType.Double => ExportFieldType.Double,
            MetadataV2FieldType.Float => ExportFieldType.Float,
            MetadataV2FieldType.Boolean => ExportFieldType.Boolean,
            MetadataV2FieldType.DateTime => ExportFieldType.DateTime,
            MetadataV2FieldType.Date => ExportFieldType.Date,
            MetadataV2FieldType.Time => ExportFieldType.Time,
            MetadataV2FieldType.Json => ExportFieldType.Json,
            MetadataV2FieldType.Binary => ExportFieldType.Binary,
            MetadataV2FieldType.Uuid => ExportFieldType.Uuid,
            _ => ExportFieldType.Unknown
        };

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
