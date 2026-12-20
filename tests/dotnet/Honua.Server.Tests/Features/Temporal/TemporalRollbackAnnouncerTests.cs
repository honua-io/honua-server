// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Temporal.Domain;
using Honua.Infrastructure.Events;
using Honua.Server.Features.Temporal;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Temporal;

[Protocol(TestProtocols.TestQuality)]
public sealed class TemporalRollbackAnnouncerTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task CreateOutboxScopeAsync_WithTransactionalOutbox_RecordsAnEventForEachRestoredFeature()
    {
        var outbox = Substitute.For<IOutboxCapabilityProvider>();
        outbox.SupportsTransactionalOutbox.Returns(true);
        var announcer = new TemporalRollbackAnnouncer(new FeatureMutationEventService(
            Substitute.For<IFeatureChangeEventPublisher>(), outboxCapabilityProvider: outbox));

        var scope = await announcer.CreateOutboxScopeAsync(Submission(), [Updated(1, geometryDiffers: true), Updated(2, geometryDiffers: false)]);

        var events = new List<FeatureChangeOutboxEntry?>();
        foreach (var objectId in new[] { 1L, 2L })
        {
            scope!.BeginRowAttempt!("update");
            events.Add(scope.EntryFactory(objectId, "update", Feature.Create(objectId, geometry: null)));
        }

        events.Should().AllSatisfy(entry =>
        {
            entry!.ServiceId.Should().Be("svc");
            entry.LayerId.Should().Be(7);
        });
        events[0]!.EventPayload.Should().MatchRegex("(?i)\"geometryChanged\":\\s*true");
        events[1]!.EventPayload.Should().NotMatchRegex("(?i)\"geometryChanged\":\\s*true");
    }

    private static TemporalRollbackFeature Updated(long objectId, bool geometryDiffers)
        => new() { ObjectId = objectId, ExistedAtCheckpoint = true, ExistsNow = true, GeometryDiffers = geometryDiffers };

    private static TemporalRollbackSubmission Submission() => new()
    {
        ServiceId = "svc",
        LayerId = 0,
        StorageLayerId = 7,
        Publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub", Name = "layer" },
            ServiceId = "svc",
            ResourceId = "res",
            LayerIndex = 0
        },
        Resource = new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "res", Name = "layer" } },
        Target = new ResolvedTemporalCheckpoint(TemporalCheckpoint.ForGeneration(5), 5)
    };
}
