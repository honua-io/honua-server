// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Features;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Features.FileImport.Services;

// A KML placemark whose ExtendedData carried a field colliding with the placemark's own name or
// description: the placemark element kept its name and the ExtendedData value was moved under
// RenamedName, so the import can emit a warning.
internal sealed class KmlExtendedDataCollisionFeature(
    NtsGeometry? geometry,
    IAttributesTable attributes,
    IReadOnlyList<(string SourceName, string RenamedName)> renamedExtendedData) : IFeature
{
    public NtsGeometry? Geometry { get; set; } = geometry;

    public NetTopologySuite.Geometries.Envelope? BoundingBox { get; set; }

    public IAttributesTable Attributes { get; set; } = attributes;

    public IReadOnlyList<(string SourceName, string RenamedName)> RenamedExtendedData { get; } = renamedExtendedData;
}
