// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Exports;

public enum FeatureBinaryExportFormat
{
    Shapefile,
    GeoPackage,
    FlatGeobuf
}

public enum FeatureBinaryExportOrder
{
    SpatialIndex,
    PreserveInput
}

public sealed class FeatureBinaryExportRequest
{
    public required FeatureBinaryExportFormat Format { get; init; }

    public required MetadataV2Object Resource { get; init; }

    public required string LayerName { get; init; }

    public required IReadOnlyList<MetadataV2Field> Fields { get; init; }

    public required MetadataV2GeometryType GeometryType { get; init; }

    public required int Srid { get; init; }

    public string? SrsName { get; init; }

    public string? PrjWkt { get; init; }

    public FeatureBinaryExportOrder Ordering { get; init; } = FeatureBinaryExportOrder.SpatialIndex;

    public required IAsyncEnumerable<Feature> Features { get; init; }
}

public sealed record FeatureBinaryExportResult(string ContentType, string FileExtension, long WrittenCount);

public interface IFeatureBinaryExporter
{
    Task<FeatureBinaryExportResult> WriteAsync(
        FeatureBinaryExportRequest request,
        Stream output,
        CancellationToken cancellationToken);
}
