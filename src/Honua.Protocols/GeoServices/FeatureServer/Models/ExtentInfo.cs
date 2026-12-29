// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Shared.Models;

namespace Honua.Protocols.GeoServices.FeatureServer.Models;

public sealed class ExtentInfo
{
    public required double Xmin { get; init; }

    public required double Ymin { get; init; }

    public required double Xmax { get; init; }

    public required double Ymax { get; init; }

    public required SpatialReferenceInfo SpatialReference { get; init; }
}
