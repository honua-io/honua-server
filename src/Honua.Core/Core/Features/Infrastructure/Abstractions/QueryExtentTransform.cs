// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Infrastructure.Abstractions;

// The box to search in a storage CRS for a request box in another CRS. A known transform without a box means
// that nothing stored in that CRS can lie in the request box.
public readonly record struct QueryExtentTransform(
    bool IsKnown,
    (double MinX, double MinY, double MaxX, double MaxY)? Box)
{
    public static QueryExtentTransform Unknown => default;

    public static QueryExtentTransform Outside => new(true, null);

    public static QueryExtentTransform Within((double MinX, double MinY, double MaxX, double MaxY) box) => new(true, box);
}
