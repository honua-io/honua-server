// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Events;

[Protocol(TestProtocols.TestQuality)]
public sealed class FeatureMutationEventServiceTests
{
    [UnitTest]
    public async Task ForWriter_ExternalWriterPublishesAfterCommitOnPostgresHost()
    {
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        var host = Substitute.For<IOutboxCapabilityProvider>();
        host.SupportsTransactionalOutbox.Returns(true);
        var service = new FeatureMutationEventService(publisher, outboxCapabilityProvider: host);
        var writer = Substitute.For<IFeatureWriter, IOutboxCapabilityProvider>();
        var events = service.ForWriter(writer);
        var context = new DefaultHttpContext();
        Assert.True(service.OutboxEnabled);
        Assert.Null(await events.ResolveOutboxScopeAsync(context, 1, "wfs"));
        await events.PublishAsync(context, 1, 5, "delete", "wfs", CancellationToken.None, serviceId: "svc");
        await publisher.Received(1).PublishAsync(Arg.Any<FeatureChangeEventRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ForWriter_ExternalWriterWithoutOutboxInterface_DisablesOutboxOnPostgresHost()
    {
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        var host = Substitute.For<IOutboxCapabilityProvider>();
        host.SupportsTransactionalOutbox.Returns(true);
        var service = new FeatureMutationEventService(publisher, outboxCapabilityProvider: host);
        var wrappedExternalWriter = Substitute.For<IFeatureWriter>();
        var events = service.ForWriter(wrappedExternalWriter);
        var context = new DefaultHttpContext();
        Assert.True(service.OutboxEnabled);
        Assert.False(events.OutboxEnabled);
        Assert.Null(await events.ResolveOutboxScopeAsync(context, 1, "wfs"));
        await events.PublishAsync(context, 1, 5, "delete", "wfs", CancellationToken.None, serviceId: "svc");
        await publisher.Received(1).PublishAsync(Arg.Any<FeatureChangeEventRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task PublishAsync_WhenWkbHasNoSridButLayerSridProvided_PublishesGeometryAndCrs()
    {
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        FeatureChangeEventRequest? captured = null;
        publisher
            .When(p => p.PublishAsync(Arg.Any<FeatureChangeEventRequest>(), Arg.Any<CancellationToken>()))
            .Do(call => captured = call.Arg<FeatureChangeEventRequest>());

        var service = new FeatureMutationEventService(publisher);

        var point = new Point(-157.8583, 21.3069);
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false).Write(point);
        var feature = Feature.Create(42, wkb, ImmutableDictionary<string, object?>.Empty);

        var context = new DefaultHttpContext { TraceIdentifier = "trace-id" };
        context.Request.Headers["X-Honua-Operation-Instance-Id"] = "opinst-exact";
        context.Request.Headers["X-Honua-Audit-Id"] = "audit-exact";
        context.Request.Headers["X-Honua-Proposal-Id"] = "proposal-exact";

        await service.PublishAsync(
            context,
            layerId: 0,
            objectId: 42,
            operation: "create",
            protocol: "Grpc",
            CancellationToken.None,
            mutationFeature: feature,
            serviceId: "svc",
            requestId: "req-1",
            layerSrid: 4326);

        captured.Should().NotBeNull();
        captured!.GeometryJson.Should().NotBeNullOrEmpty();
        captured.GeometrySrid.Should().Be(4326);
        captured.GeometryEnvelope.Should().NotBeNull();
        captured.OperationInstanceId.Should().Be("opinst-exact");
        captured.CorrelationId.Should().Be("trace-id");
        captured.AuditId.Should().Be("audit-exact");
        captured.ProposalId.Should().Be("proposal-exact");
    }

    [UnitTest]
    public async Task PublishAsync_WhenWkbHasNoSridAndNoLayerSrid_DropsGeometryToPreserveInvariant()
    {
        // Without a layer SRID fallback the geodesy invariant guard must drop
        // the GeoJSON: clients cannot interpret coordinates without a CRS.
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        FeatureChangeEventRequest? captured = null;
        publisher
            .When(p => p.PublishAsync(Arg.Any<FeatureChangeEventRequest>(), Arg.Any<CancellationToken>()))
            .Do(call => captured = call.Arg<FeatureChangeEventRequest>());

        var service = new FeatureMutationEventService(publisher);

        var point = new Point(-157.8583, 21.3069);
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false).Write(point);
        var feature = Feature.Create(42, wkb, ImmutableDictionary<string, object?>.Empty);

        var context = new DefaultHttpContext { TraceIdentifier = "trace-id" };

        await service.PublishAsync(
            context,
            layerId: 0,
            objectId: 42,
            operation: "create",
            protocol: "Grpc",
            CancellationToken.None,
            mutationFeature: feature,
            serviceId: "svc",
            requestId: "req-1");

        captured.Should().NotBeNull();
        captured!.GeometryJson.Should().BeNull();
        captured.GeometrySrid.Should().BeNull();
        // Envelope is still emitted for broadcast-time bbox filter evaluation.
        captured.GeometryEnvelope.Should().NotBeNull();
    }

    [UnitTest]
    public async Task PublishAsync_WhenDeleteEventHasLayerSridButNoMutationFeature_OmitsGeometryAndCrsTogether()
    {
        // Delete events on the gRPC ApplyEdits path do not pass a
        // mutationFeature (no before-image) but do pass layerSrid for the
        // paired-contract fallback. Without a bidirectional guard the else-if
        // would set geometrySrid from layerSrid while leaving geometryJson
        // null, publishing geometryCrs without geometry and breaking the
        // geodesy invariant downstream consumers rely on.
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        FeatureChangeEventRequest? captured = null;
        publisher
            .When(p => p.PublishAsync(Arg.Any<FeatureChangeEventRequest>(), Arg.Any<CancellationToken>()))
            .Do(call => captured = call.Arg<FeatureChangeEventRequest>());

        var service = new FeatureMutationEventService(publisher);

        var context = new DefaultHttpContext { TraceIdentifier = "trace-id" };

        await service.PublishAsync(
            context,
            layerId: 0,
            objectId: 42,
            operation: "delete",
            protocol: "Grpc",
            CancellationToken.None,
            serviceId: "svc",
            requestId: "req-3",
            layerSrid: 4326);

        captured.Should().NotBeNull();
        captured!.GeometryJson.Should().BeNull();
        captured.GeometrySrid.Should().BeNull();
    }

    [UnitTest]
    public async Task PublishAsync_WhenCallerSuppliesGeometryJsonButNoSrid_AppliesLayerSridFallback()
    {
        // When a caller pre-enriches geometryJson but cannot resolve the SRID
        // itself, the layerSrid fallback must populate geometrySrid so the
        // downstream paired-contract guard does not strip the GeoJSON.
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        FeatureChangeEventRequest? captured = null;
        publisher
            .When(p => p.PublishAsync(Arg.Any<FeatureChangeEventRequest>(), Arg.Any<CancellationToken>()))
            .Do(call => captured = call.Arg<FeatureChangeEventRequest>());

        var service = new FeatureMutationEventService(publisher);

        var context = new DefaultHttpContext { TraceIdentifier = "trace-id" };

        await service.PublishAsync(
            context,
            layerId: 0,
            objectId: 42,
            operation: "update",
            protocol: "Grpc",
            CancellationToken.None,
            serviceId: "svc",
            requestId: "req-2",
            geometryEnvelope: [-157.86, 21.30, -157.85, 21.31],
            propertiesJson: "{}",
            geometryJson: "{\"type\":\"Point\",\"coordinates\":[-157.8583,21.3069]}",
            layerSrid: 4326);

        captured.Should().NotBeNull();
        captured!.GeometryJson.Should().NotBeNullOrEmpty();
        captured.GeometrySrid.Should().Be(4326);
    }

    [UnitTest]
    public async Task InvalidatePublishedLayerAsync_WithoutMetadata_EvictsQuerySurfacesAndPublicationId()
    {
        var responseCache = Substitute.For<IResponseCache>();
        var scopeFactory = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var invalidation = new OutputCacheInvalidationService(
            null,
            responseCache,
            null,
            scopeFactory,
            null,
            NullLogger<OutputCacheInvalidationService>.Instance);
        var service = new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>(), invalidation);
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "parcels", Name = "parcels" },
            Identifier = new MetadataV2LayerIdentifier { Value = "parcels", IsNumeric = false },
        };

        await service.InvalidatePublishedLayerAsync(publication, 42);

        await responseCache.Received().RemoveByPatternAsync(
            "response:query:ogc:collection:parcels:*",
            CancellationToken.None);
        await responseCache.Received().RemoveByPatternAsync(
            "response:query:ogc:collection:*",
            CancellationToken.None);
        await responseCache.Received().RemoveByPatternAsync(
            "response:query:featureserver:service:*",
            CancellationToken.None);
        await responseCache.Received().RemoveByPatternAsync(
            "response:query:odata:layer:*",
            CancellationToken.None);
    }
}
