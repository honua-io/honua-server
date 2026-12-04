// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Services;

namespace Honua.Core.Features.Edit;

public static partial class FeatureEditGate
{
    public static IReadOnlyList<FeatureEditHookRejection> ValidateVertexDimensions(FeatureEditBatch batch)
        => FeatureEditRows.Enumerate(batch)
            .Where(row => row.Feature?.Geometry is { Length: > 0 } geometry && VertexDimensions.MixesZ(geometry))
            .Select(row => new FeatureEditHookRejection(row.Kind, row.Index, VertexDimensions.MixedZMessage))
            .ToArray();
}
