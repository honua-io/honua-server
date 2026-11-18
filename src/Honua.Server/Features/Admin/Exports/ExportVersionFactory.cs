// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json.Nodes;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Exports;

namespace Honua.Server.Features.Admin.Exports;

internal sealed record ExportVersionRun(
    string ExportId,
    string Version,
    string CaptureId,
    DateTimeOffset CapturedAt);

internal sealed record StoredPair(
    PmtilesExportArtifact Pmtiles,
    GeoparquetExportArtifact Geoparquet);

internal static class ExportVersionFactory
{
    public static string PmtilesFileName(ExportVersionRun run) => $"{run.ExportId}.pmtiles";

    public static string GeoparquetFileName(ExportVersionRun run) => $"{run.ExportId}.parquet";

    public static string NewVersion(DateTimeOffset capturedAt, string captureId)
        => string.Create(CultureInfo.InvariantCulture, $"{capturedAt:yyyyMMdd'T'HHmmss'Z'}-{captureId[^8..]}");

    public static ExportVersion Create(
        ExportVersionRun run,
        ExportLayerSource source,
        ExportFeatureCapture capture,
        ExportFields fields,
        (StoredPair Artifacts, string IdentityField, ExportValidation Validation) published)
    {
        var resource = source.Resource;
        var srid = resource.ReadSrid() ?? 4326;
        var title = string.IsNullOrWhiteSpace(resource.Metadata.Title) ? null : resource.Metadata.Title.Trim();
        return new ExportVersion
        {
            ExportId = run.ExportId,
            Version = run.Version,
            Title = title,
            PublishedAt = published.Validation.ValidatedAt,
            SourceLayer = new ExportSourceLayer(source.Published.Service.Metadata.Id, resource.Metadata.Id)
            {
                Title = title
            },
            Capture = new ExportCapture(run.CaptureId, run.CapturedAt, source.Revision, capture.Features.Items.Length),
            Bounds = capture.Bounds,
            Crs = new ExportCrs(string.Create(CultureInfo.InvariantCulture, $"EPSG:{srid}"), "OGC:CRS84"),
            Fields = fields.Declared,
            Identity = new ExportIdentity(published.IdentityField, published.IdentityField, published.IdentityField)
            {
                Stable = fields.Stable
            },
            Geometry = new ExportGeometry("geometry", "wkb", capture.GeometryTypes),
            Artifacts = new ExportArtifacts(published.Artifacts.Pmtiles, published.Artifacts.Geoparquet),
            Validation = published.Validation
        };
    }

    // The Version's one document: a STAC collection that also carries the Dataset's description and licence.
    public static JsonObject Collection(ExportVersion descriptor, ExportLayerSource source)
    {
        var metadata = source.Resource.Metadata;
        return ExportCollectionDocument.Write(descriptor, new ExportCollectionMetadata(
            string.IsNullOrWhiteSpace(metadata.Description) ? null : metadata.Description.Trim(),
            string.IsNullOrWhiteSpace(metadata.License) ? null : metadata.License.Trim()));
    }
}
