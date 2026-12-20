// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;
using Honua.Infrastructure.Events;

namespace Honua.Server.Features.Temporal;

internal sealed class TemporalRollbackAnnouncer(FeatureMutationEventService events) : ITemporalRollbackAnnouncer
{
    private const string EventProtocol = "temporal";

    // The rollback runs after its request ended, so a fresh context supplies the events' trace id.
    public Task<FeatureMutationOutboxScopeData?> CreateOutboxScopeAsync(
        TemporalRollbackSubmission submission,
        IReadOnlyList<TemporalRollbackFeature> features,
        CancellationToken cancellationToken = default)
        => events.ResolveOutboxScopeAsync(
            new DefaultHttpContext(),
            submission.StorageLayerId,
            EventProtocol,
            serviceId: submission.ServiceId,
            layerSrid: submission.Resource.ReadSrid(),
            perOperationGeometryChanged: new Dictionary<string, IReadOnlyList<bool>>(StringComparer.Ordinal)
            {
                ["update"] = features
                    .Where(static feature => feature.ExistedAtCheckpoint && feature.ExistsNow)
                    .Select(static feature => feature.GeometryDiffers)
                    .ToArray(),
            },
            cancellationToken: cancellationToken);

    public Task InvalidateAsync(TemporalRollbackSubmission submission)
        => events.InvalidatePublishedLayerAsync(submission.Publication, submission.StorageLayerId);
}
