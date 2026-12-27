// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Temporal.Abstractions;

namespace Honua.Core.Features.Temporal.Services;

public sealed class LayerReadSecurityTemporalMaskingPolicy : ITemporalMaskingPolicy
{
    private readonly LayerReadSecurityResolver _readSecurity;

    public LayerReadSecurityTemporalMaskingPolicy(LayerReadSecurityResolver readSecurity)
    {
        _readSecurity = readSecurity ?? throw new ArgumentNullException(nameof(readSecurity));
    }

    public bool IsFieldMasked(string serviceId, int layerId, string field) => false;

    public async Task<ImmutableHashSet<string>> ResolveMaskedFieldsAsync(
        MetadataV2Object resource,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var maskedFields = await _readSecurity
            .ResolveMaskedFieldsAsync(resource, cancellationToken)
            .ConfigureAwait(false);
        return maskedFields.IsDefaultOrEmpty
            ? ImmutableHashSet<string>.Empty
            : maskedFields.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
