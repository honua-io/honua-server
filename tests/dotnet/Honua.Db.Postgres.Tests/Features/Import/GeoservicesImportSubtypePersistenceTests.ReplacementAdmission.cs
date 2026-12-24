// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Db.Postgres.Features.Metadata;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Moq;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoservicesImportSubtypePersistenceTests
{
    private const string ReplacedServicePath = "/rest/services/Survey/Parcels/FeatureServer";
    private const string ReplacedServiceUrl = "https://example.com" + ReplacedServicePath;

    [IntegrationTest]
    public Task ImportLayerAsync_ReplacementIntoAnotherService_KeepsTheRowsAndTheExistingPublication()
        => AssertReplacementIntoAnotherServiceIsRefusedAsync((_, newServiceName) => new() { ServiceName = newServiceName });

    [IntegrationTest]
    public Task ImportLayerAsync_ReplacementPlannedForAnotherService_KeepsTheRowsAndTheExistingPublication()
        => AssertReplacementIntoAnotherServiceIsRefusedAsync((published, newServiceName) =>
        {
            var target = GeoservicesImportTargetPlanner.Plan(published.Graph.Graph, new()
            {
                ServiceUrl = ReplacedServiceUrl,
                ServiceName = newServiceName,
                PublicName = "Different",
                FolderId = new(published.Target.FolderId)
            }, null);
            return new() { ServiceName = target.ServiceName, Target = target };
        });

    [IntegrationTest]
    public async Task ImportLayerAsync_LayerMovesToAnotherServiceDuringTheTransfer_KeepsTheRows()
    {
        await using var published = await PublishEditedParcelsAsync();
        var newOwner = $"second_{Guid.NewGuid():N}";
        try
        {
            using var source = new BeforeFeaturesHandler(
                ParcelsSource(), () => MoveLayersAsync(published.Request.ServiceName!, newOwner));
            var importer = CreateService(published.Store, published.Request.TargetSchema!, false, handler: source);

            var result = await importer.ImportLayerAsync(published.Request with { OverwriteExisting = true });

            result.DataCommitted.Should().BeFalse();
            result.ErrorCode.Should().Be("import.target_published_elsewhere");
            (await ReadParcelStatusAsync(published)).Should().Be("edited here");
        }
        finally
        {
            await CleanupCatalogAsync(newOwner);
        }
    }

    private sealed record ReplacementDestination
    {
        public required string ServiceName { get; init; }

        public GeoservicesImportTarget? Target { get; init; }
    }

    private async Task AssertReplacementIntoAnotherServiceIsRefusedAsync(
        Func<PublishedParcels, string, ReplacementDestination> destinationFor)
    {
        await using var published = await PublishEditedParcelsAsync();
        var newServiceName = $"replacement_{Guid.NewGuid():N}";
        var destination = destinationFor(published, newServiceName);
        try
        {
            var result = await CreateService(published.Store, published.Request.TargetSchema!, false, handler: ParcelsSource())
                .ImportLayerAsync(published.Request with
                {
                    OverwriteExisting = true,
                    ServiceName = destination.ServiceName,
                    Target = destination.Target
                });

            (await ReadParcelStatusAsync(published)).Should().Be(
                "edited here", "a replacement that another service's publication refuses must not touch the rows");
            result.DataCommitted.Should().BeFalse();
            result.ErrorMessage.Should().Contain("does not belong to the requested service");
            result.PublishedLayerId.Should().BeNull();
            var after = await published.Store.GetCurrentAsync();
            after.Etag.Should().Be(published.Graph.Etag);
            after.Graph.Services.Should().NotContain(service => service.Metadata.Name == newServiceName);
        }
        finally
        {
            await CleanupCatalogAsync(newServiceName);
        }
    }

    private sealed class PublishedParcels(Func<Task> cleanUp) : IAsyncDisposable
    {
        public required PostgresMetadataV2GraphStore Store { get; init; }

        public required GeoservicesImportRequest Request { get; init; }

        public required MetadataV2GraphSnapshot Graph { get; init; }

        public GeoservicesImportTarget Target => Request.Target!;

        public async ValueTask DisposeAsync() => await cleanUp();
    }

    private Task<PublishedParcels> PublishEditedParcelsAsync(string? serviceNamespace = null)
        => ImportEditedParcelsAsync(graph =>
        {
            var target = GeoservicesImportTargetPlanner.Plan(graph, new()
            {
                ServiceUrl = ReplacedServiceUrl,
                ServiceName = $"original_{Guid.NewGuid():N}",
                PublicName = "Parcels",
                Namespace = serviceNamespace
            }, serviceNamespace is null ? null : ParcelsTenant);
            return new() { ServiceName = target.ServiceName, Target = target };
        });

    private Task<PublishedParcels> ImportUnpublishedParcelsAsync() => ImportEditedParcelsAsync(_ => null);

    private const string ParcelsTenant = "owner";

    private static ITenantContext ParcelsOwner()
    {
        var tenant = new Mock<ITenantContext>();
        tenant.SetupGet(context => context.TenantId).Returns(ParcelsTenant);
        return tenant.Object;
    }

    private async Task<PublishedParcels> ImportEditedParcelsAsync(Func<MetadataV2Graph, ReplacementDestination?> destinationFor)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("ImportReplacementTarget");
        await EnsureCatalogSchemaAsync();
        await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, "honua");
        var store = new PostgresMetadataV2GraphStore(new FixtureConnectionProvider(fixture), $"Replacement-{Guid.NewGuid():N}",
            FixtureBypassDatabaseSchemaGuard.Instance);
        var destination = destinationFor((await store.GetCurrentAsync()).Graph);
        var request = new GeoservicesImportRequest
        {
            ServiceUrl = ReplacedServiceUrl,
            LayerId = 0,
            TableName = "existing_parcels",
            TargetSchema = schema,
            BatchSize = 10,
            MaxRetries = 0,
            AutoPublish = destination is not null,
            ServiceName = destination?.ServiceName,
            Target = destination?.Target
        };
        var imported = await CreateService(store, schema, false, handler: ParcelsSource(), tenantContext: ParcelsOwner()).ImportLayerAsync(request);
        imported.DataCommitted.Should().BeTrue(imported.ErrorMessage);
        imported.PublishedLayerId.HasValue.Should().Be(destination is not null, string.Join("; ", imported.Warnings));
        await using var edit = fixture.DataSource.CreateCommand($"UPDATE \"{schema}\".existing_parcels SET status = 'edited here'");
        (await edit.ExecuteNonQueryAsync()).Should().Be(1);
        return new PublishedParcels(async () =>
        {
            await CleanupCatalogAsync(request.ServiceName ?? string.Empty);
            await fixture.DropSchemaAsync(schema);
        })
        { Store = store, Request = request, Graph = await store.GetCurrentAsync() };
    }

    private static SubtypeFeatureServerHandler ParcelsSource() => new(false, false, false, false, false, ReplacedServicePath);

    private async Task MoveLayersAsync(string serviceName, string newOwner)
    {
        await using var move = fixture.DataSource.CreateCommand("""
            INSERT INTO honua.services (service_name) VALUES (@newOwner);
            UPDATE honua.service_layers SET service_name = @newOwner WHERE service_name = @serviceName;
            """);
        move.Parameters.AddWithValue("newOwner", newOwner);
        move.Parameters.AddWithValue("serviceName", serviceName);
        await move.ExecuteNonQueryAsync();
    }

    private async Task<object?> ReadParcelStatusAsync(PublishedParcels published)
    {
        await using var read = fixture.DataSource.CreateCommand(
            $"SELECT status FROM \"{published.Request.TargetSchema}\".existing_parcels");
        return await read.ExecuteScalarAsync();
    }

    private sealed class BeforeFeaturesHandler(HttpMessageHandler source, Func<Task> beforeFeatures) : DelegatingHandler(source)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Query.Contains("resultOffset=0", StringComparison.Ordinal))
            {
                await beforeFeatures();
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
