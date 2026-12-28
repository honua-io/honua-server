// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Db.Postgres.Features.Admin;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Honua.Db.Postgres.Tests.Features.Admin;

[Trait("Tier", "Fast")]
public sealed class LayerDeletionTenantIsolationTests
{
    [Fact]
    public async Task ValidateTableForPublishAsync_CrossTenantService_ThrowsNotFoundWithoutDiscovery()
    {
        var discovery = Substitute.For<ITableDiscoveryService>();
        var service = CreatePublishingService(CreateTenantServiceGraph(), discovery, "tenant-b");

        var act = () => service.ValidateTableForPublishAsync(
            "Host=unused;Database=unused",
            new TablePublishValidationRequest
            {
                Schema = "public",
                Table = "parcels",
                ServiceName = "tenant_a_service"
            });

        (await act.Should().ThrowAsync<LayerPublishingException>())
            .Which.ErrorKind.Should().Be(LayerPublishingErrorKind.NotFound);
        await discovery.DidNotReceiveWithAnyArgs().DiscoverPostGisTablesAsync(default(string)!, default);
    }

    [Fact]
    public async Task ValidateTableForPublishAsync_SameTenantService_DoesNotFailTenantCheck()
    {
        var service = CreatePublishingService(CreateTenantServiceGraph(), Substitute.For<ITableDiscoveryService>(), "tenant-a");

        var act = () => service.ValidateTableForPublishAsync(
            "Host=unused;Database=unused",
            new TablePublishValidationRequest
            {
                Schema = "public",
                Table = "parcels",
                ServiceName = "tenant_a_service"
            });

        await act.Should().ThrowAsync<Npgsql.NpgsqlException>();
    }

    [Fact]
    public void FindPublishedResource_ScopedToConnection_IgnoresForeignConnectionWithMoreFields()
    {
        var connectionA = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var connectionB = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var connectionC = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var resAId = PostgreSqlLayerPublishingService.BuildLayerGraphId("res-layer", 7, connectionA);
        var resBId = PostgreSqlLayerPublishingService.BuildLayerGraphId("res-layer", 7, connectionB);
        var graph = CreateScopedConnectionGraph(connectionA, connectionB);

        PostgreSqlLayerPublishingService.FindPublishedResource(
                graph, 7, new PostgreSqlLayerPublishingService.LayerStorageScope(connectionA))
            ?.Metadata.Id.Should().Be(resAId);
        PostgreSqlLayerPublishingService.FindPublishedResource(
                graph, 7, new PostgreSqlLayerPublishingService.LayerStorageScope(connectionB))
            ?.Metadata.Id.Should().Be(resBId);
        PostgreSqlLayerPublishingService.FindPublishedResource(
                graph, 7, new PostgreSqlLayerPublishingService.LayerStorageScope(connectionC))
            .Should().BeNull();
    }

    [Fact]
    public void PreserveDependencyMetadata_UnscopedPublish_RejectsTenantScopedDependencyAndAllowsShared()
    {
        var shared = new MetadataV2ObjectMetadata { Id = "conn-shared", Name = "Shared" };
        var tenantScoped = new MetadataV2ObjectMetadata
        {
            Id = "conn-tenant-a",
            Name = "Tenant A",
            Tenant = "tenant-a",
            Namespace = "maps"
        };
        var created = new MetadataV2ObjectMetadata { Id = "conn-new", Name = "New" };
        var unscoped = new PostgreSqlLayerPublishingService.PublicationScope(null, null);

        PostgreSqlLayerPublishingService.PreserveDependencyMetadata(shared, created, unscoped)
            .Should().BeSameAs(shared);

        var act = () => PostgreSqlLayerPublishingService.PreserveDependencyMetadata(tenantScoped, created, unscoped);
        act.Should().Throw<LayerPublishingException>()
            .Which.ErrorKind.Should().Be(LayerPublishingErrorKind.NotFound);
    }

    [Fact]
    public void ReadServiceOwnershipResult_SqlNullAndDbNull_ReturnsFalse()
    {
        PostgreSqlLayerPublishingService.ReadServiceOwnershipResult(null).Should().BeFalse();
        PostgreSqlLayerPublishingService.ReadServiceOwnershipResult(DBNull.Value).Should().BeFalse();
    }

    [Fact]
    public void ReadServiceOwnershipResult_FalseValue_ReturnsFalse()
        => PostgreSqlLayerPublishingService.ReadServiceOwnershipResult(false).Should().BeFalse();

    [Fact]
    public void ReadServiceOwnershipResult_TrueValue_ReturnsTrue()
        => PostgreSqlLayerPublishingService.ReadServiceOwnershipResult(true).Should().BeTrue();

    private static MetadataV2Graph CreateTenantServiceGraph() => new()
    {
        Services =
        [
            new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata
                {
                    Id = "svc-tenant-a",
                    Name = "tenant_a_service",
                    Namespace = "maps",
                    Tenant = "tenant-a"
                }
            }
        ]
    };

    private static MetadataV2Graph CreateScopedConnectionGraph(Guid connectionA, Guid connectionB)
    {
        var resAId = PostgreSqlLayerPublishingService.BuildLayerGraphId("res-layer", 7, connectionA);
        var resBId = PostgreSqlLayerPublishingService.BuildLayerGraphId("res-layer", 7, connectionB);
        return new MetadataV2Graph
        {
            StorageBindings =
            [
                CreateBinding("bind-a", resAId, connectionA),
                CreateBinding("bind-b", resBId, connectionB)
            ],
            Resources =
            [
                CreateScopedResource(resAId, "tenant-a", []),
                CreateScopedResource(resBId, "tenant-b", ["secret"]),
                CreateScopedResource("res-layer-7", "unscoped", [])
            ]
        };
    }

    private static MetadataV2StorageBinding CreateBinding(string id, string resourceId, Guid connectionId)
        => new()
        {
            Metadata = new() { Id = id },
            ResourceId = resourceId,
            ConnectionId = connectionId.ToString("D"),
            StorageLayerId = 7
        };

    private static MetadataV2Object CreateScopedResource(string id, string tenant, string[] extraFieldNames)
        => new()
        {
            Metadata = new() { Id = id, Tenant = tenant },
            SchemaFields =
            [
                new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.Integer },
                .. extraFieldNames.Select(name => new MetadataV2Field { Name = name, Type = MetadataV2FieldType.String })
            ]
        };

    private static PostgreSqlLayerPublishingService CreatePublishingService(
        MetadataV2Graph graph,
        ITableDiscoveryService discovery,
        string? tenantId)
    {
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(tenantId);
        tenantContext.Source.Returns(TenantContextSource.Header);
        return new PostgreSqlLayerPublishingService(
            discovery,
            new StaticGraphStore(graph),
            NullLogger<PostgreSqlLayerPublishingService>.Instance,
            tenantContext: tenantContext);
    }

    private sealed class StaticGraphStore(MetadataV2Graph graph) : IMetadataV2GraphStore
    {
        private readonly MetadataV2GraphSnapshot _snapshot = new(graph, "\"v1\"", DateTimeOffset.UtcNow);

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(null);

        public Task<MetadataV2GraphSnapshot> SaveAsync(MetadataV2Graph updated, string? expectedEtag, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<MetadataV2GraphSnapshot> ActivateRevisionAsync(long revision, string? expectedCurrentEtag, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
