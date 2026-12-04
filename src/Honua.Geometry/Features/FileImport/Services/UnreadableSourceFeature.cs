// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Features;

namespace Honua.Core.Features.FileImport.Services;

// Stands in for a source feature that could not be read, so the import counts and reports it as a failed
// row instead of dropping it or storing it without geometry. FeatureIndex is zero-based in file order.
internal sealed class UnreadableSourceFeature(int featureIndex, string reason) : IFeature
{
    public NetTopologySuite.Geometries.Geometry? Geometry { get; set; }

    public NetTopologySuite.Geometries.Envelope? BoundingBox { get; set; }

    public IAttributesTable Attributes { get; set; } = new AttributesTable();

    public int FeatureIndex { get; } = featureIndex;

    public string Reason { get; } = reason;

    // For parsers that do not know the feature's position; the reader's loop stamps it with AtIndex.
    public static UnreadableSourceFeature Unplaced(string reason) => new(-1, reason);

    public static IFeature AtIndex(IFeature feature, int featureIndex)
        => feature is UnreadableSourceFeature unreadable ? new UnreadableSourceFeature(featureIndex, unreadable.Reason) : feature;
}
