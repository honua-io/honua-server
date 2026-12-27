// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using FluentAssertions;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Collaboration;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Collaboration.FeatureLocks;

[Protocol(TestProtocols.Infrastructure)]
public sealed partial class FeatureLockEnforcingFeatureWriterTests
{
    private const int StorageLayerId = 4;
    private const string ServiceName = "parcels";

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task ApplyEditsAsync_UpdateOfALeasedFeature_RollsBackWithoutCallingTheProvider()
    {
        var (writer, locks, inner) = CreateWriter();
        await ClaimAsync(locks, objectId: 42);

        var result = await writer.ApplyEditsAsync(
            StorageLayerId,
            new FeatureEditBatch { Updates = [FeatureWithId(42)] });

        result.WasRolledBack.Should().BeTrue();
        result.UpdatedCount.Should().Be(0);
        result.UpdateResults.Should().ContainSingle()
            .Which.ErrorCode.Should().Be(FeatureLockEnforcingFeatureWriter.LockedErrorCode);
        result.UpdateResults[0].ErrorMessage.Should().Contain(
            "Alice Editor",
            "the refusal must name the blocking editor so a client can prompt for it");
        inner.ApplyEditsCalls.Should().Be(0, "a blocked batch must never reach the provider");
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    public async Task ApplyEditsAsync_DeleteOfALeasedFeature_RollsBackWithoutCallingTheProvider()
    {
        var (writer, locks, inner) = CreateWriter();
        await ClaimAsync(locks, objectId: 42);

        var result = await writer.ApplyEditsAsync(
            StorageLayerId,
            new FeatureEditBatch { Deletes = [42L] });

        result.WasRolledBack.Should().BeTrue();
        result.DeleteResults.Should().ContainSingle()
            .Which.ErrorCode.Should().Be(FeatureLockEnforcingFeatureWriter.LockedErrorCode);
        inner.ApplyEditsCalls.Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task ApplyEditsAsync_OrderedOperationsTouchingALeasedFeature_RollsBackTheWholeBatch()
    {
        // The ordered-Operations shape is what the OGC batch and the OData change-set build.
        // One leased target must stop the batch, not just its own row: these callers run with
        // rollback semantics, so a partially-applied batch would be worse than none.
        var (writer, locks, inner) = CreateWriter();
        await ClaimAsync(locks, objectId: 42);

        var result = await writer.ApplyEditsAsync(
            StorageLayerId,
            new FeatureEditBatch
            {
                Operations =
                [
                    FeatureEditOperation.Create(FeatureWithId(0)),
                    FeatureEditOperation.Update(FeatureWithId(42))
                ]
            });

        result.WasRolledBack.Should().BeTrue();
        result.CreateResults.Should().ContainSingle().Which.IsSuccess.Should().BeFalse();
        result.UpdateResults.Should().ContainSingle()
            .Which.ErrorCode.Should().Be(FeatureLockEnforcingFeatureWriter.LockedErrorCode);
        inner.ApplyEditsCalls.Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task ApplyEditsAsync_CreateWhileAnotherFeatureIsLeased_PassesThrough()
    {
        // A feature that does not exist yet cannot be leased, so inserts are never blocked.
        var (writer, locks, inner) = CreateWriter();
        await ClaimAsync(locks, objectId: 42);

        var result = await writer.ApplyEditsAsync(
            StorageLayerId,
            new FeatureEditBatch { Creates = [FeatureWithId(0)] });

        result.WasRolledBack.Should().BeFalse();
        inner.ApplyEditsCalls.Should().Be(1);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task ApplyEditsAsync_UnleasedFeature_PassesThrough()
    {
        var (writer, locks, inner) = CreateWriter();
        await ClaimAsync(locks, objectId: 42);

        var result = await writer.ApplyEditsAsync(
            StorageLayerId,
            new FeatureEditBatch { Updates = [FeatureWithId(43)] });

        result.WasRolledBack.Should().BeFalse();
        inner.ApplyEditsCalls.Should().Be(1);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task ApplyEditsAsync_WithNoLeaseAnywhere_PassesThroughWithoutTouchingTheGraph()
    {
        // The uncontended path: one emptiness probe, no metadata resolution, no per-feature
        // lookups. This is what keeps always-on enforcement free for deployments that never
        // hand out a lease — which is every deployment until an authorizer is supplied.
        var (writer, _, inner) = CreateWriter(out var metadata);

        var result = await writer.ApplyEditsAsync(
            StorageLayerId,
            new FeatureEditBatch { Updates = [FeatureWithId(42)] });

        result.WasRolledBack.Should().BeFalse();
        inner.ApplyEditsCalls.Should().Be(1);
        metadata.Reads.Should().Be(0, "an empty lease store must not cost a graph read");
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task ApplyEditsAsync_ByTheLeaseHolder_PassesThrough()
    {
        var (writer, locks, inner) = CreateWriter(holderId: "alice");
        await ClaimAsync(locks, objectId: 42);

        var result = await writer.ApplyEditsAsync(
            StorageLayerId,
            new FeatureEditBatch { Updates = [FeatureWithId(42)] });

        result.WasRolledBack.Should().BeFalse();
        inner.ApplyEditsCalls.Should().Be(1);
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    public async Task DeleteAsync_OfALeasedFeature_ThrowsAndLeavesTheProviderUntouched()
    {
        var (writer, locks, inner) = CreateWriter();
        await ClaimAsync(locks, objectId: 42);

        var act = () => writer.DeleteAsync(StorageLayerId, 42);

        await act.Should().ThrowAsync<FeatureLockedException>();
        inner.DeleteCalls.Should().Be(0);
    }

    // ---- Aliased publication: index vs storage handle -----------

    private const string AliasedServiceName = "permits";

    private const int AliasedCollidingStorageLayerId = 3;

    private const int AliasedPermitsLayerIndex = 9;

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task ApplyEditsAsync_AliasedPublications_ResolvesTheLeaseNamespaceFromTheStorageBinding()
    {
        // `parcels` publishes its layer at service-local index 3 but is bound to storage
        // layer 7; `permits` owns storage layer 3 at published layer index 9. A write to
        // storage layer 3 therefore belongs to `permits` layer 9, and the lease claimed
        // under that published key must block it.
        var (writer, locks, inner) = CreateAliasedWriter();
        await locks.ClaimAsync(
            FeatureRef.Canonical(AliasedServiceName, AliasedPermitsLayerIndex, 42),
            new LockHolder("alice", "Alice Editor"),
            TimeSpan.FromMinutes(5),
            FeatureLockAccessContext.AuthorizedWrite);

        var result = await writer.ApplyEditsAsync(
            AliasedCollidingStorageLayerId,
            new FeatureEditBatch { Updates = [FeatureWithId(42)] });

        result.WasRolledBack.Should().BeTrue();
        result.UpdateResults.Should().ContainSingle()
            .Which.ErrorCode.Should().Be(FeatureLockEnforcingFeatureWriter.LockedErrorCode);
        inner.ApplyEditsCalls.Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task ApplyEditsAsync_PublishedLayerIndexDiffersFromStorageLayerId_EnforcesLeaseAcrossWriteMethods()
    {
        var (writer, locks, inner) = CreateWriterForSnapshot(BuildSnapshotWithLayerIndex(layerIndex: 0));
        await locks.ClaimAsync(
            FeatureRef.Canonical(ServiceName, layerId: 0, objectId: 42),
            new LockHolder("alice", "Alice Editor"),
            TimeSpan.FromMinutes(5),
            FeatureLockAccessContext.AuthorizedWrite);

        var batchResult = await writer.ApplyEditsAsync(
            StorageLayerId,
            new FeatureEditBatch { Updates = [FeatureWithId(42)] });
        batchResult.WasRolledBack.Should().BeTrue();
        batchResult.UpdateResults.Should().ContainSingle()
            .Which.ErrorCode.Should().Be(FeatureLockEnforcingFeatureWriter.LockedErrorCode);

        var updateAct = () => writer.UpdateAsync(StorageLayerId, FeatureWithId(42));
        await updateAct.Should().ThrowAsync<FeatureLockedException>();

        var deleteAct = () => writer.DeleteAsync(StorageLayerId, 42);
        await deleteAct.Should().ThrowAsync<FeatureLockedException>();
        inner.ApplyEditsCalls.Should().Be(0);
        inner.DeleteCalls.Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task ApplyEditsAsync_SharedStorageLayerPublishedAtDistinctIndices_EnforcesLeaseOnMatchingPublication()
    {
        var snapshot = CreateSharedLayerPublicationSnapshot();

        var (betaWriter, betaLocks, betaInner) = CreateWriterForSnapshot(snapshot);
        await betaLocks.ClaimAsync(
            FeatureRef.Canonical("beta", layerId: 2, objectId: 77),
            new LockHolder("alice", "Alice Editor"),
            TimeSpan.FromMinutes(5),
            FeatureLockAccessContext.AuthorizedWrite);

        var betaResult = await betaWriter.ApplyEditsAsync(5, new FeatureEditBatch { Updates = [FeatureWithId(77)] });
        betaResult.WasRolledBack.Should().BeTrue();
        betaInner.ApplyEditsCalls.Should().Be(0);

        var (fallbackWriter, fallbackLocks, fallbackInner) = CreateWriterForSnapshot(snapshot);
        await fallbackLocks.ClaimAsync(
            FeatureRef.Canonical("svc-unnamed", layerId: 4, objectId: 88),
            new LockHolder("alice", "Alice Editor"),
            TimeSpan.FromMinutes(5),
            FeatureLockAccessContext.AuthorizedWrite);

        var fallbackResult = await fallbackWriter.ApplyEditsAsync(5, new FeatureEditBatch { Updates = [FeatureWithId(88)] });
        fallbackResult.WasRolledBack.Should().BeTrue();
        fallbackInner.ApplyEditsCalls.Should().Be(0);
    }

    private static MetadataV2GraphSnapshot CreateSharedLayerPublicationSnapshot()
    {
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-alpha", Name = "alpha" } },
                new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-beta", Name = "beta" } },
                new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-unnamed", Name = " " } },
            ],
            Resources = [AliasedResource("res-shared", "shared", "binding-shared")],
            StorageBindings = [AliasedBinding("binding-shared", "res-shared", storageLayerId: 5)],
            Publications =
            [
                AliasedPublication("pub-alpha", "svc-alpha", "res-shared", "binding-shared", layerIndex: 0),
                AliasedPublication("pub-beta", "svc-beta", "res-shared", "binding-shared", layerIndex: 2),
                AliasedPublication("pub-unnamed", "svc-unnamed", "res-shared", "binding-shared", layerIndex: 4),
            ],
        };
        return new MetadataV2GraphSnapshot(graph, "shared-etag", DateTimeOffset.UnixEpoch);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task ApplyEditsAsync_AliasedPublications_DoesNotAdoptTheCollidingServiceNamespace()
    {
        // The mirror case: a lease held in `parcels` — the service whose publication merely
        // carries index 3 — must not block a write to the unrelated storage layer 3.
        var (writer, locks, inner) = CreateAliasedWriter();
        await locks.ClaimAsync(
            FeatureRef.Canonical("parcels", AliasedCollidingStorageLayerId, 42),
            new LockHolder("alice", "Alice Editor"),
            TimeSpan.FromMinutes(5),
            FeatureLockAccessContext.AuthorizedWrite);

        var result = await writer.ApplyEditsAsync(
            AliasedCollidingStorageLayerId,
            new FeatureEditBatch { Updates = [FeatureWithId(42)] });

        result.WasRolledBack.Should().BeFalse();
        inner.ApplyEditsCalls.Should().Be(1);
    }

    private static (FeatureLockEnforcingFeatureWriter Writer, IFeatureLockService Locks, RecordingFeatureWriter Inner)
        CreateAliasedWriter()
        => CreateWriterForSnapshot(BuildAliasedSnapshot());

    private static (FeatureLockEnforcingFeatureWriter Writer, IFeatureLockService Locks, RecordingFeatureWriter Inner)
        CreateWriterForSnapshot(MetadataV2GraphSnapshot snapshot)
    {
        var inner = new RecordingFeatureWriter();
        var locks = new InMemoryFeatureLockService();
        var guard = new FeatureEditGuard(locks);
        var metadata = new CountingGraphProvider(snapshot);
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        return (new FeatureLockEnforcingFeatureWriter(inner, locks, guard, metadata, accessor), locks, inner);
    }

    private static MetadataV2GraphSnapshot BuildSnapshotWithLayerIndex(int layerIndex)
    {
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "svc-parcels", Name = ServiceName }
                }
            ],
            Resources = [AliasedResource("res-parcels", "parcels", "binding-parcels")],
            StorageBindings = [AliasedBinding("binding-parcels", "res-parcels", storageLayerId: StorageLayerId)],
            Publications = [AliasedPublication("pub-parcels", "svc-parcels", "res-parcels", "binding-parcels", layerIndex)]
        };

        return new MetadataV2GraphSnapshot(graph, "layer-index-etag", DateTimeOffset.UnixEpoch);
    }

    private static MetadataV2GraphSnapshot BuildAliasedSnapshot()
    {
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "svc-parcels", Name = ServiceName }
                },
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "svc-permits", Name = AliasedServiceName }
                }
            ],
            Resources =
            [
                AliasedResource("res-parcels", "parcels", "binding-parcels"),
                AliasedResource("res-permits", "permits", "binding-permits")
            ],
            StorageBindings =
            [
                AliasedBinding("binding-parcels", "res-parcels", storageLayerId: 7),
                AliasedBinding("binding-permits", "res-permits", storageLayerId: AliasedCollidingStorageLayerId)
            ],
            Publications =
            [
                AliasedPublication("pub-parcels", "svc-parcels", "res-parcels", "binding-parcels", layerIndex: AliasedCollidingStorageLayerId),
                AliasedPublication("pub-permits", "svc-permits", "res-permits", "binding-permits", layerIndex: 9)
            ]
        };

        return new MetadataV2GraphSnapshot(graph, "aliased-etag", DateTimeOffset.UnixEpoch);
    }

    private static MetadataV2Object AliasedResource(string id, string name, string bindingId)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = id, Name = name },
            Type = MetadataV2ObjectType.FeatureDataset,
            StorageBindingIds = [bindingId],
            PrimaryStorageBindingId = bindingId
        };

    private static MetadataV2StorageBinding AliasedBinding(string id, string resourceId, int storageLayerId)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
            ResourceId = resourceId,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = $"public.{resourceId}",
            StorageLayerId = storageLayerId
        };

    private static MetadataV2Layer AliasedPublication(
        string id,
        string serviceId,
        string resourceId,
        string storageBindingId,
        int layerIndex)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
            ServiceId = serviceId,
            ResourceId = resourceId,
            StorageBindingId = storageBindingId,
            Identifier = new MetadataV2LayerIdentifier
            {
                Value = layerIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                IsNumeric = true
            }
        };

    private static Feature FeatureWithId(long id)
        => new()
        {
            Id = id,
            Geometry = null,
            Attributes = ImmutableDictionary<string, object?>.Empty
        };

    private static ValueTask<FeatureLockClaimResponse> ClaimAsync(IFeatureLockService locks, long objectId)
        => locks.ClaimAsync(
            FeatureRef.Canonical(ServiceName, StorageLayerId, objectId),
            new LockHolder("alice", "Alice Editor"),
            TimeSpan.FromMinutes(5),
            FeatureLockAccessContext.AuthorizedWrite);

    private static (FeatureLockEnforcingFeatureWriter Writer, IFeatureLockService Locks, RecordingFeatureWriter Inner)
        CreateWriter(string? holderId = null)
        => CreateWriter(out _, holderId);

    private static (FeatureLockEnforcingFeatureWriter Writer, IFeatureLockService Locks, RecordingFeatureWriter Inner)
        CreateWriter(out CountingGraphProvider metadata, string? holderId = null)
    {
        var inner = new RecordingFeatureWriter();
        var locks = new InMemoryFeatureLockService();
        var guard = new FeatureEditGuard(locks);
        metadata = new CountingGraphProvider(BuildSnapshot());

        var httpContext = new DefaultHttpContext();
        if (holderId is not null)
        {
            httpContext.Request.Headers[FeatureEditLockEnforcement.HolderHeaderName] = holderId;
        }

        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        return (new FeatureLockEnforcingFeatureWriter(inner, locks, guard, metadata, accessor), locks, inner);
    }

    private static MetadataV2GraphSnapshot BuildSnapshot()
    {
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "svc-parcels", Name = ServiceName }
                }
            ],
            Publications =
            [
                new MetadataV2Layer
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "pub-parcels", Name = "0" },
                    ServiceId = "svc-parcels",
                    ResourceId = "res-parcels",
                    Identifier = new MetadataV2LayerIdentifier
                    {
                        Value = StorageLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        IsNumeric = true
                    }
                }
            ]
        };

        return new MetadataV2GraphSnapshot(graph, "etag", DateTimeOffset.UnixEpoch);
    }

    private sealed class CountingGraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public int Reads { get; private set; }

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
        {
            Reads++;
            return ValueTask.FromResult(snapshot);
        }

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(snapshot);
    }

    private sealed class RecordingFeatureWriter : IFeatureWriter
    {
        public ReceiptRecordingTransaction Transaction { get; } = new();

        public int ApplyEditsCalls { get; private set; }

        public int DeleteCalls { get; private set; }

        public Task<IFeatureWriterTransaction> BeginTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IFeatureWriterTransaction>(Transaction);

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => Task.FromResult(feature);

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => Task.FromResult(feature);

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
        {
            DeleteCalls++;
            return Task.FromResult(true);
        }

        public Task<FeatureEditResult> ApplyEditsAsync(
            int layerId,
            FeatureEditBatch editBatch,
            CancellationToken cancellationToken = default)
        {
            ApplyEditsCalls++;
            return Task.FromResult(FeatureEditResult.Success(
                editBatch.Creates.IsDefaultOrEmpty ? 0 : editBatch.Creates.Length,
                editBatch.Updates.IsDefaultOrEmpty ? 0 : editBatch.Updates.Length,
                editBatch.Deletes.IsDefaultOrEmpty ? 0 : editBatch.Deletes.Length,
                createdIds: ImmutableArray<long>.Empty));
        }
    }
}
