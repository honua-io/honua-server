// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Features;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Features.FileImport.Services;

// A GeoJSON feature with both a top-level id and a 'properties.id': 'id' holds the top-level id and the
// property was kept under MovedPropertyName, so the import can report the rename.
internal sealed class GeoJsonPropertyIdFeature(NtsGeometry? geometry, IAttributesTable attributes, string movedPropertyName)
    : Feature(geometry, attributes)
{
    public const string PropertyIdName = "property_id";

    public string MovedPropertyName { get; } = movedPropertyName;
}
