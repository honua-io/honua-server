// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Collaboration;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Validation;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Hosting.UnitTests.Features.Validation;

[Protocol(TestProtocols.Infrastructure)]
public sealed class PublicationEditStoreTests
{
    [UnitTest]
    [Operation(Operations.Update)]
    public async Task ResolveSourceAsync_WithAuditAndLockDecorators_WrapsExternalWriterInLockThenAuditOrder()
    {
        var connectionId = Guid.NewGuid();
        var (snapshot, service, publication) = CreateSnapshot(connectionId);

        var boundReader = Substitute.For<IFeatureReader>();
        var boundWriter = new RecordingWriter(FeatureEditResult.Success(
            createdCount: 0,
            updatedCount: 0,
            deletedCount: 1,
            createdIds: [],
            deleteResults: [EditOperationResult.Success(10)]));

        var provider = Substitute.For<IFeatureDataProvider, IBindableFeatureDataProvider>();
        provider.ProviderName.Returns(DataProviderNames.SqlServer);
        provider.Capabilities.Returns(new FeatureProviderCapabilities { SupportsQuery = true });
        provider.Reader.Returns(boundReader);
        ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(Arg.Any<FeatureProviderBinding>()).Returns(boundReader);
        ((IBindableFeatureDataProvider)provider).CreateWriterForBinding(Arg.Any<FeatureProviderBinding>()).Returns(boundWriter);

        var registry = Substitute.For<ISecureConnectionRegistry>();
        registry.GetConnectionAsync(connectionId.ToString(), Arg.Any<CancellationToken>())
            .Returns(new DataConnection
            {
                ConnectionId = connectionId,
                Provider = DataProviderNames.SqlServer,
                Name = "rds-sqlserver",
                IsActive = true,
                SecretType = "aws",
                SecretRef = "aws:secretsmanager:test"
            });

        var auditLog = Substitute.For<IAuditLog>();
        var snapshotProvider = Substitute.For<IMetadataV2GraphProvider>();
        snapshotProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);

        var services = new ServiceCollection();
        services.AddSingleton(snapshotProvider);
        services.AddSingleton(new FeatureProviderQueryRouter(
            registry,
            new FeatureDataProviderRegistry([provider]),
            DataProviderNames.Postgis));
        services.AddSingleton(auditLog);
        services.AddSingleton(Substitute.For<IFeatureWriter>());
        services.AddAuditingFeatureWriter();
        services.AddFeatureLockEnforcingFeatureWriter();
        services.AddSourceBackedWriteGuard();

        await using var serviceProvider = services.BuildServiceProvider();
        var httpContext = new DefaultHttpContext
        {
            RequestServices = serviceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "editor-b")], "test"))
        };
        serviceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext = httpContext;

        var store = await new PublicationEditTarget(snapshot, service, publication)
            .ResolveSourceAsync(httpContext, CancellationToken.None);

        store.Should().NotBeNull();
        store!.Writer.Should().BeOfType<FeatureLockEnforcingFeatureWriter>();

        // 1. Leased feature held by another editor must be blocked BEFORE AuditingFeatureWriter or BoundWriter sees it.
        var locks = serviceProvider.GetRequiredService<IFeatureLockService>();
        await locks.ClaimAsync(
            FeatureRef.Canonical("svc", 7, 42),
            new LockHolder("editor-a", "Editor A"),
            TimeSpan.FromMinutes(5),
            FeatureLockAccessContext.AuthorizedWrite,
            CancellationToken.None);

        var blocked = await store.Writer.ApplyEditsAsync(
            7,
            FeatureEditBatch.Create(deletes: [42]),
            CancellationToken.None);

        blocked.WasRolledBack.Should().BeTrue();
        blocked.DeleteResults.Should().ContainSingle()
            .Which.ErrorCode.Should().Be(FeatureLockEnforcingFeatureWriter.LockedErrorCode);
        boundWriter.ApplyCalls.Should().Be(0);
        await auditLog.DidNotReceive().RecordAsync(Arg.Any<AuditEvent>(), Arg.Any<CancellationToken>());

        // 2. Unleased feature delete reaches BoundWriter and emits an audit event.
        var applied = await store.Writer.ApplyEditsAsync(
            7,
            FeatureEditBatch.Create(deletes: [10]),
            CancellationToken.None);

        applied.IsSuccess.Should().BeTrue();
        boundWriter.ApplyCalls.Should().Be(1);
        await auditLog.Received(1).RecordAsync(
            Arg.Is<AuditEvent>(evt => evt.Outcome == AuditOutcome.Success),
            Arg.Any<CancellationToken>());
    }

    private sealed class RecordingWriter(FeatureEditResult result) : IFeatureWriter
    {
        public int ApplyCalls { get; private set; }

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            ApplyCalls++;
            return Task.FromResult(result);
        }
    }

    private static (MetadataV2GraphSnapshot Snapshot, MetadataV2Service Service, MetadataV2Layer Publication)
        CreateSnapshot(Guid connectionId)
    {
        var graphJson = $$"""
            {
              "services": [
                {
                  "metadata": { "id": "svc", "name": "svc" },
                  "options": { "capabilities": ["Query", "Create", "Update", "Delete", "Editing"] }
                }
              ],
              "connections": [
                { "metadata": { "id": "{{connectionId}}" }, "type": "database", "provider": "sqlserver" }
              ],
              "resources": [
                {
                  "metadata": { "id": "res-sql", "name": "parcels" },
                  "type": "feature-dataset",
                  "storageBindingIds": ["bind-sql"],
                  "schemaFields": [
                    { "name": "objectid", "type": "biginteger", "nullable": false, "semanticRoles": ["id.primary"] }
                  ]
                }
              ],
              "storageBindings": [
                {
                  "metadata": { "id": "bind-sql" },
                  "resourceId": "res-sql",
                  "connectionId": "{{connectionId}}",
                  "storageType": "relational-table",
                  "locator": "dbo.parcels",
                  "storageLayerId": 7,
                  "options": { "sourceBacked": true }
                }
              ],
              "publications": [
                {
                  "metadata": { "id": "pub-sql", "name": "parcels" },
                  "resourceId": "res-sql",
                  "serviceId": "svc",
                  "storageBindingId": "bind-sql",
                  "identifier": { "value": "0", "isNumeric": true }
                }
              ]
            }
            """;

        var graph = JsonSerializer.Deserialize(graphJson, MetadataV2JsonContext.Default.MetadataV2Graph)!;
        var snapshot = new MetadataV2GraphSnapshot(graph, "etag", DateTimeOffset.UnixEpoch);
        return (snapshot, graph.Services.Single(), graph.Publications.Single());
    }
}
