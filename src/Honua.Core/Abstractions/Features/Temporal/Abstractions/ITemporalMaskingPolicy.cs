// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Temporal.Abstractions;

// Historical values are masked too, so a history read cannot bypass field redaction.
public interface ITemporalMaskingPolicy
{
    bool IsFieldMasked(string serviceId, int layerId, string field);

    Task<ImmutableHashSet<string>> ResolveMaskedFieldsAsync(
        MetadataV2Object resource,
        CancellationToken cancellationToken = default)
        => Task.FromResult(ImmutableHashSet<string>.Empty);
}
