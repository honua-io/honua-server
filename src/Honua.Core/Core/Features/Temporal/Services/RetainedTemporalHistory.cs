// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;

namespace Honua.Core.Features.Temporal.Services;

// Compaction drops superseded change rows and rewrites the oldest kept one as an insert, so the change log cannot
// tell which features existed at a generation before the compacted range ends.
internal static class RetainedTemporalHistory
{
    // Compaction moves its limit in the transaction that rewrites the rows, so a call made after reading the
    // change log sees every compaction that could have affected that read.
    public static async Task EnsureCoversAsync(
        IChangeTracker changeTracker,
        ResolvedTemporalCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        var compactedThrough = await changeTracker.GetCompactedThroughGenerationAsync(cancellationToken).ConfigureAwait(false);
        if (checkpoint.Generation < compactedThrough)
        {
            throw new TemporalValidationException(string.Create(
                CultureInfo.InvariantCulture,
                $"The checkpoint at generation {checkpoint.Generation} is older than the retained change history, which starts at generation {compactedThrough}. Choose a later checkpoint."));
        }
    }
}
