// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;
using Honua.Core.Features.Temporal.Services;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Core.Tests.Features.Temporal;

public sealed class TemporalHistoryDiffCursorTests
{
    [UnitTest]
    public void CollectDistinctObjectIds_RetainsCreatedAndDeletedFeatureForPaginationCursor()
    {
        var now = DateTimeOffset.UtcNow;
        IReadOnlyList<TemporalChangeRecord> rows =
        [
            new(1, 10, TemporalChangeKind.Insert, now, null),
            new(2, 10, TemporalChangeKind.Delete, now, null),
            new(3, 20, TemporalChangeKind.Update, now, null),
            new(4, 30, TemporalChangeKind.Update, now, null),
        ];

        var collect = typeof(TemporalHistoryService)
            .GetMethod("CollectDistinctObjectIds", BindingFlags.NonPublic | BindingFlags.Static)!;
        var collapse = typeof(TemporalHistoryService)
            .GetMethod("CollapseByObjectId", BindingFlags.NonPublic | BindingFlags.Static)!;

        var rawIds = (List<long>)collect.Invoke(null, [rows])!;
        var collapsed = (System.Collections.ICollection)collapse.Invoke(null, [rows])!;

        rawIds.Should().Equal(10L, 20L, 30L);
        collapsed.Count.Should().Be(2);
    }

    [UnitTest]
    public async Task DiffAsync_AddedFeatureUpdatedAfterWindow_UsesCommittedWindowImageInsteadOfLiveRow()
    {
        var (service, historyStore, featureReader) = CreateDiffHarness();
        using var windowImage = JsonDocument.Parse("""{"status":"open"}""");
        historyStore.GetUpdateImagesAsync(Arg.Any<TemporalUpdateImageQuery>(), Arg.Any<CancellationToken>())
            .Returns(
            [
                new TemporalUpdateImages
                {
                    ObjectId = 7,
                    AttributesBefore = null,
                    AttributesAfter = windowImage.RootElement.Clone(),
                    GeometryChanged = null,
                }
            ]);
        featureReader.QueryAsync(10, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(new QueryResult<Feature>
            {
                Items = [Feature.Create(7, null, ImmutableDictionary<string, object?>.Empty.Add("status", "closed"))]
            });

        var result = await service.DiffAsync(
            "svc-temporal",
            10,
            new TemporalDiffRequest(TemporalCheckpoint.ForGeneration(0), TemporalCheckpoint.ForGeneration(10), null, null));

        var added = result.Changes.Should().ContainSingle(change => change.ObjectId == 7).Subject;
        added.PrimaryClass.Should().Be(TemporalDiffChangeClass.Added);
        var statusChange = added.FieldChanges.Should().ContainSingle(field => field.Field == "status").Subject;
        var statusValue = statusChange.NewValue is JsonElement element ? element.GetString() : statusChange.NewValue?.ToString();
        statusValue.Should().Be("open");
    }

    private static (TemporalHistoryService Service, ITemporalHistoryStore HistoryStore, IFeatureReader FeatureReader) CreateDiffHarness()
    {
        var graph = new MetadataV2Graph
        {
            Services = [new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-temporal", Name = "svc-temporal" } }],
            Resources = [new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "res-10", Name = "layer-10" }, Type = MetadataV2ObjectType.FeatureDataset }],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "bind-10", Name = "bind-10" },
                    ResourceId = "res-10",
                    StorageType = MetadataV2StorageType.RelationalTable,
                    Locator = "temporal_features",
                    StorageLayerId = 10,
                    Options = ImmutableDictionary<string, JsonElement>.Empty
                        .Add("temporalColumn", JsonSerializer.SerializeToElement("valid_from"))
                        .Add("sourceBacked", JsonSerializer.SerializeToElement("false")),
                }
            ],
            Publications =
            [
                new MetadataV2Layer
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "pub-10", Name = "layer-10" },
                    ServiceId = "svc-temporal",
                    ResourceId = "res-10",
                    StorageBindingId = "bind-10",
                    LayerIndex = 10,
                    ServiceLocalId = "10",
                }
            ],
        };
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(new MetadataV2GraphSnapshot(graph, "etag-1", DateTimeOffset.UtcNow));

        var changeTracker = Substitute.For<IChangeTracker>();
        changeTracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(20L);
        var featureReader = Substitute.For<IFeatureReader>();
        var historyStore = Substitute.For<ITemporalHistoryStore>();
        historyStore.CountChangedFeaturesAsync(10, 0, 10, Arg.Any<CancellationToken>()).Returns(1);
        historyStore.GetChangesInWindowAsync(10, 0, 10, 0, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new TemporalChangeRecord(5, 7, TemporalChangeKind.Insert, DateTimeOffset.UnixEpoch, null)]);

        var readSecurity = new LayerReadSecurityResolver(graphProvider, null, null, null);
        var service = new TemporalHistoryService(new TemporalHistoryDependencies
        {
            GraphProvider = graphProvider,
            ChangeTracker = changeTracker,
            FeatureReader = featureReader,
            HistoryStore = historyStore,
            CheckpointResolver = new TemporalCheckpointResolver(historyStore),
            MaskingPolicy = new LayerReadSecurityTemporalMaskingPolicy(readSecurity),
            RollbackRunner = Substitute.For<ITemporalRollbackRunner>(),
            ReadSecurity = readSecurity,
        });
        return (service, historyStore, featureReader);
    }
}
