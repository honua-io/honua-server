// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Records;

// One service endpoint or download of a record. The GeoJSON record links it, and every metadata encoding
// (ISO 19139, ISO 19115-3, DCAT-AP) lists it as a distribution, so all formats offer the same access.
internal sealed record OgcRecordAccessPoint
{
    public const string OgcApiFeaturesProtocol = "OGC:API-Features";
    public const string StacProtocol = "OGC:STAC";
    public const string GeoServicesRestProtocol = "ESRI:REST";

    public required string Href { get; init; }

    public required string Rel { get; init; }

    public required string Protocol { get; init; }

    public required string MediaType { get; init; }

    public required string Title { get; init; }

    public Link ToLink() => Link.Create(Href, Rel, MediaType, Title);

    // The record's metadata with its access points as distributions and its CRS84 bounding box as the
    // geographic extent; the descriptive resolver alone has neither for data stored in a projected CRS.
    public static DescriptiveMetadata Describe(
        DescriptiveMetadata metadata, IReadOnlyList<OgcRecordAccessPoint> accessPoints, ImmutableArray<double>? crs84Bbox)
        => metadata with
        {
            Distributions = accessPoints
                .Select(point => new DescriptiveDistribution(point.Href, point.Protocol) { Title = point.Title, MediaType = point.MediaType })
                .ToArray(),
            Extent = crs84Bbox is { Length: 4 } box
                ? new MetadataV2Bbox { West = box[0], South = box[1], East = box[2], North = box[3] }
                : metadata.Extent,
        };
}
