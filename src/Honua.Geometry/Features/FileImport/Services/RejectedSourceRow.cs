// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Features;

namespace Honua.Core.Features.FileImport.Services;

// A source row the reader could read but that cannot be stored as written. It keeps the row's values so the
// import lists it, with its reason, in the report and the rejected-rows download.
internal sealed class RejectedSourceRow(IAttributesTable attributes, string category, string reason) : IFeature
{
    public NetTopologySuite.Geometries.Geometry? Geometry { get; set; }

    public NetTopologySuite.Geometries.Envelope? BoundingBox { get; set; }

    public IAttributesTable Attributes { get; set; } = attributes;

    public string Category { get; } = category;

    public string Reason { get; } = reason;
}
