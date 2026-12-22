// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed class AdminLayerLegacyFieldConfigurationTests
{
    private static readonly MetadataV2Status Active = new() { Lifecycle = MetadataV2LifecycleStatus.Active };

    [UnitTest]
    public async Task ApplyFields_LegacySnapshotWithoutIdentifier_WritesGraphThenStore()
    {
        var store = new RecordingGraphStore(LegacySnapshot(layerIndex: 4));
        var fields = new RecordingFieldStore(store)
        {
            Existing =
            [
                new LayerFieldConfiguration("name", Alias: null, Domain: null, Hidden: false),
                new LayerFieldConfiguration("notes", Alias: "Notes", Domain: null, Hidden: false),
            ],
        };
        var updates = new LayerFieldConfigurationUpdate[]
        {
            new("name", "Display name", Domain: null, Hidden: true),
        };

        var applied = await AdminLayerFieldConfigurationEndpoints.ApplyUpdatedFieldConfigurationsAsync(
            new FieldConfigurationStores(store, fields),
            new FieldConfigurationSave(4, updates),
            CancellationToken.None);

        applied.IsAmbiguous.Should().BeFalse();
        store.SaveCount.Should().Be(1);
        fields.UpdateCount.Should().Be(1);
        fields.UpdateStartedAfterGraphSave.Should().BeTrue();
        var saved = store.LastSaved!.Resources.Single().SchemaFields.Single(field => field.Name == "name");
        saved.Alias.Should().Be("Display name");
        saved.Hidden.Should().BeTrue();
        store.LastSaved.Resources.Single().SchemaFields.Single(field => field.Name == "notes").Alias.Should().Be("Notes");
        applied.Configurations.Should().ContainSingle(field => field.Name == "name" && field.Alias == "Display name" && field.Hidden);
        store.LastSaved.Publications.Single().Identifier.Should().BeNull();
        JsonSerializer.Serialize(store.LastSaved.Publications.Single(), MetadataV2JsonContext.Default.MetadataV2Layer)
            .Should().Contain("\"identifier\":null").And.Contain("\"layerIndex\":4");
    }

    [UnitTest]
    public async Task ApplyFields_GraphWriteFails_DoesNotCommitTheFieldStore()
    {
        var store = new RecordingGraphStore(LegacySnapshot(layerIndex: 4))
        {
            SaveError = new InvalidOperationException("graph failed"),
        };
        var fields = new RecordingFieldStore(store)
        {
            Existing = [new LayerFieldConfiguration("name", null, null, false)],
        };

        var apply = () => AdminLayerFieldConfigurationEndpoints.ApplyUpdatedFieldConfigurationsAsync(
            new FieldConfigurationStores(store, fields),
            new FieldConfigurationSave(4, [new LayerFieldConfigurationUpdate("name", "Display name", null, true)]),
            CancellationToken.None);

        await apply.Should().ThrowAsync<InvalidOperationException>().WithMessage("graph failed");
        fields.UpdateCount.Should().Be(0);
    }

    [UnitTest]
    public async Task ApplyFields_GraphConflictWithConcurrentFieldSave_KeepsBothFieldChanges()
    {
        var store = new RecordingGraphStore(LegacySnapshot(layerIndex: 4));
        store.BeforeFirstSave = () => store.CommitConcurrently(graph => graph with
        {
            Resources =
            [
                graph.Resources.Single() with
                {
                    SchemaFields = graph.Resources.Single().SchemaFields
                        .Select(field => field.Name == "notes" ? field with { Alias = "Field notes" } : field)
                        .ToArray(),
                },
            ],
        });
        var fields = new RecordingFieldStore(store)
        {
            Existing =
            [
                new LayerFieldConfiguration("name", Alias: null, Domain: null, Hidden: false),
                new LayerFieldConfiguration("notes", Alias: "Notes", Domain: null, Hidden: false),
            ],
        };

        await AdminLayerFieldConfigurationEndpoints.ApplyUpdatedFieldConfigurationsAsync(
            new FieldConfigurationStores(store, fields),
            new FieldConfigurationSave(4, [new LayerFieldConfigurationUpdate("name", "Display name", null, null)]),
            CancellationToken.None);

        var saved = store.LastSaved!.Resources.Single().SchemaFields;
        saved.Single(field => field.Name == "name").Alias.Should().Be("Display name");
        saved.Single(field => field.Name == "notes").Alias.Should().Be("Field notes");
    }

    [UnitTest]
    public async Task ApplyFields_AnotherSaveHoldsTheLayer_WritesNothingAndReportsAConflict()
    {
        var store = new RecordingGraphStore(LegacySnapshot(layerIndex: 4));
        var fields = new RecordingFieldStore(store)
        {
            SaveLocked = true,
            Existing = [new LayerFieldConfiguration("name", "Parcel name", null, false)],
        };

        var applied = await AdminLayerFieldConfigurationEndpoints.ApplyUpdatedFieldConfigurationsAsync(
            new FieldConfigurationStores(store, fields),
            new FieldConfigurationSave(4, [new LayerFieldConfigurationUpdate("notes", "Field notes", null, null)]),
            CancellationToken.None);

        applied.ConflictDetail.Should().NotBeNull();
        fields.GetCount.Should().Be(0, "the carried settings are read only under the layer's save lock");
        store.SaveCount.Should().Be(0);
        fields.UpdateCount.Should().Be(0);
    }

    [UnitTest]
    public async Task ApplyFields_V1ProjectedGraph_CarriesStoredSettingsOfUnconfiguredFields()
    {
        var store = new RecordingGraphStore(LegacySnapshot(layerIndex: 4));
        var fields = new RecordingFieldStore(store)
        {
            Existing =
            [
                new LayerFieldConfiguration("name", Alias: "Parcel name", Domain: null, Hidden: true),
                new LayerFieldConfiguration("notes", Alias: "Notes", Domain: null, Hidden: false),
            ],
        };

        await AdminLayerFieldConfigurationEndpoints.ApplyUpdatedFieldConfigurationsAsync(
            new FieldConfigurationStores(store, fields),
            new FieldConfigurationSave(4, [new LayerFieldConfigurationUpdate("notes", "Field notes", null, null)]),
            CancellationToken.None);

        var saved = store.LastSaved!.Resources.Single().SchemaFields;
        saved.Single(field => field.Name == "notes").Alias.Should().Be("Field notes");
        var name = saved.Single(field => field.Name == "name");
        name.Alias.Should().Be("Parcel name");
        name.Hidden.Should().BeTrue();
    }

    [UnitTest]
    public async Task ApplyFields_LastGraphSettingCleared_DoesNotReviveStoredSettingsTheGraphNeverServed()
    {
        var store = new RecordingGraphStore(LegacySnapshot(layerIndex: 4));
        var unserved = new MetadataV2FieldDomain { Name = "old", Type = "codedValue" };
        var fields = new RecordingFieldStore(store)
        {
            Existing = [new LayerFieldConfiguration("notes", Alias: "Old notes", Domain: unserved, Hidden: true)],
        };

        var applied = await AdminLayerFieldConfigurationEndpoints.ApplyUpdatedFieldConfigurationsAsync(
            new FieldConfigurationStores(store, fields),
            new FieldConfigurationSave(4, [new LayerFieldConfigurationUpdate("notes", null, null, null) { KeepsDomain = true }]),
            CancellationToken.None);

        applied.Configurations.Single().Should().Be(new LayerFieldConfiguration("notes", null, null, false));
    }

    [UnitTest]
    public async Task ApplyFields_AmbiguousLayerIndex_DoesNotTouchTheFieldStore()
    {
        var store = new RecordingGraphStore(new MetadataV2GraphSnapshot(
            new MetadataV2Graph
            {
                Resources =
                [
                    Feature("res-a"),
                    Feature("res-b"),
                ],
                Services =
                [
                    Service("svc-a", "parcels"),
                    Service("svc-b", "roads"),
                ],
                StorageBindings = [Binding("res-a", 0), Binding("res-b", 0)],
                Publications =
                [
                    Publication("res-a", "svc-a", 0, legacyIdentifier: true),
                    Publication("res-b", "svc-b", 0, legacyIdentifier: true),
                ],
            },
            "etag-1",
            DateTimeOffset.UnixEpoch));
        var fields = new RecordingFieldStore(store);

        var applied = await AdminLayerFieldConfigurationEndpoints.ApplyUpdatedFieldConfigurationsAsync(
            new FieldConfigurationStores(store, fields),
            new FieldConfigurationSave(0, [new LayerFieldConfigurationUpdate("name", "Display name", null, false)]),
            CancellationToken.None);

        applied.IsAmbiguous.Should().BeTrue();
        applied.ConflictDetail.Should().Contain("parcels").And.Contain("roads");
        fields.GetCount.Should().Be(0);
        fields.UpdateCount.Should().Be(0);
        store.SaveCount.Should().Be(0);
    }

    [UnitTest]
    public async Task WriteFilter_LegacySnapshotWithoutIdentifier_UpdatesOnlyThatResource()
    {
        var store = new RecordingGraphStore(LegacySnapshot(layerIndex: 4));

        var written = await AdminLayerConfigurationTargets.WriteAsync(
            store,
            4,
            resource => resource with
            {
                PermanentFilter = new MetadataV2PermanentFilter
                {
                    Expression = "category = 'test'",
                    Language = "arcgis-sql",
                },
            },
            CancellationToken.None);

        written.IsAmbiguous.Should().BeFalse();
        store.SaveCount.Should().Be(1);
        store.LastSaved!.Resources.Single().PermanentFilter!.Expression.Should().Be("category = 'test'");
        store.LastSaved.Publications.Single().Identifier.Should().BeNull();
        JsonSerializer.Serialize(store.LastSaved.Publications.Single(), MetadataV2JsonContext.Default.MetadataV2Layer)
            .Should().Contain("\"identifier\":null").And.Contain("\"layerIndex\":4");
    }

    private static MetadataV2GraphSnapshot LegacySnapshot(int layerIndex)
    {
        return new MetadataV2GraphSnapshot(
            new MetadataV2Graph
            {
                Resources = [Feature("res-legacy")],
                Services = [Service("svc-legacy", "parcels")],
                StorageBindings = [Binding("res-legacy", layerIndex)],
                Publications = [Publication("res-legacy", "svc-legacy", layerIndex, legacyIdentifier: true)],
            },
            "etag-1",
            DateTimeOffset.UnixEpoch);
    }

    private static MetadataV2StorageBinding Binding(string resourceId, int storageLayerId) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "binding-" + resourceId, Name = resourceId },
        ResourceId = resourceId,
        StorageLayerId = storageLayerId,
        Status = Active,
    };

    private static MetadataV2Object Feature(string id) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
        Type = MetadataV2ObjectType.FeatureDataset,
        Status = Active,
        SchemaFields =
        [
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "notes", Type = MetadataV2FieldType.String, Alias = "Notes" },
        ],
    };

    private static MetadataV2Service Service(string id, string name) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = id, Name = name },
        Status = Active,
    };

    private static MetadataV2Layer Publication(string resourceId, string serviceId, int layerIndex, bool legacyIdentifier)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-" + resourceId, Name = resourceId },
            Status = Active,
            ServiceId = serviceId,
            ResourceId = resourceId,
            Identifier = legacyIdentifier
                ? null!
                : new MetadataV2LayerIdentifier
                {
                    Value = layerIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    IsNumeric = true,
                },
            LayerIndex = layerIndex,
        };

    private sealed class RecordingGraphStore(MetadataV2GraphSnapshot initial) : IMetadataV2GraphStore
    {
        private MetadataV2GraphSnapshot _current = initial;

        public int SaveCount { get; private set; }

        public MetadataV2Graph? LastSaved { get; private set; }

        public InvalidOperationException? SaveError { get; init; }

        public Action? BeforeFirstSave { get; set; }

        public void CommitConcurrently(Func<MetadataV2Graph, MetadataV2Graph> change)
            => _current = new MetadataV2GraphSnapshot(change(_current.Graph), "etag-concurrent", DateTimeOffset.UnixEpoch);

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_current);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(null);

        public Task<MetadataV2GraphSnapshot> SaveAsync(
            MetadataV2Graph graph,
            string? expectedEtag,
            CancellationToken cancellationToken = default)
        {
            if (SaveError is not null)
            {
                throw SaveError;
            }

            if (BeforeFirstSave is { } beforeFirstSave)
            {
                BeforeFirstSave = null;
                beforeFirstSave();
            }

            if (!string.Equals(expectedEtag, _current.Etag, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Metadata graph etag mismatch.");
            }

            SaveCount++;
            LastSaved = graph;
            _current = new MetadataV2GraphSnapshot(graph, "etag-2", DateTimeOffset.UnixEpoch);
            return Task.FromResult(_current);
        }

        public Task<MetadataV2GraphSnapshot> ActivateRevisionAsync(
            long revision,
            string? expectedCurrentEtag,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class RecordingFieldStore(RecordingGraphStore graph) : ILayerFieldConfigurationStore
    {
        public int GetCount { get; private set; }

        public int UpdateCount { get; private set; }

        public bool UpdateStartedAfterGraphSave { get; private set; }

        public IReadOnlyList<LayerFieldConfiguration> Existing { get; init; } = [];

        public Task<IReadOnlyList<LayerFieldConfiguration>> GetFieldConfigurationsAsync(
            int layerId,
            CancellationToken cancellationToken = default)
        {
            GetCount++;
            return Task.FromResult(Existing);
        }

        public Task<IReadOnlyList<LayerFieldConfiguration>> UpdateFieldConfigurationsAsync(
            int layerId,
            IReadOnlyList<LayerFieldConfigurationUpdate> updates,
            CancellationToken cancellationToken = default)
        {
            UpdateCount++;
            UpdateStartedAfterGraphSave = graph.SaveCount > 0;
            var updated = Existing.Select(field =>
            {
                var update = updates.FirstOrDefault(candidate =>
                    candidate.Name.Equals(field.Name, StringComparison.OrdinalIgnoreCase));
                return update is null
                    ? field
                    : field with
                    {
                        Alias = update.KeepsAlias ? field.Alias : update.Alias,
                        Domain = update.KeepsDomain ? field.Domain : update.Domain,
                        Hidden = update.Hidden ?? field.Hidden,
                    };
            }).ToArray();
            return Task.FromResult<IReadOnlyList<LayerFieldConfiguration>>(updated);
        }

        public bool SaveLocked { get; init; }

        public Task<IAsyncDisposable?> TryLockSaveAsync(int layerId, CancellationToken cancellationToken = default)
            => Task.FromResult<IAsyncDisposable?>(SaveLocked ? null : new NoLock());

        private sealed class NoLock : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
