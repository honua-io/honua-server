// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Temporal.Domain;

namespace Honua.Core.Features.Temporal.Abstractions;

// Gives a rollback's edits the change events and cache eviction that protocol edits get.
public interface ITemporalRollbackAnnouncer
{
    Task<FeatureMutationOutboxScopeData?> CreateOutboxScopeAsync(
        TemporalRollbackSubmission submission,
        IReadOnlyList<TemporalRollbackFeature> features,
        CancellationToken cancellationToken = default);

    Task InvalidateAsync(TemporalRollbackSubmission submission);
}
