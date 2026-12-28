// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Domain;

namespace Honua.Core.Features.Observability.Abstractions;

public interface IRecentServerObservabilityStore
{
    Task AppendErrorsAsync(
        IReadOnlyList<RecentServerErrorRecord> errors,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RecentServerErrorRecord>> ListRecentErrorsAsync(
        int limit,
        CancellationToken cancellationToken = default);

    Task AppendSlowQueriesAsync(
        IReadOnlyList<SlowDatabaseQueryRecord> queries,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SlowDatabaseQueryRecord>> ListSlowQueriesAsync(
        int limit,
        CancellationToken cancellationToken = default);

    Task<int> PruneAsync(
        RecentServerEventRetention retention,
        CancellationToken cancellationToken = default);
}
