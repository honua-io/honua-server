// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class PostgreSqlLayerPublishingServiceSqlTests
{
    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("honua")]
    [InlineData("pg_catalog")]
    [InlineData("information_schema")]
    [InlineData("unlisted")]
    public async Task ValidateTableForPublishAsync_NonOperationalSchema_IsRefusedWithoutIntrospection(string schema)
    {
        var discovery = new Mock<ITableDiscoveryService>(MockBehavior.Strict);
        var service = new PostgreSqlLayerPublishingService(discovery.Object,
            Mock.Of<IMetadataV2GraphStore>(), NullLogger<PostgreSqlLayerPublishingService>.Instance);
        var result = await service.ValidateTableForPublishAsync("not a connection string",
            new TablePublishValidationRequest { Schema = schema, Table = "source" });
        Assert.False(result.IsValid);
        Assert.Contains(result.Checks, check => check.Code == "source-table" && check.Message.Contains($"schema '{schema}'", StringComparison.Ordinal)
            && check.Message.Contains("cannot be published", StringComparison.Ordinal));
        discovery.VerifyNoOtherCalls();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpsertPublishedLayerMetadataV2Async_UsesEffectiveStorageConnectionForGraphIdentity(bool managed)
    {
        var connectionId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var request = new LayerPublishRequest
        {
            Schema = "public",
            Table = "source",
            LayerName = "Layer",
            ConnectionId = connectionId,
            StorageMode = managed ? LayerStorageMode.Managed : LayerStorageMode.Source
        };
        var graphStore = new Mock<IMetadataV2GraphStore>();
        graphStore.Setup(store => store.GetCurrentAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MetadataV2GraphSnapshot(new MetadataV2Graph(), "\"base\"", DateTimeOffset.UtcNow));
        MetadataV2Graph? saved = null;
        graphStore.Setup(store => store.SaveAsync(It.IsAny<MetadataV2Graph>(), "\"base\"", It.IsAny<CancellationToken>()))
            .Returns((MetadataV2Graph graph, string? _, CancellationToken _) =>
            {
                saved = graph;
                return Task.FromResult(new MetadataV2GraphSnapshot(graph, "\"saved\"", DateTimeOffset.UtcNow));
            });
        var service = new PostgreSqlLayerPublishingService(Mock.Of<ITableDiscoveryService>(), graphStore.Object,
            NullLogger<PostgreSqlLayerPublishingService>.Instance);
        var serviceType = typeof(PostgreSqlLayerPublishingService);
        var storageType = serviceType.GetNestedType("PublishedLayerStorage", BindingFlags.NonPublic)!;
        var storage = managed
            ? storageType.GetMethod("ForManagedStore")!.Invoke(null, ["honua", "honua", 4326])
            : storageType.GetMethod("ForSourceTable")!.Invoke(null, ["public", "source", "objectid", "geometry", 4326, null]);
        var fieldType = serviceType.GetNestedType("LayerFieldInsert", BindingFlags.NonPublic)!;
        var fields = Array.CreateInstance(fieldType, 2);
        fields.SetValue(Activator.CreateInstance(fieldType,
            ["objectid", MetadataV2FieldType.Integer, null, false, null, null, null]), 0);
        fields.SetValue(Activator.CreateInstance(fieldType,
            ["geometry", MetadataV2FieldType.Geometry, null, true, null, null, null]), 1);
        var method = serviceType.GetMethod("UpsertPublishedLayerMetadataV2Async", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await (Task)method.Invoke(service,
            ["default", request, 1, storage, "objectid", "geometry", "Point", 4326, null, fields, EmptyDataExtent(serviceType),
                new[] { "Query" }, new PostgreSqlLayerPublishingService.PublicationScope(null, null), false, null, CancellationToken.None])!;

        saved.Should().NotBeNull();
        var suffix = managed ? "1" : $"{connectionId:D}-1";
        var resource = saved!.Resources.Should().ContainSingle().Which;
        resource.Metadata.Id.Should().Be($"res-layer-{suffix}");
        resource.PrimaryStorageBindingId.Should().Be($"binding-layer-{suffix}");
        resource.StorageBindingIds.Should().Equal($"binding-layer-{suffix}");
        var binding = saved.StorageBindings.Should().ContainSingle().Which;
        binding.Metadata.Id.Should().Be($"binding-layer-{suffix}");
        binding.Metadata.Name.Should().Be(binding.Metadata.Id);
        binding.ResourceId.Should().Be(resource.Metadata.Id);
        binding.ConnectionId.Should().Be(managed ? null : connectionId.ToString("D"));
        saved.Publications.Select(publication => publication.Metadata.Id)
            .Should().BeEquivalentTo($"pub-svc-publish-default-layer-{suffix}", $"pub-stac-svc-publish-default-layer-{suffix}");
        saved.Publications.Should().AllSatisfy(publication =>
        {
            publication.ResourceId.Should().Be(resource.Metadata.Id);
            publication.StorageBindingId.Should().Be(binding.Metadata.Id);
            publication.Identifier.Value.Should().Be("0");
        });
        saved.Connections.Select(connection => connection.Metadata.Id)
            .Should().BeEquivalentTo(managed ? [] : new[] { connectionId.ToString("D") });
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QualifiedLayerMutation_ChangesOnlyTheOwningBindingAndItsPublications(bool managed)
    {
        var (graph, scope, targetResourceId) = CreateCollidingStorageGraph(managed);
        var updated = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            graph, [1], false, DateTimeOffset.UtcNow, scope);

        updated.StorageBindings.Single(binding => binding.ResourceId == targetResourceId).Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Retired);
        updated.Resources.Single(resource => resource.Metadata.Id == targetResourceId).Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Retired);
        updated.Publications.Where(publication => publication.ResourceId == targetResourceId)
            .Should().AllSatisfy(publication => publication.Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Retired));
        updated.StorageBindings.Where(binding => binding.ResourceId != targetResourceId)
            .Should().BeEquivalentTo(graph.StorageBindings.Where(binding => binding.ResourceId != targetResourceId));
        updated.Resources.Where(resource => resource.Metadata.Id != targetResourceId)
            .Should().BeEquivalentTo(graph.Resources.Where(resource => resource.Metadata.Id != targetResourceId));
        updated.Publications.Where(publication => publication.ResourceId != targetResourceId)
            .Should().BeEquivalentTo(graph.Publications.Where(publication => publication.ResourceId != targetResourceId));

        var reenabled = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            updated, [1], true, DateTimeOffset.UtcNow, scope);
        reenabled.Resources.Single(resource => resource.Metadata.Id == targetResourceId).Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Active);
        reenabled.Resources.Where(resource => resource.Metadata.Id != targetResourceId)
            .Should().BeEquivalentTo(graph.Resources.Where(resource => resource.Metadata.Id != targetResourceId));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QualifiedTenantAndLinkSelection_IgnoresForeignConnectionWithEqualLayerNumber(bool managed)
    {
        var (graph, scope, targetResourceId) = CreateCollidingStorageGraph(managed);
        var access = () => PostgreSqlLayerPublishingService.ValidateTenantAccess(graph, null, new HashSet<int> { 1 }, null, scope);
        access.Should().NotThrow();
        var foreignAccess = () => PostgreSqlLayerPublishingService.ValidateTenantAccess(graph, null, new HashSet<int> { 1 }, null,
            new PostgreSqlLayerPublishingService.LayerStorageScope(Guid.Parse("22222222-2222-2222-2222-222222222222")));
        foreignAccess.Should().Throw<LayerPublishingException>().Which.ErrorKind.Should().Be(LayerPublishingErrorKind.NotFound);
        var unqualifiedAccess = () => PostgreSqlLayerPublishingService.ValidateTenantAccess(graph, null, new HashSet<int> { 1 }, null);
        unqualifiedAccess.Should().Throw<LayerPublishingException>().Which.ErrorKind.Should().Be(LayerPublishingErrorKind.NotFound);

        var linked = PostgreSqlLayerPublishingService.BuildLinkedLayerMetadataV2Graph(
            graph, "linked", 1, "Layer", 4326, DateTimeOffset.UtcNow, false, scope);
        var publication = linked.Publications.Should().ContainSingle(item =>
            item.ServiceId == "svc-publish-linked").Which;
        publication.ResourceId.Should().Be(targetResourceId);
        publication.StorageBindingId.Should().Be(graph.Resources.Single(resource => resource.Metadata.Id == targetResourceId).PrimaryStorageBindingId);
        publication.Identifier.Value.Should().Be("0");
        publication.LayerIndex.Should().Be(0);
        linked.Resources.Where(resource => resource.Metadata.Id != targetResourceId)
            .Should().BeEquivalentTo(graph.Resources.Where(resource => resource.Metadata.Id != targetResourceId));
        linked.Publications.Where(item => item.ResourceId != targetResourceId)
            .Should().BeEquivalentTo(graph.Publications.Where(item => item.ResourceId != targetResourceId));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QualifiedTenantSelection_WithLegacyPublicationHandle_PreservesVisibilityChecks(bool managed)
    {
        var (graph, scope, _) = CreateCollidingStorageGraph(managed);
        graph = graph with
        {
            StorageBindings = graph.StorageBindings.Select(binding => binding with { StorageLayerId = null }).ToArray()
        };
        var access = () => PostgreSqlLayerPublishingService.ValidateTenantAccess(graph, null, new HashSet<int> { 1 }, null, scope);
        access.Should().NotThrow();
        var foreignAccess = () => PostgreSqlLayerPublishingService.ValidateTenantAccess(graph, null, new HashSet<int> { 1 }, null,
            new PostgreSqlLayerPublishingService.LayerStorageScope(Guid.Parse("22222222-2222-2222-2222-222222222222")));
        foreignAccess.Should().Throw<LayerPublishingException>().Which.ErrorKind.Should().Be(LayerPublishingErrorKind.NotFound);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QualifiedExtentRefresh_UsesStorageHandleAndPersistsOnlyOwningResource(bool managed)
    {
        var (graph, scope, targetResourceId) = CreateCollidingStorageGraph(managed);
        var graphStore = new Mock<IMetadataV2GraphStore>();
        graphStore.Setup(store => store.GetCurrentAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MetadataV2GraphSnapshot(graph, "\"base\"", DateTimeOffset.UtcNow));
        MetadataV2Graph? saved = null;
        graphStore.Setup(store => store.SaveAsync(It.IsAny<MetadataV2Graph>(), "\"base\"", It.IsAny<CancellationToken>()))
            .Returns((MetadataV2Graph updated, string? _, CancellationToken _) =>
            {
                saved = updated;
                return Task.FromResult(new MetadataV2GraphSnapshot(updated, "\"saved\"", DateTimeOffset.UtcNow));
            });
        var service = new PostgreSqlLayerPublishingService(Mock.Of<ITableDiscoveryService>(), graphStore.Object,
            NullLogger<PostgreSqlLayerPublishingService>.Instance);
        var type = typeof(PostgreSqlLayerPublishingService);
        var extentType = type.GetNestedType("LayerExtentInsert", BindingFlags.NonPublic)!;
        var extent = Activator.CreateInstance(extentType, [10d, 20d, 30d, 40d, 4326]);
        var extents = (System.Collections.IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(int), extentType))!;
        extents.Add(1, extent);
        var method = type.GetMethod("SyncRefreshedExtentsIntoV2GraphAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await (Task)method.Invoke(service, [Activator.CreateInstance(type.GetNestedType("ExtentRefreshChange", BindingFlags.NonPublic)!, [extents, scope]), null, CancellationToken.None])!;

        saved.Should().NotBeNull();
        saved!.Resources.Single(resource => resource.Metadata.Id == targetResourceId).Spatial!.Bbox
            .Should().BeEquivalentTo(new MetadataV2Bbox { West = 10, South = 20, East = 30, North = 40 });
        saved.Resources.Where(resource => resource.Metadata.Id != targetResourceId)
            .Should().BeEquivalentTo(graph.Resources.Where(resource => resource.Metadata.Id != targetResourceId));
        saved.Publications.Should().BeEquivalentTo(graph.Publications);
        saved.StorageBindings.Should().BeEquivalentTo(graph.StorageBindings);
        graphStore.Verify(store => store.SaveAsync(It.IsAny<MetadataV2Graph>(), "\"base\"", It.IsAny<CancellationToken>()), Times.Once);
    }

    private static (MetadataV2Graph Graph, PostgreSqlLayerPublishingService.LayerStorageScope Scope, string TargetResourceId)
        CreateCollidingStorageGraph(bool managed)
    {
        var firstConnection = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var secondConnection = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var active = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active, State = MetadataV2OperationalState.Ready };
        Guid?[] owners = [firstConnection, secondConnection, null];
        var bindings = owners.Select(owner => new MetadataV2StorageBinding
        {
            Metadata = new() { Id = PostgreSqlLayerPublishingService.BuildLayerGraphId("binding-layer", 1, owner) },
            ResourceId = PostgreSqlLayerPublishingService.BuildLayerGraphId("res-layer", 1, owner),
            ConnectionId = owner?.ToString("D"),
            StorageLayerId = 1,
            Status = active
        }).ToArray();
        var resources = bindings.Select(binding => new MetadataV2Object
        {
            Metadata = new() { Id = binding.ResourceId, Tenant = binding.ConnectionId == secondConnection.ToString("D") ? "foreign" : null },
            StorageBindingIds = [binding.Metadata.Id],
            PrimaryStorageBindingId = binding.Metadata.Id,
            Spatial = new() { Bbox = new() { West = -1, South = -2, East = 1, North = 2 } },
            Status = active
        }).ToArray();
        // Route indexes intentionally differ from the physical handle to exercise authored publications.
        var publications = bindings.SelectMany((binding, index) => new[]
        {
            CreatePublication($"pub-{index}", $"service-{index}", binding.ResourceId, binding.Metadata.Id, 90 + index,
                MetadataV2LayerType.EsriFeatureLayer) with { Status = active },
            CreatePublication($"stac-{index}", $"service-{index}", binding.ResourceId, binding.Metadata.Id, 1,
                MetadataV2LayerType.StacCollection) with { Status = active }
        }).ToArray();
        var services = bindings.Select((_, index) => new MetadataV2Service
        {
            Metadata = new() { Id = $"service-{index}", Name = $"service-{index}" },
            ServiceType = MetadataV2ServiceType.EsriFeatureService,
            Protocols = [ServiceProtocols.FeatureServer],
            PublicationIds = [$"pub-{index}", $"stac-{index}"],
            Status = active
        }).ToArray();
        var connections = owners
            .Where(owner => owner.HasValue)
            .Select(owner => new MetadataV2Connection
            {
                Metadata = new() { Id = owner!.Value.ToString("D") },
                Type = MetadataV2ConnectionType.Database,
                Provider = "postgres",
                Status = active,
            })
            .ToArray();
        var scope = new PostgreSqlLayerPublishingService.LayerStorageScope(firstConnection, managed ? new HashSet<int> { 1 } : null);
        return (new MetadataV2Graph
        {
            Services = services,
            Resources = resources,
            StorageBindings = bindings,
            Publications = publications,
            Connections = connections,
        },
            scope, bindings[managed ? 2 : 0].ResourceId);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void Finding_SRV_DB_009_GraphIdsAreUniqueAcrossDatabaseConnections()
    {
        var firstConnection = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var secondConnection = Guid.Parse("22222222-2222-2222-2222-222222222222");

        var firstResourceId = PostgreSqlLayerPublishingService.BuildLayerGraphId(
            "res-layer", 1, firstConnection);
        var secondResourceId = PostgreSqlLayerPublishingService.BuildLayerGraphId(
            "res-layer", 1, secondConnection);
        var firstBindingId = PostgreSqlLayerPublishingService.BuildLayerGraphId(
            "binding-layer", 1, firstConnection);
        var secondBindingId = PostgreSqlLayerPublishingService.BuildLayerGraphId(
            "binding-layer", 1, secondConnection);

        firstResourceId.Should().NotBe(secondResourceId);
        firstBindingId.Should().NotBe(secondBindingId);
        firstResourceId.Should().Contain(firstConnection.ToString("D"));
        secondResourceId.Should().Contain(secondConnection.ToString("D"));
    }

    [UnitTest]
    public async Task UpsertPublishedLayerMetadataV2Async_RetriesConflictByRebuildingFromReloadedGraph()
    {
        var rebased = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "svc-other", Name = "other-service" },
                    Protocols = [ServiceProtocols.FeatureServer],
                },
            ],
        };
        var (service, store, saved) = CreateConflictPublishingService(new MetadataV2Graph(), rebased);

        await InvokePublishedUpsertAsync(service);

        saved.Value.Should().NotBeNull();
        saved.Value!.Services.Select(item => item.Metadata.Id).Should().Contain("svc-other");
        saved.Value.Services.Should().Contain(item => item.Metadata.Id == "svc-publish-default");
        saved.Value.Resources.Should().Contain(item => item.Metadata.Id == "res-layer-11111111-1111-1111-1111-111111111111-1");
        store.Verify(item => item.GetCurrentAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
        store.Verify(item => item.SaveAsync(It.IsAny<MetadataV2Graph>(), "\"v1\"", It.IsAny<CancellationToken>()), Times.Once);
        store.Verify(item => item.SaveAsync(It.IsAny<MetadataV2Graph>(), "\"v2\"", It.IsAny<CancellationToken>()), Times.Once);
    }

    [UnitTest]
    public async Task UpdateLayerLifecycleMetadataV2Async_RetriesConflictWithoutDroppingReloadedResource()
    {
        var (graph, scope, _) = CreateCollidingStorageGraph(managed: false);
        var rebased = graph with
        {
            Resources = graph.Resources.Append(new MetadataV2Object
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "other-resource", Name = "other-resource" },
            }).ToArray(),
        };
        var (service, store, saved) = CreateConflictPublishingService(graph, rebased);
        var method = typeof(PostgreSqlLayerPublishingService).GetMethod(
            "UpdateLayerLifecycleMetadataV2Async",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        await (Task)method.Invoke(service, [new PostgreSqlLayerPublishingService.LayerLifecycleChange([1], false, scope), null, CancellationToken.None])!;

        saved.Value.Should().NotBeNull();
        saved.Value!.Resources.Should().Contain(resource => resource.Metadata.Id == "other-resource");
        saved.Value.Resources.Single(resource => resource.Metadata.Id == graph.Resources[0].Metadata.Id).Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Retired);
        store.Verify(item => item.SaveAsync(It.IsAny<MetadataV2Graph>(), "\"v2\"", It.IsAny<CancellationToken>()), Times.Once);
    }

    [UnitTest]
    public async Task UpsertLinkedLayerMetadataV2Async_RetriesConflictWithoutDroppingReloadedService()
    {
        var (graph, scope, _) = CreateCollidingStorageGraph(managed: false);
        var rebased = graph with
        {
            Services = graph.Services.Append(new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "svc-other", Name = "other-service" },
                Protocols = [ServiceProtocols.FeatureServer],
            }).ToArray(),
        };
        var (service, _, saved) = CreateConflictPublishingService(graph, rebased);
        var method = typeof(PostgreSqlLayerPublishingService).GetMethod(
            "UpsertLinkedLayerMetadataV2Async",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var layer = new PublishedLayerSummary
        {
            StorageLayerId = 1,
            LayerName = "Layer",
            Schema = "public",
            Table = "source",
            GeometryType = "Point",
            Srid = 4326,
            ServiceName = "linked",
            Enabled = true,
        };

        await (Task)method.Invoke(service, [new PostgreSqlLayerPublishingService.LinkedLayerChange("linked", layer, scope), null, CancellationToken.None])!;

        saved.Value.Should().NotBeNull();
        saved.Value!.Services.Select(item => item.Metadata.Id).Should().Contain("svc-other");
        saved.Value.Services.Should().Contain(item => item.Metadata.Id == "svc-publish-linked");
    }

    [UnitTest]
    public async Task SyncRefreshedExtentsIntoV2GraphAsync_RetriesConflictWithoutDroppingReloadedResource()
    {
        var (graph, scope, targetResourceId) = CreateCollidingStorageGraph(managed: false);
        var rebased = graph with
        {
            Resources = graph.Resources.Append(new MetadataV2Object
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "other-resource", Name = "other-resource" },
            }).ToArray(),
        };
        var (service, _, saved) = CreateConflictPublishingService(graph, rebased);

        await InvokeExtentSyncAsync(service, scope);

        saved.Value.Should().NotBeNull();
        saved.Value!.Resources.Should().Contain(resource => resource.Metadata.Id == "other-resource");
        saved.Value.Resources.Single(resource => resource.Metadata.Id == targetResourceId).Spatial!.Bbox
            .Should().BeEquivalentTo(new MetadataV2Bbox { West = 10, South = 20, East = 30, North = 40 });
    }

    [UnitTest]
    public async Task UpsertPublishedLayerMetadataV2Async_PropagatesConflictAfterRetryBudget()
    {
        var store = new Mock<IMetadataV2GraphStore>();
        store.Setup(item => item.GetCurrentAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MetadataV2GraphSnapshot(new MetadataV2Graph(), "\"v1\"", DateTimeOffset.UtcNow));
        store.Setup(item => item.SaveAsync(It.IsAny<MetadataV2Graph>(), "\"v1\"", It.IsAny<CancellationToken>()))
            .Returns((MetadataV2Graph _, string? _, CancellationToken _) =>
                Task.FromException<MetadataV2GraphSnapshot>(
                    new MetadataV2GraphConcurrencyException("Metadata v2 etag mismatch", "\"v1\"", "\"v2\"")));
        var service = new PostgreSqlLayerPublishingService(
            Mock.Of<ITableDiscoveryService>(),
            store.Object,
            NullLogger<PostgreSqlLayerPublishingService>.Instance);

        var act = () => InvokePublishedUpsertAsync(service);

        await act.Should().ThrowAsync<MetadataV2GraphConcurrencyException>();
        store.Verify(
            item => item.SaveAsync(It.IsAny<MetadataV2Graph>(), "\"v1\"", It.IsAny<CancellationToken>()),
            Times.Exactly(PostgreSqlLayerPublishingService.MetadataGraphConflictAttempts));
        store.Verify(
            item => item.GetCurrentAsync(It.IsAny<CancellationToken>()),
            Times.Exactly(PostgreSqlLayerPublishingService.MetadataGraphConflictAttempts));
    }

    [UnitTest]
    public async Task UpsertPublishedLayerMetadataV2Async_DoesNotRetryUnrelatedInvalidOperation()
    {
        var store = new Mock<IMetadataV2GraphStore>();
        store.Setup(item => item.GetCurrentAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MetadataV2GraphSnapshot(new MetadataV2Graph(), "\"v1\"", DateTimeOffset.UtcNow));
        store.Setup(item => item.SaveAsync(It.IsAny<MetadataV2Graph>(), "\"v1\"", It.IsAny<CancellationToken>()))
            .Returns((MetadataV2Graph _, string? _, CancellationToken _) =>
                Task.FromException<MetadataV2GraphSnapshot>(new InvalidOperationException("published graph rejected")));
        var service = new PostgreSqlLayerPublishingService(
            Mock.Of<ITableDiscoveryService>(),
            store.Object,
            NullLogger<PostgreSqlLayerPublishingService>.Instance);

        var act = () => InvokePublishedUpsertAsync(service);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be("published graph rejected");
        store.Verify(
            item => item.SaveAsync(It.IsAny<MetadataV2Graph>(), "\"v1\"", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private static (PostgreSqlLayerPublishingService Service, Mock<IMetadataV2GraphStore> Store, CapturedGraph Saved)
        CreateConflictPublishingService(MetadataV2Graph first, MetadataV2Graph second)
    {
        var store = new Mock<IMetadataV2GraphStore>();
        store.SetupSequence(item => item.GetCurrentAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MetadataV2GraphSnapshot(first, "\"v1\"", DateTimeOffset.UtcNow))
            .ReturnsAsync(new MetadataV2GraphSnapshot(second, "\"v2\"", DateTimeOffset.UtcNow));
        var saved = new CapturedGraph();
        store.Setup(item => item.SaveAsync(It.IsAny<MetadataV2Graph>(), "\"v1\"", It.IsAny<CancellationToken>()))
            .Returns((MetadataV2Graph _, string? _, CancellationToken _) =>
                Task.FromException<MetadataV2GraphSnapshot>(
                    new MetadataV2GraphConcurrencyException("Metadata v2 etag mismatch", "\"v1\"", "\"v2\"")));
        store.Setup(item => item.SaveAsync(It.IsAny<MetadataV2Graph>(), "\"v2\"", It.IsAny<CancellationToken>()))
            .Returns((MetadataV2Graph graph, string? _, CancellationToken _) =>
            {
                saved.Value = graph;
                return Task.FromResult(new MetadataV2GraphSnapshot(graph, "\"saved\"", DateTimeOffset.UtcNow));
            });
        var service = new PostgreSqlLayerPublishingService(
            Mock.Of<ITableDiscoveryService>(),
            store.Object,
            NullLogger<PostgreSqlLayerPublishingService>.Instance);
        return (service, store, saved);
    }

    private sealed class CapturedGraph
    {
        public MetadataV2Graph? Value { get; set; }
    }

    private static async Task InvokePublishedUpsertAsync(PostgreSqlLayerPublishingService service)
    {
        var connectionId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var request = new LayerPublishRequest
        {
            Schema = "public",
            Table = "source",
            LayerName = "Layer",
            ConnectionId = connectionId,
            StorageMode = LayerStorageMode.Source,
        };
        var serviceType = typeof(PostgreSqlLayerPublishingService);
        var storageType = serviceType.GetNestedType("PublishedLayerStorage", BindingFlags.NonPublic)!;
        var storage = storageType.GetMethod("ForSourceTable")!.Invoke(null, ["public", "source", "objectid", "geometry", 4326, null]);
        var fieldType = serviceType.GetNestedType("LayerFieldInsert", BindingFlags.NonPublic)!;
        var fields = Array.CreateInstance(fieldType, 2);
        fields.SetValue(Activator.CreateInstance(fieldType,
            ["objectid", MetadataV2FieldType.Integer, null, false, null, null, null]), 0);
        fields.SetValue(Activator.CreateInstance(fieldType,
            ["geometry", MetadataV2FieldType.Geometry, null, true, null, null, null]), 1);
        var method = serviceType.GetMethod("UpsertPublishedLayerMetadataV2Async", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)method.Invoke(service,
            ["default", request, 1, storage, "objectid", "geometry", "Point", 4326, null, fields, EmptyDataExtent(serviceType),
                new[] { "Query" }, new PostgreSqlLayerPublishingService.PublicationScope(null, null), false, null, CancellationToken.None])!;
    }

    private static object EmptyDataExtent(Type serviceType)
        => Activator.CreateInstance(serviceType.GetNestedType("LayerDataExtent", BindingFlags.NonPublic)!, [null, null])!;

    private static async Task InvokeExtentSyncAsync(
        PostgreSqlLayerPublishingService service,
        PostgreSqlLayerPublishingService.LayerStorageScope scope)
    {
        var type = typeof(PostgreSqlLayerPublishingService);
        var extentType = type.GetNestedType("LayerExtentInsert", BindingFlags.NonPublic)!;
        var extent = Activator.CreateInstance(extentType, [10d, 20d, 30d, 40d, 4326]);
        var extents = (System.Collections.IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(int), extentType))!;
        extents.Add(1, extent);
        var method = type.GetMethod("SyncRefreshedExtentsIntoV2GraphAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)method.Invoke(service, [Activator.CreateInstance(type.GetNestedType("ExtentRefreshChange", BindingFlags.NonPublic)!, [extents, scope]), null, CancellationToken.None])!;
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("committed", true)]
    [InlineData("aborted", false)]
    [InlineData("in progress", null)]
    [InlineData(null, null)]
    public void InterpretTransactionStatus_ClassifiesOnlyTerminalOutcomes(string? status, bool? expected)
    {
        PostgresTransactionOutcomeObserver.InterpretStatus(status).Should().Be(expected);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task RetryUnresolvedTransactionObservation_WaitsForTerminalOutcome()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();

        var result = await PostgresTransactionOutcomeObserver.RetryUnresolvedObservationAsync(
            () => Task.FromResult<bool?>(++attempts == 3 ? true : null),
            delay =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        result.Should().BeTrue();
        attempts.Should().Be(3);
        delays.Should().Equal(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void IndexSourceGovernanceByStorageLayer_WithSameServiceIndex_UsesGlobalStorageIdentity()
    {
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-alpha", Name = "alpha" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                },
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-beta", Name = "beta" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                }
            ],
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "resource-alpha", License = "MIT" },
                    PrimaryStorageBindingId = "binding-alpha"
                },
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "resource-beta", License = "CC0-1.0" },
                    PrimaryStorageBindingId = "binding-beta"
                }
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-alpha" },
                    ResourceId = "resource-alpha",
                    StorageLayerId = 101
                },
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-beta" },
                    ResourceId = "resource-beta",
                    StorageLayerId = 202
                }
            ],
            Publications =
            [
                new MetadataV2Layer
                {
                    ResourceId = "resource-alpha",
                    ServiceId = "service-alpha",
                    StorageBindingId = "binding-alpha",
                    LayerIndex = 0,
                    PublicationType = MetadataV2LayerType.EsriFeatureLayer
                },
                new MetadataV2Layer
                {
                    ResourceId = "resource-beta",
                    ServiceId = "service-beta",
                    StorageBindingId = "binding-beta",
                    LayerIndex = 0,
                    PublicationType = MetadataV2LayerType.EsriFeatureLayer
                }
            ]
        };

        var alpha = PostgreSqlLayerPublishingService.IndexSourceGovernanceByStorageLayer(graph, "alpha");
        var beta = PostgreSqlLayerPublishingService.IndexSourceGovernanceByStorageLayer(graph, "beta");

        alpha.Should().ContainSingle().Which.Should().Be(new KeyValuePair<int, MetadataV2ObjectMetadata>(
            101,
            graph.Resources[0].Metadata));
        beta.Should().ContainSingle().Which.Should().Be(new KeyValuePair<int, MetadataV2ObjectMetadata>(
            202,
            graph.Resources[1].Metadata));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void FindCanonicalGovernanceLink_PrefersManagedThenFallsBackToAuthoredRelation()
    {
        var metadata = new MetadataV2ObjectMetadata
        {
            Links =
            [
                new MetadataV2Link { Href = "https://example.test/imported-license", Rel = "license" },
                new MetadataV2Link
                {
                    Href = "https://example.test/managed-license",
                    Rel = "license",
                    ManagedBy = LayerSourceGovernance.LinkManager,
                },
                new MetadataV2Link { Href = "https://example.test/imported-source", Rel = "describedby" },
            ],
        };

        PostgreSqlLayerPublishingService.FindCanonicalGovernanceLink(metadata, "license")
            .Should().Be("https://example.test/managed-license");
        PostgreSqlLayerPublishingService.FindCanonicalGovernanceLink(metadata, "describedby")
            .Should().Be("https://example.test/imported-source");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void HydrateSourceGovernance_WithPersistedGraph_UsesSnapshotMetadata()
    {
        var metadata = new MetadataV2ObjectMetadata
        {
            Id = "resource-parcels",
            License = "MIT",
            Attribution = "County GIS",
            Links = [new MetadataV2Link { Href = "https://example.test/license", Rel = "license" }],
        };
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-parcels", Name = "parcels" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                }
            ],
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = metadata,
                    PrimaryStorageBindingId = "binding-parcels",
                }
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-parcels" },
                    ResourceId = metadata.Id,
                    StorageLayerId = 7,
                }
            ],
            Publications =
            [
                new MetadataV2Layer
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "publication-parcels" },
                    ServiceId = "service-parcels",
                    ResourceId = metadata.Id,
                    StorageBindingId = "binding-parcels",
                    PublicationType = MetadataV2LayerType.EsriFeatureLayer,
                    LayerIndex = 7,
                }
            ],
        };
        var layer = new PublishedLayerSummary
        {
            StorageLayerId = 7,
            LayerName = "Parcels",
            Schema = "public",
            Table = "parcels",
            GeometryType = "Polygon",
            ServiceName = "parcels",
        };

        var hydrated = PostgreSqlLayerPublishingService.HydrateSourceGovernance(layer, graph, "parcels");

        hydrated.License.Should().Be("MIT");
        hydrated.Attribution.Should().Be("County GIS");
        hydrated.LicenseUrl.Should().Be("https://example.test/license");
        hydrated.LayerName.Should().Be(layer.LayerName);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void IndexSourceGovernanceByStorageLayer_WithActiveAndRetiredPublications_PrefersActive()
    {
        var retiredMetadata = new MetadataV2ObjectMetadata { Id = "resource-retired", License = "MIT" };
        var activeMetadata = new MetadataV2ObjectMetadata { Id = "resource-active", License = "CC-BY-4.0" };
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-parcels", Name = "parcels" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                },
            ],
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = retiredMetadata,
                    PrimaryStorageBindingId = "binding-retired",
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Retired },
                },
                new MetadataV2Object
                {
                    Metadata = activeMetadata,
                    PrimaryStorageBindingId = "binding-active",
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                },
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-retired" },
                    ResourceId = retiredMetadata.Id,
                    StorageLayerId = 7,
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                },
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-active" },
                    ResourceId = activeMetadata.Id,
                    StorageLayerId = 7,
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                },
            ],
            Publications =
            [
                CreatePublication(
                    "publication-retired",
                    "service-parcels",
                    retiredMetadata.Id,
                    "binding-retired",
                    7,
                    MetadataV2LayerType.EsriFeatureLayer) with
                {
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Retired },
                },
                CreatePublication(
                    "publication-active",
                    "service-parcels",
                    activeMetadata.Id,
                    "binding-active",
                    7,
                    MetadataV2LayerType.EsriFeatureLayer) with
                {
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                },
            ],
        };

        var result = PostgreSqlLayerPublishingService.IndexSourceGovernanceByStorageLayer(graph, "parcels");

        result.Should().ContainSingle().Which.Should().Be(
            new KeyValuePair<int, MetadataV2ObjectMetadata>(7, activeMetadata));

        var activeStatus = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active };
        var retiredStatus = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Retired };
        var bindingLifecycleGraph = graph with
        {
            Resources = graph.Resources.Select(resource => resource with { Status = activeStatus }).ToArray(),
            StorageBindings =
            [
                graph.StorageBindings[0] with { Status = retiredStatus },
                graph.StorageBindings[1] with { Status = activeStatus },
            ],
            Publications = graph.Publications.Select(publication => publication with { Status = activeStatus }).ToArray(),
        };
        var bindingLifecycleResult = PostgreSqlLayerPublishingService.IndexSourceGovernanceByStorageLayer(
            bindingLifecycleGraph,
            "parcels");
        bindingLifecycleResult.Should().ContainSingle().Which.Should().Be(
            new KeyValuePair<int, MetadataV2ObjectMetadata>(7, activeMetadata));

        var retiredOnlyGraph = graph with
        {
            Resources = [graph.Resources[0]],
            StorageBindings = [graph.StorageBindings[0]],
            Publications = [graph.Publications[0]],
        };
        var retiredOnlyResult = PostgreSqlLayerPublishingService.IndexSourceGovernanceByStorageLayer(
            retiredOnlyGraph,
            "parcels");
        retiredOnlyResult.Should().ContainSingle().Which.Should().Be(
            new KeyValuePair<int, MetadataV2ObjectMetadata>(7, retiredMetadata));

        var deprecatedStatus = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Deprecated };
        var deprecatedGraph = graph with
        {
            Resources = [graph.Resources[0], graph.Resources[1] with { Status = deprecatedStatus }],
            Publications = [graph.Publications[0], graph.Publications[1] with { Status = deprecatedStatus }],
        };
        var deprecatedResult = PostgreSqlLayerPublishingService.IndexSourceGovernanceByStorageLayer(
            deprecatedGraph,
            "parcels");
        deprecatedResult.Should().ContainSingle().Which.Should().Be(
            new KeyValuePair<int, MetadataV2ObjectMetadata>(7, activeMetadata));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void IndexSourceGovernanceByStorageLayer_WithActiveAndNonServingSameNameServices_PrefersActive()
    {
        var retiredMetadata = new MetadataV2ObjectMetadata { Id = "resource-retired", License = "MIT" };
        var activeMetadata = new MetadataV2ObjectMetadata { Id = "resource-active", License = "CC-BY-4.0" };
        var retiredStatus = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Retired };
        var activeStatus = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active };
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-retired", Name = "shared" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                    Status = retiredStatus,
                },
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-active", Name = "shared" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                    Status = activeStatus,
                },
            ],
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = retiredMetadata,
                    PrimaryStorageBindingId = "binding-retired",
                    Status = retiredStatus,
                },
                new MetadataV2Object
                {
                    Metadata = activeMetadata,
                    PrimaryStorageBindingId = "binding-active",
                    Status = activeStatus,
                },
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-retired" },
                    ResourceId = retiredMetadata.Id,
                    StorageLayerId = 7,
                    Status = retiredStatus,
                },
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-active" },
                    ResourceId = activeMetadata.Id,
                    StorageLayerId = 8,
                    Status = activeStatus,
                },
            ],
            Publications =
            [
                CreatePublication(
                    "publication-retired",
                    "service-retired",
                    retiredMetadata.Id,
                    "binding-retired",
                    7,
                    MetadataV2LayerType.EsriFeatureLayer) with { Status = retiredStatus },
                CreatePublication(
                    "publication-active",
                    "service-active",
                    activeMetadata.Id,
                    "binding-active",
                    8,
                    MetadataV2LayerType.EsriFeatureLayer) with { Status = activeStatus },
            ],
        };

        var result = PostgreSqlLayerPublishingService.IndexSourceGovernanceByStorageLayer(graph, "shared");

        result.Should().ContainSingle().Which.Should().Be(
            new KeyValuePair<int, MetadataV2ObjectMetadata>(8, activeMetadata));

        var draftStatus = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Draft };
        var draftGraph = graph with
        {
            Resources = [graph.Resources[0] with { Status = draftStatus }, graph.Resources[1]],
            Publications = [graph.Publications[0] with { Status = draftStatus }, graph.Publications[1]],
        };

        var draftResult = PostgreSqlLayerPublishingService.IndexSourceGovernanceByStorageLayer(
            draftGraph,
            "shared");

        draftResult.Should().ContainSingle().Which.Should().Be(
            new KeyValuePair<int, MetadataV2ObjectMetadata>(8, activeMetadata));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void IndexSourceGovernanceByStorageLayer_WithProtocolSpecificNameCollision_UsesFeatureServerResource()
    {
        var featureMetadata = new MetadataV2ObjectMetadata { Id = "resource-feature", License = "CC-BY-4.0" };
        var graph = CreateSharedNameGovernanceGraph(
            featureMetadata,
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-ogc", Name = "shared" },
                    ServiceType = MetadataV2ServiceType.OgcApiFeatures
                },
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-feature", Name = "shared" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                }
            ],
            "service-ogc");

        var result = PostgreSqlLayerPublishingService.IndexSourceGovernanceByStorageLayer(graph, "shared");

        result.Should().ContainSingle().Which.Should().Be(
            new KeyValuePair<int, MetadataV2ObjectMetadata>(7, featureMetadata));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void IndexSourceGovernanceByStorageLayer_WithDisabledSameNameFeatureService_UsesEnabledService()
    {
        var disabledMetadata = new MetadataV2ObjectMetadata { Id = "resource-disabled", License = "MIT" };
        var enabledMetadata = new MetadataV2ObjectMetadata { Id = "resource-enabled", License = "CC-BY-4.0" };
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-disabled", Name = "shared" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.OgcFeatures]
                },
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-enabled", Name = "shared" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer]
                }
            ],
            Resources =
            [
                new MetadataV2Object { Metadata = disabledMetadata },
                new MetadataV2Object { Metadata = enabledMetadata }
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-disabled" },
                    ResourceId = "resource-disabled",
                    StorageLayerId = 7
                },
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-enabled" },
                    ResourceId = "resource-enabled",
                    StorageLayerId = 8
                }
            ],
            Publications =
            [
                CreatePublication("pub-disabled", "service-disabled", "resource-disabled", "binding-disabled", 0, MetadataV2LayerType.EsriFeatureLayer),
                CreatePublication("pub-enabled", "service-enabled", "resource-enabled", "binding-enabled", 0, MetadataV2LayerType.EsriFeatureLayer)
            ]
        };

        var result = PostgreSqlLayerPublishingService.IndexSourceGovernanceByStorageLayer(graph, "shared");

        result.Should().ContainSingle().Which.Should().Be(
            new KeyValuePair<int, MetadataV2ObjectMetadata>(8, enabledMetadata));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void IndexSourceGovernanceByStorageLayer_WithDisabledExactIdCollision_ReturnsConflict()
    {
        var disabledMetadata = new MetadataV2ObjectMetadata { Id = "resource-disabled", License = "MIT" };
        var enabledMetadata = new MetadataV2ObjectMetadata { Id = "resource-enabled", License = "CC-BY-4.0" };
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "shared", Name = "disabled-name" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.OgcFeatures],
                },
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-enabled", Name = "shared" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                },
            ],
            Resources =
            [
                new MetadataV2Object { Metadata = disabledMetadata },
                new MetadataV2Object { Metadata = enabledMetadata },
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-disabled" },
                    ResourceId = "resource-disabled",
                    StorageLayerId = 7,
                },
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-enabled" },
                    ResourceId = "resource-enabled",
                    StorageLayerId = 8,
                },
            ],
            Publications =
            [
                CreatePublication("pub-disabled", "shared", "resource-disabled", "binding-disabled", 0, MetadataV2LayerType.EsriFeatureLayer),
                CreatePublication("pub-enabled", "service-enabled", "resource-enabled", "binding-enabled", 0, MetadataV2LayerType.EsriFeatureLayer),
            ],
        };

        var action = () => PostgreSqlLayerPublishingService.IndexSourceGovernanceByStorageLayer(graph, "shared");

        var exception = action.Should().Throw<LayerPublishingException>().Which;
        exception.ErrorKind.Should().Be(LayerPublishingErrorKind.Conflict);
        exception.Message.Should().Contain("does not resolve to one unique Esri FeatureServer service");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void IndexSourceGovernanceByStorageLayer_WithDisabledNameOnly_ReturnsConflict()
    {
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-disabled", Name = "shared" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.OgcFeatures],
                },
            ],
            Resources =
            [
                new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "resource-disabled" } },
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-disabled" },
                    ResourceId = "resource-disabled",
                    StorageLayerId = 7,
                },
            ],
            Publications =
            [
                CreatePublication(
                    "pub-disabled",
                    "service-disabled",
                    "resource-disabled",
                    "binding-disabled",
                    0,
                    MetadataV2LayerType.EsriFeatureLayer),
            ],
        };

        var action = () => PostgreSqlLayerPublishingService.IndexSourceGovernanceByStorageLayer(graph, "shared");

        var exception = action.Should().Throw<LayerPublishingException>().Which;
        exception.ErrorKind.Should().Be(LayerPublishingErrorKind.Conflict);
        exception.Message.Should().Contain("does not resolve to one unique Esri FeatureServer service");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void IndexSourceGovernanceByStorageLayer_WithProtocolAggregateAndDedicatedFeatureServices_UsesDedicatedFeatureResource()
    {
        var featureMetadata = new MetadataV2ObjectMetadata { Id = "resource-feature", License = "CC-BY-4.0" };
        var activeStatus = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active };
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-aggregate", Name = "shared" },
                    Protocols = [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures],
                    Status = activeStatus,
                },
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-feature", Name = "shared" },
                    Protocols = [ServiceProtocols.FeatureServer],
                    Status = activeStatus,
                }
            ],
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "resource-aggregate", License = "MIT" },
                    Status = activeStatus,
                },
                new MetadataV2Object { Metadata = featureMetadata, Status = activeStatus }
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-aggregate" },
                    ResourceId = "resource-aggregate",
                    StorageLayerId = 7,
                    Status = activeStatus,
                },
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-feature" },
                    ResourceId = "resource-feature",
                    StorageLayerId = 7,
                    Status = activeStatus,
                }
            ],
            Publications =
            [
                CreatePublication(
                    "pub-aggregate",
                    "service-aggregate",
                    "resource-aggregate",
                    "binding-aggregate",
                    7,
                    MetadataV2LayerType.OgcCollection) with { Status = activeStatus },
                CreatePublication(
                    "pub-feature",
                    "service-feature",
                    "resource-feature",
                    "binding-feature",
                    7,
                    MetadataV2LayerType.EsriFeatureLayer) with { Status = activeStatus }
            ]
        };

        var result = PostgreSqlLayerPublishingService.IndexSourceGovernanceByStorageLayer(graph, "shared");

        result.Should().ContainSingle().Which.Should().Be(
            new KeyValuePair<int, MetadataV2ObjectMetadata>(7, featureMetadata));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void IndexSourceGovernanceByStorageLayer_WithMixedPublicationsOnFeatureService_UsesEsriResource()
    {
        var featureMetadata = new MetadataV2ObjectMetadata { Id = "resource-feature", License = "CC-BY-4.0" };
        var graph = CreateSharedNameGovernanceGraph(
            featureMetadata,
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-feature", Name = "shared" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                }
            ],
            "service-feature");

        var result = PostgreSqlLayerPublishingService.IndexSourceGovernanceByStorageLayer(graph, "shared");

        result.Should().ContainSingle().Which.Should().Be(
            new KeyValuePair<int, MetadataV2ObjectMetadata>(7, featureMetadata));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildLayerEnabledMetadataV2Graph_UpdatesAffectedResourceAndPublicationLifecycles()
    {
        var originalCondition = new MetadataV2Condition { Type = "Original", Status = "True" };
        var activeStatus = new MetadataV2Status
        {
            Lifecycle = MetadataV2LifecycleStatus.Active,
            State = MetadataV2OperationalState.Ready,
            Conditions = [originalCondition],
            ObservedAt = DateTimeOffset.Parse("2026-08-01T00:00:00Z", CultureInfo.InvariantCulture),
        };
        var graph = new MetadataV2Graph
        {
            Revision = 7,
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-a" },
                    PublicationIds = ["pub-7-a", "pub-8"],
                },
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-b" },
                    PublicationIds = ["pub-7-b"],
                },
            ],
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "resource-7" },
                    StorageBindingIds = ["binding-7"],
                    PrimaryStorageBindingId = "binding-7",
                    Status = activeStatus,
                },
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "resource-8" },
                    StorageBindingIds = ["binding-8"],
                    PrimaryStorageBindingId = "binding-8",
                    Status = activeStatus,
                },
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-7" },
                    ResourceId = "resource-7",
                    StorageLayerId = 7,
                },
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-8" },
                    ResourceId = "resource-8",
                    StorageLayerId = 8,
                },
            ],
            Publications =
            [
                CreatePublication("pub-7-a", "service-a", "resource-7", "binding-7", 7,
                    MetadataV2LayerType.EsriFeatureLayer) with { Status = activeStatus },
                CreatePublication("pub-7-b", "service-b", "resource-7", "binding-7", 7,
                    MetadataV2LayerType.EsriFeatureLayer) with { Status = activeStatus },
                CreatePublication("pub-8", "service-a", "resource-8", "binding-8", 8,
                    MetadataV2LayerType.EsriFeatureLayer) with { Status = activeStatus },
            ],
        };
        var disabledAt = DateTimeOffset.Parse("2026-08-11T18:00:00Z", CultureInfo.InvariantCulture);

        var disabled = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            graph,
            [7],
            enabled: false,
            disabledAt);

        disabled.Revision.Should().Be(8);
        disabled.Resources.Single(resource => resource.Metadata.Id == "resource-7").Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Retired);
        disabled.Resources.Single(resource => resource.Metadata.Id == "resource-7").Status.Conditions
            .Should().Equal(originalCondition);
        disabled.Publications.Where(publication => publication.ResourceId == "resource-7")
            .Should().AllSatisfy(publication =>
                publication.Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Retired));
        disabled.Resources.Single(resource => resource.Metadata.Id == "resource-8").Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Active);
        disabled.Publications.Single(publication => publication.Metadata.Id == "pub-8").Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Active);

        var enabledAt = DateTimeOffset.Parse("2026-08-11T18:05:00Z", CultureInfo.InvariantCulture);
        var enabled = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            disabled,
            [7, 8],
            enabled: true,
            enabledAt);

        enabled.Revision.Should().Be(9);
        enabled.Resources.Should().AllSatisfy(resource =>
            resource.Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Active));
        enabled.Publications.Should().AllSatisfy(publication =>
            publication.Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Active));
        enabled.Resources.Should().AllSatisfy(resource => resource.Status.ObservedAt.Should().Be(enabledAt));
        enabled.Publications.Should().AllSatisfy(publication => publication.Status.ObservedAt.Should().Be(enabledAt));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildLayerEnabledMetadataV2Graph_WithSharedResource_OnlyRetiresAffectedBinding()
    {
        var activeStatus = new MetadataV2Status
        {
            Lifecycle = MetadataV2LifecycleStatus.Active,
            State = MetadataV2OperationalState.Ready,
        };
        var graph = CreateSharedResourceTwoLayerGraph("service-a", activeStatus);
        var disabledAt = DateTimeOffset.Parse("2026-08-11T19:10:00Z", CultureInfo.InvariantCulture);

        var firstDisabled = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            graph,
            [7],
            enabled: false,
            disabledAt);

        firstDisabled.StorageBindings.Single(binding => binding.Metadata.Id == "binding-7")
            .Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Retired);
        firstDisabled.StorageBindings.Single(binding => binding.Metadata.Id == "binding-8")
            .Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Active);
        firstDisabled.Resources.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Active);
        firstDisabled.Publications.Single(publication => publication.Metadata.Id == "pub-7")
            .Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Retired);
        firstDisabled.Publications.Single(publication => publication.Metadata.Id == "pub-8")
            .Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Active);

        var deprecatedStatus = activeStatus with { Lifecycle = MetadataV2LifecycleStatus.Deprecated };
        var deprecatedSiblingGraph = graph with
        {
            StorageBindings =
            [
                graph.StorageBindings[0],
                graph.StorageBindings[1] with { Status = deprecatedStatus },
            ],
            Publications =
            [
                graph.Publications[0],
                graph.Publications[1] with { Status = deprecatedStatus },
            ],
        };
        var targetDisabledWithDeprecatedSibling =
            PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
                deprecatedSiblingGraph,
                [7],
                enabled: false,
                disabledAt);
        targetDisabledWithDeprecatedSibling.Resources.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Deprecated);
        targetDisabledWithDeprecatedSibling.Publications.Single(publication => publication.Metadata.Id == "pub-8")
            .Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Deprecated);

        var allDisabled = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            firstDisabled,
            [8],
            enabled: false,
            disabledAt.AddMinutes(1));

        allDisabled.StorageBindings.Should().AllSatisfy(binding =>
            binding.Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Retired));
        allDisabled.Resources.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Retired);
        allDisabled.Publications.Should().AllSatisfy(publication =>
            publication.Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Retired));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildLinkedLayerMetadataV2Graph_WithTargetIndexCollision_RejectsAmbiguousStorageRoute()
    {
        var now = DateTimeOffset.Parse("2026-08-09T12:00:00Z", CultureInfo.InvariantCulture);
        var governedMetadata = new MetadataV2ObjectMetadata
        {
            Id = "resource-alpha",
            Name = "Governed parcels",
            License = "CC-BY-4.0",
            Attribution = "County GIS",
            Publisher = "County GIS"
        };
        var graph = new MetadataV2Graph
        {
            Revision = 4,
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-alpha", Name = "alpha" },
                    PublicationIds = ["pub-alpha-101", "pub-stac-alpha-101"]
                },
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-beta", Name = "beta" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                    PublicationIds = ["pub-beta-101"]
                }
            ],
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = governedMetadata,
                    PrimaryStorageBindingId = "binding-alpha",
                    StorageBindingIds = ["binding-alpha"]
                },
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "resource-beta", License = "MIT" },
                    PrimaryStorageBindingId = "binding-beta",
                    StorageBindingIds = ["binding-beta"]
                }
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-alpha" },
                    ResourceId = "resource-alpha",
                    StorageLayerId = 101
                },
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-beta" },
                    ResourceId = "resource-beta",
                    StorageLayerId = 202
                }
            ],
            Publications =
            [
                CreatePublication(
                    "pub-alpha-101",
                    "service-alpha",
                    "resource-alpha",
                    "binding-alpha",
                    101,
                    MetadataV2LayerType.EsriFeatureLayer),
                CreatePublication(
                    "pub-stac-alpha-101",
                    "service-alpha",
                    "resource-alpha",
                    "binding-alpha",
                    101,
                    MetadataV2LayerType.StacCollection),
                CreatePublication(
                    "pub-beta-101",
                    "service-beta",
                    "resource-beta",
                    "binding-beta",
                    101,
                    MetadataV2LayerType.EsriFeatureLayer)
            ]
        };

        var updated = PostgreSqlLayerPublishingService.BuildLinkedLayerMetadataV2Graph(
            graph,
            "beta",
            101,
            "Governed parcels",
            4326,
            now);

        updated.Publications.Single(publication =>
                publication.ServiceId == "service-beta" &&
                publication.ObjectId == "resource-alpha" &&
                publication.LayerTypeValue.Value == MetadataV2LayerType.EsriFeatureLayer)
            .LayerIndex.Should().Be(102);
        updated.Publications.Where(publication =>
                publication.PublicationType == MetadataV2LayerType.StacCollection)
            .Should().ContainSingle().Which.Metadata.Id.Should().Be("pub-stac-alpha-101");
        updated.Publications.Single(publication => publication.Metadata.Id == "pub-beta-101")
            .ResourceId.Should().Be("resource-beta");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildLinkedLayerMetadataV2Graph_WithOtherProtocolAtTargetIndex_AddsFeaturePublication()
    {
        var graph = new MetadataV2Graph
        {
            Revision = 4,
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-beta", Name = "beta" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                    PublicationIds = ["pub-ogc-101"],
                },
            ],
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "resource-alpha" },
                    PrimaryStorageBindingId = "binding-alpha",
                    StorageBindingIds = ["binding-alpha"],
                },
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "resource-beta" },
                    PrimaryStorageBindingId = "binding-beta",
                    StorageBindingIds = ["binding-beta"],
                },
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-alpha" },
                    ResourceId = "resource-alpha",
                    StorageLayerId = 101,
                },
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-beta" },
                    ResourceId = "resource-beta",
                    StorageLayerId = 202,
                },
            ],
            Publications =
            [
                CreatePublication(
                    "pub-ogc-101",
                    "service-beta",
                    "resource-beta",
                    "binding-beta",
                    101,
                    MetadataV2LayerType.OgcCollection),
            ],
        };

        var updated = PostgreSqlLayerPublishingService.BuildLinkedLayerMetadataV2Graph(
            graph,
            "beta",
            101,
            "Governed parcels",
            4326,
            DateTimeOffset.Parse("2026-08-11T08:00:00Z", CultureInfo.InvariantCulture),
            enabled: false);

        updated.Publications.Should().ContainSingle(publication =>
            publication.Metadata.Id == "pub-ogc-101" &&
            publication.PublicationType == MetadataV2LayerType.OgcCollection);
        updated.Publications.Should().ContainSingle(publication =>
            publication.ServiceId == "service-beta" &&
            publication.ResourceId == "resource-alpha" &&
            publication.StorageBindingId == "binding-alpha" &&
            publication.LayerIndex == 102 &&
            publication.PublicationType == MetadataV2LayerType.EsriFeatureLayer);
        updated.Resources.Single(resource => resource.Metadata.Id == "resource-alpha").Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Retired);
        updated.Publications.Single(publication =>
                publication.PublicationType == MetadataV2LayerType.EsriFeatureLayer)
            .Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Retired);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildLinkedLayerMetadataV2Graph_ReactivatesOnlyTheTargetServicePublication()
    {
        var retiredStatus = new MetadataV2Status
        {
            Lifecycle = MetadataV2LifecycleStatus.Retired,
            State = MetadataV2OperationalState.Ready,
        };
        var graph = new MetadataV2Graph
        {
            Revision = 7,
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-alpha", Name = "alpha" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                    PublicationIds = ["pub-alpha"],
                },
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-beta", Name = "beta" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                    PublicationIds = ["pub-beta"],
                },
            ],
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "resource-shared" },
                    StorageBindingIds = ["binding-shared"],
                    PrimaryStorageBindingId = "binding-shared",
                    Status = retiredStatus,
                },
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-shared" },
                    ResourceId = "resource-shared",
                    StorageLayerId = 101,
                },
            ],
            Publications =
            [
                CreatePublication("pub-alpha", "service-alpha", "resource-shared", "binding-shared", 101,
                    MetadataV2LayerType.EsriFeatureLayer) with { Status = retiredStatus },
                CreatePublication("pub-beta", "service-beta", "resource-shared", "binding-shared", 101,
                    MetadataV2LayerType.EsriFeatureLayer) with { Status = retiredStatus },
            ],
        };
        var enabledAt = DateTimeOffset.Parse("2026-08-11T18:10:00Z", CultureInfo.InvariantCulture);

        var updated = PostgreSqlLayerPublishingService.BuildLinkedLayerMetadataV2Graph(
            graph,
            "beta",
            101,
            "Shared layer",
            4326,
            enabledAt,
            enabled: true);

        updated.Resources.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Active);
        updated.StorageBindings.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Active);
        updated.Publications.Should().HaveCount(2);
        var beta = updated.Publications.Single(publication => publication.Metadata.Id == "pub-beta");
        beta.Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Active);
        beta.Status.ObservedAt.Should().Be(enabledAt);
        updated.Publications.Single(publication => publication.Metadata.Id == "pub-alpha")
            .Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Retired);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildLinkedLayerMetadataV2Graph_WithSharedResource_OnlyRetiresTargetBinding()
    {
        var activeStatus = new MetadataV2Status
        {
            Lifecycle = MetadataV2LifecycleStatus.Active,
            State = MetadataV2OperationalState.Ready,
        };
        var graph = CreateSharedResourceTwoLayerGraph("service-alpha", activeStatus) with
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-alpha", Name = "alpha" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                    PublicationIds = ["pub-7", "pub-8"],
                },
            ],
        };

        var updated = PostgreSqlLayerPublishingService.BuildLinkedLayerMetadataV2Graph(
            graph,
            "alpha",
            7,
            "Primary layer",
            4326,
            DateTimeOffset.Parse("2026-08-11T19:30:00Z", CultureInfo.InvariantCulture),
            enabled: false);

        updated.StorageBindings.Single(binding => binding.Metadata.Id == "binding-7")
            .Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Retired);
        updated.StorageBindings.Single(binding => binding.Metadata.Id == "binding-8")
            .Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Active);
        updated.Resources.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Active);
        updated.Publications.Single(publication => publication.Metadata.Id == "pub-7")
            .Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Retired);
        updated.Publications.Single(publication => publication.Metadata.Id == "pub-8")
            .Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Active);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildLinkedLayerMetadataV2Graph_WithExistingPublication_PreservesAuthoredIdentityAndSettings()
    {
        var now = DateTimeOffset.Parse("2026-08-09T12:00:00Z", CultureInfo.InvariantCulture);
        var existingPublication = CreatePublication(
            "legacy-imported-parcels",
            "service-beta",
            "resource-alpha",
            "binding-alpha",
            101,
            MetadataV2LayerType.EsriFeatureLayer) with
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "legacy-imported-parcels",
                Name = "legacy-parcels",
                Title = "Authored parcels title"
            },
            TitleOverride = "Authored override",
            IsPrimary = false
        };
        var authoredService = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "service-beta",
                Name = "beta",
                Title = "Authored service title",
                UpdatedAt = DateTimeOffset.Parse("2025-03-04T05:06:07Z", CultureInfo.InvariantCulture)
            },
            ServiceType = MetadataV2ServiceType.EsriFeatureService,
            Route = "/custom/authored/route",
            Protocols = [ServiceProtocols.FeatureServer]
        };
        var graph = new MetadataV2Graph
        {
            Revision = 7,
            Services = [authoredService],
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "resource-alpha" },
                    PrimaryStorageBindingId = "binding-alpha",
                    StorageBindingIds = ["binding-alpha"]
                }
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-alpha" },
                    ResourceId = "resource-alpha",
                    StorageLayerId = 101
                }
            ],
            Publications = [existingPublication]
        };

        var updated = PostgreSqlLayerPublishingService.BuildLinkedLayerMetadataV2Graph(
            graph,
            "beta",
            101,
            "Replacement title must not overwrite authored settings",
            4326,
            now);

        updated.Should().NotBeNull();
        updated!.Revision.Should().Be(8);
        updated.GeneratedAt.Should().Be(now);
        var updatedPublication = updated.Publications.Should().ContainSingle().Which;
        updatedPublication.Should().BeEquivalentTo(
            existingPublication,
            options => options.Excluding(publication => publication.Status));
        updatedPublication.Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Active);
        updatedPublication.Status.State.Should().Be(MetadataV2OperationalState.Ready);
        updatedPublication.Status.ObservedAt.Should().Be(now);
        var updatedService = updated.Services.Should().ContainSingle().Which;
        updatedService.Metadata.Should().BeSameAs(authoredService.Metadata);
        updatedService.ServiceType.Should().Be(authoredService.ServiceType);
        updatedService.Route.Should().Be(authoredService.Route);
        updatedService.Protocols.Should().Equal(authoredService.Protocols);
        updatedService.Status.Should().BeSameAs(authoredService.Status);
        updatedService.PublicationIds.Should().Equal("legacy-imported-parcels");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildLinkedLayerMetadataV2Graph_WithDuplicateStorageHandles_PrefersCanonicalBindingIdentity()
    {
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-beta", Name = "beta" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                }
            ],
            Resources =
            [
                new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "resource-wrong" } },
                new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "resource-canonical" } }
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "legacy-binding" },
                    ResourceId = "resource-wrong",
                    StorageLayerId = 101
                },
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-layer-101" },
                    ResourceId = "resource-canonical",
                    StorageLayerId = 101
                }
            ]
        };

        var updated = PostgreSqlLayerPublishingService.BuildLinkedLayerMetadataV2Graph(
            graph,
            "beta",
            101,
            "Canonical layer",
            4326,
            DateTimeOffset.Parse("2026-08-10T12:00:00Z", CultureInfo.InvariantCulture));

        updated.Should().NotBeNull();
        var publication = updated!.Publications.Should().ContainSingle().Which;
        publication.ResourceId.Should().Be("resource-canonical");
        publication.StorageBindingId.Should().Be("binding-layer-101");
        publication.LayerIndex.Should().Be(0);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildLinkedLayerMetadataV2Graph_WithAmbiguousLegacyStorageHandles_ReturnsConflict()
    {
        var graph = new MetadataV2Graph
        {
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "legacy-binding-a" },
                    ResourceId = "resource-a",
                    StorageLayerId = 101
                },
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "legacy-binding-b" },
                    ResourceId = "resource-b",
                    StorageLayerId = 101
                }
            ]
        };

        var action = () => PostgreSqlLayerPublishingService.BuildLinkedLayerMetadataV2Graph(
            graph,
            "beta",
            101,
            "Ambiguous layer",
            4326,
            DateTimeOffset.Parse("2026-08-10T12:00:00Z", CultureInfo.InvariantCulture));

        var exception = action.Should().Throw<LayerPublishingException>().Which;
        exception.ErrorKind.Should().Be(LayerPublishingErrorKind.Conflict);
        exception.LayerId.Should().Be(101);
        exception.Message.Should().Contain("multiple legacy storage bindings");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildLinkedLayerMetadataV2Graph_WithMissingCanonicalBinding_ReturnsConflict()
    {
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-beta", Name = "beta" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                }
            ]
        };

        var action = () => PostgreSqlLayerPublishingService.BuildLinkedLayerMetadataV2Graph(
            graph,
            "beta",
            101,
            "Missing layer",
            4326,
            DateTimeOffset.Parse("2026-08-10T12:00:00Z", CultureInfo.InvariantCulture));

        var exception = action.Should().Throw<LayerPublishingException>().Which;
        exception.ErrorKind.Should().Be(LayerPublishingErrorKind.Conflict);
        exception.LayerId.Should().Be(101);
        exception.Message.Should().Contain("absent from the canonical metadata graph");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildLinkedLayerMetadataV2Graph_WithMissingCanonicalResource_ReturnsConflict()
    {
        var graph = new MetadataV2Graph
        {
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-layer-101" },
                    ResourceId = "resource-missing",
                    StorageLayerId = 101
                }
            ]
        };

        var action = () => PostgreSqlLayerPublishingService.BuildLinkedLayerMetadataV2Graph(
            graph,
            "beta",
            101,
            "Dangling layer",
            4326,
            DateTimeOffset.Parse("2026-08-10T12:00:00Z", CultureInfo.InvariantCulture));

        var exception = action.Should().Throw<LayerPublishingException>().Which;
        exception.ErrorKind.Should().Be(LayerPublishingErrorKind.Conflict);
        exception.LayerId.Should().Be(101);
        exception.Message.Should().Contain("references missing canonical resource 'resource-missing'");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildLinkedLayerMetadataV2Graph_WithProtocolSpecificNameCollision_SelectsFeatureServer()
    {
        var ogcService = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "service-ogc", Name = "beta" },
            ServiceType = MetadataV2ServiceType.OgcApiFeatures,
            Route = "/ogc/features"
        };
        var featureService = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "service-feature", Name = "beta" },
            ServiceType = MetadataV2ServiceType.EsriFeatureService,
            Route = "/custom/beta/FeatureServer",
            Protocols = [ServiceProtocols.FeatureServer],
        };
        var graph = new MetadataV2Graph
        {
            Services = [ogcService, featureService],
            Resources =
            [
                new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "resource-alpha" } }
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-layer-101" },
                    ResourceId = "resource-alpha",
                    StorageLayerId = 101
                }
            ]
        };

        var updated = PostgreSqlLayerPublishingService.BuildLinkedLayerMetadataV2Graph(
            graph,
            "beta",
            101,
            "Parcels",
            4326,
            DateTimeOffset.Parse("2026-08-10T12:00:00Z", CultureInfo.InvariantCulture));

        updated.Should().NotBeNull();
        updated!.Services.Single(service => service.Metadata.Id == "service-ogc")
            .Should().BeSameAs(ogcService);
        var updatedFeatureService = updated.Services.Single(service => service.Metadata.Id == "service-feature");
        updatedFeatureService.Route.Should().Be("/custom/beta/FeatureServer");
        updatedFeatureService.PublicationIds.Should().ContainSingle();
        updated.Publications.Should().ContainSingle().Which.ServiceId.Should().Be("service-feature");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildLinkedLayerMetadataV2Graph_WithNonFeatureExactIdCollision_ReturnsConflict()
    {
        AssertLinkedLayer101ToBetaConflicts(CreateAlphaLayer101Graph(
            new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "beta", Name = "disabled-name" },
                ServiceType = MetadataV2ServiceType.OgcApiFeatures,
                Protocols = [ServiceProtocols.OgcFeatures],
            },
            new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "service-enabled", Name = "beta" },
                ServiceType = MetadataV2ServiceType.EsriFeatureService,
                Protocols = [ServiceProtocols.FeatureServer],
            }));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildLinkedLayerMetadataV2Graph_WithDisabledNameOnly_ReturnsConflict()
    {
        AssertLinkedLayer101ToBetaConflicts(CreateAlphaLayer101Graph(
            new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "service-disabled", Name = "beta" },
                ServiceType = MetadataV2ServiceType.EsriFeatureService,
                Protocols = [ServiceProtocols.OgcFeatures],
            }));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildLinkedLayerMetadataV2Graph_WithAmbiguousFeatureServerName_ReturnsConflict()
    {
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-feature-a", Name = "beta" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                },
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-feature-b", Name = "beta" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                }
            ],
            Resources =
            [
                new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "resource-alpha" } }
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-layer-101" },
                    ResourceId = "resource-alpha",
                    StorageLayerId = 101
                }
            ]
        };

        var action = () => PostgreSqlLayerPublishingService.BuildLinkedLayerMetadataV2Graph(
            graph,
            "beta",
            101,
            "Parcels",
            4326,
            DateTimeOffset.Parse("2026-08-10T12:00:00Z", CultureInfo.InvariantCulture));

        var exception = action.Should().Throw<LayerPublishingException>().Which;
        exception.ErrorKind.Should().Be(LayerPublishingErrorKind.Conflict);
        exception.Message.Should().Contain("does not resolve to one unique Esri FeatureServer service");
    }

    private static MetadataV2Layer CreatePublication(
        string id,
        string serviceId,
        string resourceId,
        string bindingId,
        int layerIndex,
        MetadataV2LayerType publicationType)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = id, Name = layerIndex.ToString(CultureInfo.InvariantCulture) },
            ServiceId = serviceId,
            ResourceId = resourceId,
            StorageBindingId = bindingId,
            PublicationType = publicationType,
            Identifier = new MetadataV2LayerIdentifier
            {
                Value = layerIndex.ToString(CultureInfo.InvariantCulture),
                IsNumeric = true
            }
        };

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildAttributesExpression_WithWideTables_ChunksJsonbBuildObjectCalls()
    {
        var attributeType = typeof(PostgreSqlLayerPublishingService).GetNestedType("SnapshotAttribute", BindingFlags.NonPublic)!;
        var attributes = Array.CreateInstance(attributeType, 51);
        for (var index = 1; index <= 51; index++)
        {
            var sourceColumn = index == 51 ? "Field 51" : $"field_{index}";
            attributes.SetValue(Activator.CreateInstance(attributeType, $"field_{index}", sourceColumn), index - 1);
        }

        var method = typeof(PostgreSqlLayerPublishingService).GetMethod(
            "BuildAttributesExpression",
            BindingFlags.NonPublic | BindingFlags.Static);

        method.Should().NotBeNull();

        var expression = (string)method!.Invoke(null, [attributes])!;

        expression.Split("jsonb_build_object", StringSplitOptions.None).Length.Should().Be(3);
        expression.Should().Contain(" || ");
        expression.Should().Contain("'field_1', src.\"field_1\"");
        expression.Should().Contain("'field_51', src.\"Field 51\"");
    }
}
