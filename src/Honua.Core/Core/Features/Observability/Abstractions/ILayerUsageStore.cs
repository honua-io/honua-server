// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Domain;

namespace Honua.Core.Features.Observability.Abstractions;

public interface ILayerUsageStore
{
    // Safe to repeat with the same records.
    Task AppendAsync(IReadOnlyList<LayerUsageRecord> records, CancellationToken cancellationToken = default);

    Task<int> PruneAsync(LayerUsageRetention retention, CancellationToken cancellationToken = default);

    Task<LayerUsageRollup> GetRollupAsync(LayerUsageWindow window, CancellationToken cancellationToken = default);

    // Oldest first.
    IAsyncEnumerable<LayerUsageRecord> ReadAsync(LayerUsageWindow window, CancellationToken cancellationToken = default);
}
