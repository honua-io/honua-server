// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Apache.Arrow;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Geometries;

namespace Honua.Infrastructure.Services;

public static partial class GeoParquetFeatureWriter
{
    private sealed class PageLayout
    {
        public required ImmutableArray<Feature> Features { get; init; }
        public required List<(int Offset, int Count)> Batches { get; init; }
        public required Schema Schema { get; init; }
        public required List<MetadataV2Field> FieldsToInclude { get; init; }
        public required string ObjectIdFieldName { get; init; }
        public required string GeometryColumnName { get; init; }
        public required string BboxColumnName { get; init; }
        public required bool IncludeCovering { get; init; }
    }

    // One materialized page's encoding, with the output CRS and geometry inclusion resolved once.
    private sealed class PageEncoding(MetadataV2Object resource, GeoParquetStreamEncodingOptions options)
    {
        private readonly GeoParquetLimits _limits = options.EncodingLimits ?? new GeoParquetLimits();
        private readonly bool _includeGeometry = options.ReturnGeometry && resource.HasGeometry();
        private readonly int _srid = options.OutputSrid ?? resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;

        public GeoParquetStreamEncodingOptions Options => options;

        // Resolves (and thereby validates) the output-CRS PROJJSON up-front so a non-resolvable SRID fails
        // fast, then admits the page before Hilbert decoding so an over-budget result is refused as a limit,
        // including when its WKB would not decode. Windows are planned again after the sort.
        public ImmutableArray<Feature> AdmitAndOrder(ImmutableArray<Feature> features, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = ResolveCoordinateEpoch(resource, _includeGeometry, _srid);
            _ = ResolveGeoParquetCrsProjJson(_includeGeometry, _srid);
            EnsureSupportedCloudNativeGeometryMeasures(_includeGeometry, options.ReturnM, "GeoParquet");
            _ = PlanBatches(features, _limits);
            if (!_limits.OrderByBboxHilbert || !_includeGeometry || features.Length <= 1)
            {
                return features;
            }

            return OrderByBboxCenterHilbert(features, new HilbertPass
            {
                Srid = _srid,
                GeometryLimits = options.GeometryLimits,
                ReturnZ = options.ReturnZ,
                ReturnM = options.ReturnM,
                Logger = options.Logger,
            }, cancellationToken);
        }

        public PageLayout Layout(ImmutableArray<Feature> features, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var runtimeFields = DetectRuntimeFields(features, resource, cancellationToken);
            var batches = PlanBatches(features, _limits, resource.SchemaFields.Count + runtimeFields.Count + 6);
            var (geometryTypes, includeCovering) = ScanGeometry(features, cancellationToken);
            var (schema, fieldsToInclude, objectIdFieldName, geometryColumnName, bboxColumnName) = BuildSchema(
                resource, options.ObjectIdFieldName, options.ReturnGeometry, options.OutFields, options.OutputSrid, options.Version,
                runtimeFields, geometryTypes, includeCovering: includeCovering);
            if (options.ObjectIdAsText)
            {
                schema = WithTextObjectId(schema, objectIdFieldName);
            }

            return new PageLayout
            {
                Features = features,
                Batches = batches,
                Schema = DocumentedSchema(schema, new ArtifactNotes
                {
                    FileMetadata = options.FileMetadata,
                    Limits = _limits,
                    RowOrder = _limits.OrderByBboxHilbert && _includeGeometry ? HilbertBboxCenterOrder : SourceOrder,
                }),
                FieldsToInclude = fieldsToInclude,
                ObjectIdFieldName = objectIdFieldName,
                GeometryColumnName = geometryColumnName,
                BboxColumnName = bboxColumnName,
                IncludeCovering = includeCovering,
            };
        }

        // Each batch is encoded only when it is written, so Arrow buffers stay bounded.
        public async Task WriteBatchesAsync(ParquetBatchWriter writer, PageLayout layout, CancellationToken cancellationToken)
        {
            foreach (var (offset, count) in layout.Batches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var batchFeatures = layout.Features.Slice(offset, count);
                var (geometryArray, bboxArray) = BuildGeometryColumns(batchFeatures, layout.IncludeCovering);
                var arrays = BuildArrays(batchFeatures, layout.Schema, options.ReturnGeometry, geometryArray,
                    bboxArray, layout.ObjectIdFieldName, layout.FieldsToInclude, layout.GeometryColumnName, layout.BboxColumnName,
                    options.Logger);
                using var recordBatch = new RecordBatch(layout.Schema, arrays, count);
                await writer.WriteAsync(recordBatch, cancellationToken).ConfigureAwait(false);
            }
        }

        // A small type set is all the metadata pass retains. A non-null empty geometry has no finite
        // bounding box, and GeoParquet requires covering values iff geometry values exist, so one such
        // geometry omits this optional representation for the whole file instead of writing null.
        private (HashSet<string> GeometryTypes, bool IncludeCovering) ScanGeometry(
            ImmutableArray<Feature> features,
            CancellationToken cancellationToken)
        {
            var geometryTypes = new HashSet<string>(StringComparer.Ordinal);
            var includeCovering = !HasSphericalEdges(resource, _srid);
            if (!_includeGeometry)
            {
                return (geometryTypes, includeCovering);
            }

            foreach (var feature in features)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (_, envelope, _, geometryType) = ProcessGeometryCore(feature.Geometry, _srid,
                    options.GeometryLimits, options.ReturnZ, options.ReturnM, feature.Id, options.Logger, encodeWkb: false);
                if (geometryType is not null)
                {
                    geometryTypes.Add(geometryType);
                    includeCovering &= HasFiniteBounds(envelope);
                }
            }

            return (geometryTypes, includeCovering);
        }

        private (BinaryArray? Geometry, StructArray? Bbox) BuildGeometryColumns(ImmutableArray<Feature> features, bool includeCovering)
        {
            if (!_includeGeometry)
            {
                return (null, null);
            }

            var (geometryArray, bboxArray, _) = BuildGeometryArray(features, _srid,
                options.ReturnZ, options.ReturnM, options.GeometryLimits, options.Logger);
            if (includeCovering)
            {
                return (geometryArray, bboxArray);
            }

            bboxArray.Dispose();
            return (geometryArray, null);
        }

        private static bool HasFiniteBounds(Envelope? envelope)
            => envelope is { IsNull: false }
                && double.IsFinite(envelope.MinX) && double.IsFinite(envelope.MinY)
                && double.IsFinite(envelope.MaxX) && double.IsFinite(envelope.MaxY);
    }
}
