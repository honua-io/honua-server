// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;

namespace Honua.Core.Features.FeatureStore.Domain;

// A search that found no row its caller could update. The store repeats it once no other writer that
// expects an absence on the layer is still writing, and refuses the batch when a row has appeared since.
internal sealed record ExpectedAbsence(FeatureQuery Rows)
{
    // Rows the search returns that the caller compared and ruled out.
    public ImmutableHashSet<long> RuledOutObjectIds { get; init; } = [];

    // Set by the store, which adds the caller's row security and masks to the search.
    public ObjectIdQueryRequest? Statement { get; init; }
}
