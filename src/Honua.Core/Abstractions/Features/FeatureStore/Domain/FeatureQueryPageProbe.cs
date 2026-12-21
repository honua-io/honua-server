// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;

namespace Honua.Core.Features.FeatureStore.Domain;

// Reads one row past the requested limit so a provider can report whether more rows follow
// without a separate COUNT query.
public static class FeatureQueryPageProbe
{
    public static FeatureQuery WithProbeRow(FeatureQuery query)
        => query.Limit is >= 0 and < int.MaxValue
            ? query with { Limit = query.Limit.Value + 1 }
            : query;

    public static (ImmutableArray<Feature> Features, bool HasMore) TrimProbeRow(
        int? requestedLimit,
        ImmutableArray<Feature> features)
        => requestedLimit is >= 0 && features.Length > requestedLimit.Value
            ? (features.RemoveAt(features.Length - 1), true)
            : (features, false);
}
