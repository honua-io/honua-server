// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Alerts;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Tests.Infrastructure.Telemetry;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Alerts;

public sealed partial class AlertPipelineTests
{
    [UnitTest]
    public async Task ProcessChangesAsync_ExternalConnectionAndRasterSharingStorageLayerId_OnlyEvaluatesServerManagedFeatureDataset()
    {
        var graph = BuildSharedStorageLayerGraph();
        var changeReader = Substitute.For<IAlertChangeReader>();
        var ruleRepository = Substitute.For<IAlertRuleRepository>();
        var stateStore = Substitute.For<IAlertStateStore>();
        var outbox = Substitute.For<IAlertOutboxWriter>();
        changeReader.GetChangesAfterAsync(0, 10, Arg.Any<CancellationToken>())
            .Returns([new AlertChange { Generation = 1, LayerId = 7, ObjectId = 100, Operation = AlertChangeOperation.Insert, ChangedAt = DateTimeOffset.UtcNow }]);
        ruleRepository.GetActiveRulesAsync(Arg.Any<IReadOnlyCollection<AlertRuleLookupKey>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<AlertRuleLookupKey, IReadOnlyList<AlertRuleDefinition>>());
        ruleRepository.GetZonesAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, AlertZoneDefinition>());
        stateStore.GetManyAsync(Arg.Any<IReadOnlyCollection<AlertStateLookupKey>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<AlertStateLookupKey, AlertStateSnapshot>());

        var sut = new AlertPipeline(
            changeReader,
            ruleRepository,
            stateStore,
            Substitute.For<IFeatureReader>(),
            new TestMetadataV2GraphProvider(graph),
            Substitute.For<IAlertEvaluator>(),
            Substitute.For<IAlertEditionPolicy>(),
            new AlertDispatchWriter(outbox, TestTelemetry.CreateAlertPipelineMetrics(), NullLogger<AlertDispatchWriter>.Instance),
            NullLogger<AlertPipeline>.Instance);

        await sut.ProcessChangesAsync(0, 10, DateTimeOffset.UtcNow, CancellationToken.None);

        await ruleRepository.Received(1).GetActiveRulesAsync(
            Arg.Is<IReadOnlyCollection<AlertRuleLookupKey>>(keys =>
                keys.Count == 1 && keys.Single() == new AlertRuleLookupKey("svc-managed", 7)),
            Arg.Any<CancellationToken>());
    }

    private static MetadataV2Graph BuildSharedStorageLayerGraph() => new()
    {
        Services =
            [
                new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-ext", Name = "svc-external" } },
                new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-img", Name = "svc-raster" } },
                new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-mgd", Name = "svc-managed" } }
            ],
        Resources =
            [
                CreateDatasetResource(("res-ext", "ext"), MetadataV2ObjectType.FeatureDataset, "bind-ext"),
                CreateDatasetResource(("res-img", "img"), MetadataV2ObjectType.RasterDataset, "bind-img"),
                CreateDatasetResource(("res-mgd", "mgd"), MetadataV2ObjectType.FeatureDataset, "bind-mgd")
            ],
        StorageBindings =
            [
                CreateStorageBinding(("bind-ext", "res-ext"), ("conn-other", "public.ext")),
                CreateStorageBinding(("bind-img", "res-img"), (null, "public.img")),
                CreateStorageBinding(("bind-mgd", "res-mgd"), (null, "honua.features"))
            ],
        Publications =
            [
                CreatePublication("pub-ext", ("svc-ext", "res-ext"), "bind-ext"),
                CreatePublication("pub-img", ("svc-img", "res-img"), "bind-img"),
                CreatePublication("pub-mgd", ("svc-mgd", "res-mgd"), "bind-mgd")
            ]
    };

    private static MetadataV2Object CreateDatasetResource(
        (string Id, string Name) identity,
        MetadataV2ObjectType type,
        string bindingId) => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = identity.Id, Name = identity.Name },
            Type = type,
            PrimaryStorageBindingId = bindingId,
            StorageBindingIds = [bindingId]
        };

    private static MetadataV2StorageBinding CreateStorageBinding(
        (string Id, string ResourceId) identity,
        (string? ConnectionId, string Locator) target) => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = identity.Id, Name = identity.Id },
            ResourceId = identity.ResourceId,
            ConnectionId = target.ConnectionId,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = target.Locator,
            StorageLayerId = 7
        };

    private static MetadataV2Layer CreatePublication(
        string id,
        (string ServiceId, string ResourceId) target,
        string bindingId) => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
            ServiceId = target.ServiceId,
            ResourceId = target.ResourceId,
            StorageBindingId = bindingId,
            LayerIndex = 0
        };
}
