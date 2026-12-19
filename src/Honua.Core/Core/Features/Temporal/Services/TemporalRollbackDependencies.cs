// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Temporal.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Core.Features.Temporal.Services;

/// <summary>
/// Dependencies for constructing a <see cref="TemporalRollbackRunner"/>.
/// </summary>
public sealed class TemporalRollbackDependencies
{
    /// <summary>
    /// Gets the temporal history store used to read change windows.
    /// </summary>
    public required ITemporalHistoryStore HistoryStore { get; init; }

    /// <summary>
    /// Gets the fallback feature writer used when no scope factory is supplied.
    /// </summary>
    public required IFeatureWriter FeatureWriter { get; init; }

    /// <summary>
    /// Gets the change tracker used to read the committed generation.
    /// </summary>
    public required IChangeTracker ChangeTracker { get; init; }

    /// <summary>
    /// Gets the job sink that executes corrective rollback work.
    /// </summary>
    public required ITemporalCorrectiveJobSink JobSink { get; init; }

    /// <summary>
    /// Gets the optional scope factory used to resolve a fresh <see cref="IFeatureWriter"/> for background corrective edits.
    /// </summary>
    public IServiceScopeFactory? ScopeFactory { get; init; }
}
