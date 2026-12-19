// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Temporal.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Core.Features.Temporal.Services;

public sealed class TemporalRollbackDependencies
{
    public required ITemporalHistoryStore HistoryStore { get; init; }

    public required IFeatureWriter FeatureWriter { get; init; }

    public required IChangeTracker ChangeTracker { get; init; }

    public required ITemporalCorrectiveJobSink JobSink { get; init; }

    public IServiceScopeFactory? ScopeFactory { get; init; }
}
