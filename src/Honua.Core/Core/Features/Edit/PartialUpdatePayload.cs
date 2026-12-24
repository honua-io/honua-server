// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.Edit;

// A partial update is checked as a whole row, but the snapshot behind that row was read before the
// writer locks it and holds converted numbers. The writer gets only the change.
public static class PartialUpdatePayload
{
    public static Feature OnlyChanges(Feature merged, Feature snapshot, IReadOnlySet<string> namedFields)
        => merged with
        {
            Attributes = merged.Attributes
                .Where(attribute => namedFields.Contains(attribute.Key) ||
                    !snapshot.Attributes.TryGetValue(attribute.Key, out var previous) ||
                    !Equals(previous, attribute.Value))
                .ToImmutableDictionary(StringComparer.OrdinalIgnoreCase),
            PreserveOmittedMaskedAttributes = true
        };
}
