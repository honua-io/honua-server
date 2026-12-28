// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;
using Honua.Core.Features.Temporal.Services;
using NSubstitute;

namespace Honua.Core.Tests.Features.Temporal;

public sealed partial class TemporalHistorySecurityTests
{
    private static TestHarness CreateMaskedDiffHarness()
    {
        var schemaFields = new[]
        {
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "ssn", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "internal_note", Type = MetadataV2FieldType.String, Hidden = true },
            new MetadataV2Field { Name = "salary", SourceColumn = "emp_salary", Type = MetadataV2FieldType.Double },
            new MetadataV2Field { Name = "tax_code", SourceColumn = "tax_col", Type = MetadataV2FieldType.String },
        };
        var fieldMaskSource = Substitute.For<IFieldMaskSource>();
        fieldMaskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("ssn", "salary", "tax_col"));

        var harness = CreateHarness(new HarnessOptions { SchemaFields = schemaFields, FieldMaskSource = fieldMaskSource });
        harness.ChangeTracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(20L);
        harness.HistoryStore.CountChangedFeaturesAsync(StorageLayerId, 2, 20, Arg.Any<CancellationToken>()).Returns(2);
        harness.HistoryStore.GetChangesInWindowAsync(StorageLayerId, 2, 20, 0, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(
            [
                new TemporalChangeRecord(5, 100, TemporalChangeKind.Insert, DateTimeOffset.UnixEpoch, null),
                new TemporalChangeRecord(6, 200, TemporalChangeKind.Update, DateTimeOffset.UnixEpoch, null),
            ]);
        harness.HistoryStore.GetUpdateImagesAsync(Arg.Any<TemporalUpdateImageQuery>(), Arg.Any<CancellationToken>())
            .Returns(
            [
                BuildImages(
                    200,
                    """{"name":"old","ssn":"111-11","internal_note":"a","emp_salary":100,"tax_code":"T1"}""",
                    """{"name":"new","ssn":"222-22","internal_note":"b","emp_salary":200,"tax_code":"T2"}"""),
            ]);
        harness.FeatureReader.QueryAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(BuildFeatureResult(100, ImmutableDictionary<string, object?>.Empty
                .Add("name", "alice")
                .Add("ssn", "999-99")
                .Add("internal_note", "secret")
                .Add("emp_salary", 500)
                .Add("tax_code", "T9")));
        return harness;
    }

    private static TestHarness CreateMaskedAsOfHarness()
    {
        var schemaFields = new[]
        {
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "ssn", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "hidden_col", Type = MetadataV2FieldType.String, Hidden = true },
        };
        var fieldMaskSource = Substitute.For<IFieldMaskSource>();
        fieldMaskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("ssn"));

        var harness = CreateHarness(new HarnessOptions { SchemaFields = schemaFields, FieldMaskSource = fieldMaskSource });
        harness.ChangeTracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(10L);
        harness.ChangeTracker.GetChangesInWindowAsync(Arg.Any<FeatureChangeWindow>(), Arg.Any<CancellationToken>())
            .Returns(
            [
                new FeatureChange
                {
                    ChangeId = 1,
                    Generation = 5,
                    LayerId = StorageLayerId,
                    ObjectId = 100,
                    Operation = FeatureChangeOperation.Insert,
                    ChangedAt = DateTimeOffset.UnixEpoch,
                },
            ]);
        harness.FeatureReader.QueryAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(BuildFeatureResult(100, ImmutableDictionary<string, object?>.Empty
                .Add("name", "visible")
                .Add("ssn", "123-45")
                .Add("hidden_col", "secret")));
        return harness;
    }

    private static QueryResult<Feature> BuildFeatureResult(long objectId, ImmutableDictionary<string, object?> attributes)
        => new() { Items = [Feature.Create(objectId, null, attributes)] };

    private static async Task AssertAllOperationsRefusedWithMessageAsync(TestHarness harness, string expectedMessage)
    {
        await FluentActions.Awaiting(() => harness.Service.ReadAsOfAsync(ServiceId, LayerId, new TemporalAsOfRequest(Generation: 1)))
            .Should().ThrowAsync<TemporalNotSupportedException>().WithMessage(expectedMessage);
        await FluentActions.Awaiting(() => harness.Service.DiffAsync(
                ServiceId, LayerId, new TemporalDiffRequest(TemporalCheckpoint.ForGeneration(1), null, null, null)))
            .Should().ThrowAsync<TemporalNotSupportedException>().WithMessage(expectedMessage);
        await FluentActions.Awaiting(() => harness.Service.GetTimelineAsync(
                ServiceId, LayerId, new TemporalTimelineRequest(100, null, null)))
            .Should().ThrowAsync<TemporalNotSupportedException>().WithMessage(expectedMessage);
        await FluentActions.Awaiting(() => harness.Service.PlanRollbackAsync(
                ServiceId, LayerId, new TemporalRollbackPlanRequest(TemporalCheckpoint.ForGeneration(5))))
            .Should().ThrowAsync<TemporalNotSupportedException>().WithMessage(expectedMessage);
        await FluentActions.Awaiting(() => harness.Service.ExecuteRollbackAsync(
                ServiceId, LayerId, new TemporalRollbackExecuteRequest(TemporalCheckpoint.ForGeneration(5), Approved: true, Reason: "test")))
            .Should().ThrowAsync<TemporalNotSupportedException>().WithMessage(expectedMessage);
    }

    private static async Task AssertNoStoreReadsOccurredAsync(TestHarness harness)
    {
        await harness.ChangeTracker.DidNotReceiveWithAnyArgs().GetChangesInWindowAsync(default!, default);
        await harness.HistoryStore.DidNotReceiveWithAnyArgs().GetChangesInWindowAsync(default, default, default, default, default, default);
        await harness.HistoryStore.DidNotReceiveWithAnyArgs().GetFeatureRevisionsAsync(default!, default);
        await harness.HistoryStore.DidNotReceiveWithAnyArgs().MeasureRollbackAsync(default!, default);
        await harness.RollbackRunner.DidNotReceiveWithAnyArgs().SubmitRollbackAsync(default!, default);
    }

    private static async Task AssertRollbackRefusedWhileHistoryAdvertisedAsync(TestHarness harness, string expectedMessage)
    {
        var capability = await harness.Service.GetCapabilityAsync(ServiceId, LayerId);
        capability.SupportsHistory.Should().BeTrue();
        capability.DeferredCapabilities.SupportsDiff.Should().BeTrue();
        capability.DeferredCapabilities.SupportsRollback.Should().BeFalse();

        await FluentActions.Awaiting(() => harness.Service.PlanRollbackAsync(
                ServiceId, LayerId, new TemporalRollbackPlanRequest(TemporalCheckpoint.ForGeneration(5))))
            .Should().ThrowAsync<TemporalNotSupportedException>().WithMessage(expectedMessage);
        await FluentActions.Awaiting(() => harness.Service.ExecuteRollbackAsync(
                ServiceId, LayerId, new TemporalRollbackExecuteRequest(TemporalCheckpoint.ForGeneration(5), Approved: true, Reason: "test")))
            .Should().ThrowAsync<TemporalNotSupportedException>().WithMessage(expectedMessage);
        await harness.RollbackRunner.DidNotReceiveWithAnyArgs().SubmitRollbackAsync(default!, default);
    }

    private static void AssertAllMasked(
        Dictionary<string, TemporalFieldChange> fields,
        params string[] names)
    {
        foreach (var name in names)
        {
            fields[name].Masked.Should().BeTrue();
            fields[name].OldValue.Should().BeNull();
            fields[name].NewValue.Should().BeNull();
        }
    }

    private static TestHarness CreateHarness(HarnessOptions options)
    {
        var graph = options.GraphOverride ?? BuildTemporalGraph(options.SchemaFields);
        var snapshot = new MetadataV2GraphSnapshot(graph, "test", DateTimeOffset.UtcNow);
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);

        var changeTracker = Substitute.For<IChangeTracker>();
        var featureReader = Substitute.For<IFeatureReader>();
        var historyStore = Substitute.For<ITemporalHistoryStore>();
        var rollbackRunner = Substitute.For<ITemporalRollbackRunner>();
        var readSecurity = new LayerReadSecurityResolver(graphProvider, null, options.RlsFilterSource, options.FieldMaskSource);

        var service = new TemporalHistoryService(new TemporalHistoryDependencies
        {
            GraphProvider = graphProvider,
            ChangeTracker = changeTracker,
            FeatureReader = featureReader,
            HistoryStore = historyStore,
            CheckpointResolver = new TemporalCheckpointResolver(historyStore),
            MaskingPolicy = new LayerReadSecurityTemporalMaskingPolicy(readSecurity),
            RollbackRunner = rollbackRunner,
            ReadSecurity = readSecurity,
            RlsPolicyStore = options.RlsPolicyStore,
            FieldMaskPolicyStore = options.FieldMaskPolicyStore,
        });

        return new TestHarness
        {
            Service = service,
            ChangeTracker = changeTracker,
            FeatureReader = featureReader,
            HistoryStore = historyStore,
            RollbackRunner = rollbackRunner,
        };
    }

    private static MetadataV2Graph BuildTemporalGraph(IReadOnlyList<MetadataV2Field>? schemaFields)
        => new()
        {
            Services = [new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = ServiceId, Name = ServiceName } }],
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "res-10", Name = "temporal-layer" },
                    Type = MetadataV2ObjectType.FeatureDataset,
                    SchemaFields = schemaFields is null ? ImmutableArray<MetadataV2Field>.Empty : [.. schemaFields],
                }
            ],
            StorageBindings = [BuildTemporalBinding()],
            Publications = [BuildTemporalPublication()],
        };

    private static MetadataV2StorageBinding BuildTemporalBinding()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-10", Name = "bind-10" },
            ResourceId = "res-10",
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = "temporal_features",
            StorageLayerId = StorageLayerId,
            Options = ImmutableDictionary<string, JsonElement>.Empty
                .Add("temporalColumn", JsonSerializer.SerializeToElement("valid_from"))
                .Add("sourceBacked", JsonSerializer.SerializeToElement("false")),
        };

    private static MetadataV2Layer BuildTemporalPublication()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-10", Name = "temporal-layer" },
            ServiceId = ServiceId,
            ResourceId = "res-10",
            StorageBindingId = "bind-10",
            LayerIndex = LayerId,
            ServiceLocalId = LayerId.ToString(CultureInfo.InvariantCulture),
            PublicationType = MetadataV2LayerType.OgcCollection,
            IsPrimary = true,
        };

    private static MetadataV2Graph BuildGraphWithStacInheritedFilter()
    {
        var baseGraph = BuildTemporalGraph(null);
        var filteredFeatureLayer = baseGraph.Publications[0] with
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-feature-10", Name = "temporal-feature-layer" },
            PermanentFilter = new MetadataV2PermanentFilter { Expression = "status = 'public'" },
        };
        var stacPublication = BuildTemporalPublication() with
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-stac-10", Name = "temporal-stac-layer" },
            PublicationType = MetadataV2LayerType.StacCollection,
            IsPrimary = false,
        };

        return baseGraph with { Publications = [stacPublication, filteredFeatureLayer] };
    }

    private static TemporalRollbackSubmission CreateRollbackSubmission()
        => new()
        {
            ServiceId = ServiceId,
            LayerId = LayerId,
            StorageLayerId = StorageLayerId,
            Publication = new MetadataV2Layer
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "pub-10", Name = "temporal-layer" },
                ServiceId = ServiceId,
                ResourceId = "res-10",
                LayerIndex = LayerId,
            },
            Resource = new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "res-10", Name = "temporal-layer" } },
            Target = new ResolvedTemporalCheckpoint(TemporalCheckpoint.ForGeneration(5L), 5L),
        };

    private static TemporalUpdateImages BuildImages(long objectId, string before, string after)
    {
        using var beforeDoc = JsonDocument.Parse(before);
        using var afterDoc = JsonDocument.Parse(after);
        return new TemporalUpdateImages
        {
            ObjectId = objectId,
            AttributesBefore = beforeDoc.RootElement.Clone(),
            AttributesAfter = afterDoc.RootElement.Clone(),
            GeometryChanged = false,
        };
    }

    private sealed record HarnessOptions
    {
        public IReadOnlyList<MetadataV2Field>? SchemaFields { get; init; }

        public IRowLevelSecurityFilterSource? RlsFilterSource { get; init; }

        public IFieldMaskSource? FieldMaskSource { get; init; }

        public IRlsPolicyStore? RlsPolicyStore { get; init; }

        public IFieldMaskPolicyStore? FieldMaskPolicyStore { get; init; }

        public MetadataV2Graph? GraphOverride { get; init; }
    }

    private sealed class TestHarness
    {
        public required TemporalHistoryService Service { get; init; }

        public required IChangeTracker ChangeTracker { get; init; }

        public required IFeatureReader FeatureReader { get; init; }

        public required ITemporalHistoryStore HistoryStore { get; init; }

        public required ITemporalRollbackRunner RollbackRunner { get; init; }
    }
}
