// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoservicesImportSubtypePersistenceTests
{
    [IntegrationTest]
    public async Task ImportLayerAsync_PublicationWithoutAServiceName_IsRefusedBeforeReadingTheSource()
    {
        await using var published = await PublishEditedParcelsAsync();
        var requests = 0;
        using var source = new CountingHandler(ParcelsSource(), () => requests++);

        var result = await CreateService(published.Store, published.Request.TargetSchema!, false, handler: source)
            .ImportLayerAsync(published.Request with { OverwriteExisting = true, ServiceName = null, Target = null });

        (await ReadParcelStatusAsync(published)).Should().Be("edited here");
        result.DataCommitted.Should().BeFalse();
        result.ErrorCode.Should().Be("import.publication_refused");
        result.ErrorMessage.Should().Contain("service name");
        requests.Should().Be(0);
    }

    [IntegrationTest]
    public Task ImportLayerAsync_ReplacementRowsOutsideTheServicesAreaOfUse_KeepsTheRows()
        => AssertUnservableRowsAreRefusedAsync(2193, ParcelsSource());

    [IntegrationTest]
    public Task ImportLayerAsync_ReplacementRowsThatCannotBeConverted_KeepsTheRows()
        => AssertUnservableRowsAreRefusedAsync(3857, new ImpossibleLatitudeHandler(ParcelsSource()));

    private async Task AssertUnservableRowsAreRefusedAsync(int serviceSrid, HttpMessageHandler source)
    {
        await using var parcels = await ImportUnpublishedParcelsAsync();
        var serviceName = $"projected_{Guid.NewGuid():N}";
        await CreateServiceWithSridAsync(serviceName, serviceSrid);
        try
        {
            var result = await CreateService(parcels.Store, parcels.Request.TargetSchema!, false, handler: source)
                .ImportLayerAsync(parcels.Request with { AutoPublish = true, OverwriteExisting = true, ServiceName = serviceName });

            (await ReadParcelStatusAsync(parcels)).Should().Be("edited here", "the refused publication must not cost the earlier rows");
            result.DataCommitted.Should().BeFalse();
            result.ErrorCode.Should().Be("import.publication_refused");
        }
        finally
        {
            await CleanupCatalogAsync(serviceName);
        }
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_ReplacementIntoAServiceOfAnotherNamespace_IsRefusedBeforeReadingFeatures()
    {
        await using var parcels = await ImportUnpublishedParcelsAsync();
        await using var owner = await PublishEditedParcelsAsync("maps");
        var featureReads = 0;
        using var source = new BeforeFeaturesHandler(ParcelsSource(), () =>
        {
            featureReads++;
            return Task.CompletedTask;
        });

        var result = await CreateService(owner.Store, parcels.Request.TargetSchema!, false, handler: source)
            .ImportLayerAsync(parcels.Request with { AutoPublish = true, OverwriteExisting = true, ServiceName = owner.Request.ServiceName });

        (await ReadParcelStatusAsync(parcels)).Should().Be("edited here");
        result.DataCommitted.Should().BeFalse();
        result.ErrorCode.Should().Be("import.publication_refused");
        featureReads.Should().Be(0);
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_RerunThatOmitsTheNamespaceOfItsService_IsRefusedAndKeepsTheRows()
    {
        await using var published = await PublishEditedParcelsAsync("maps");

        var result = await CreateService(
                published.Store, published.Request.TargetSchema!, false, handler: ParcelsSource(), tenantContext: ParcelsOwner())
            .ImportLayerAsync(published.Request with { OverwriteExisting = true, Target = null });

        (await ReadParcelStatusAsync(published)).Should().Be("edited here");
        result.DataCommitted.Should().BeFalse();
        result.ErrorCode.Should().Be("import.publication_refused");
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_PublishedTableReplacedFromAnEmptySource_IsRefusedAndKeepsTheRows()
    {
        await using var published = await PublishEditedParcelsAsync("maps");

        var result = await CreateService(
                published.Store, published.Request.TargetSchema!, false, handler: new EmptySourceHandler(ParcelsSource()), tenantContext: ParcelsOwner())
            .ImportLayerAsync(published.Request with { OverwriteExisting = true });

        (await ReadParcelStatusAsync(published)).Should().Be("edited here");
        result.DataCommitted.Should().BeFalse();
        result.ErrorCode.Should().Be("import.publication_refused");
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_RerunIntoItsNamespacedService_ReplacesTheRows()
    {
        await using var published = await PublishEditedParcelsAsync("maps");

        var result = await CreateService(
                published.Store, published.Request.TargetSchema!, false, handler: ParcelsSource(), tenantContext: ParcelsOwner())
            .ImportLayerAsync(published.Request with { OverwriteExisting = true });

        result.DataCommitted.Should().BeTrue(result.ErrorMessage);
        result.PublishedLayerId.Should().NotBeNull(string.Join("; ", result.Warnings));
        (await ReadParcelStatusAsync(published)).Should().Be("occupied");
    }

    private async Task CreateServiceWithSridAsync(string serviceName, int srid)
    {
        await using var command = fixture.DataSource.CreateCommand("INSERT INTO honua.services (service_name, srid) VALUES (@name, @srid)");
        command.Parameters.AddWithValue("name", serviceName);
        command.Parameters.AddWithValue("srid", srid);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class ImpossibleLatitudeHandler(HttpMessageHandler source) : DelegatingHandler(source)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            var payload = await response.Content.ReadAsStringAsync(cancellationToken);
            response.Content = new StringContent(
                payload.Replace("\"y\":21.3", "\"y\":121.3", StringComparison.Ordinal), System.Text.Encoding.UTF8, "application/json");
            return response;
        }
    }

    private sealed class EmptySourceHandler(HttpMessageHandler source) : DelegatingHandler(source)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            var payload = System.Text.Json.Nodes.JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!.AsObject();
            if (payload.ContainsKey("count"))
            {
                payload["count"] = 0;
            }

            if (payload.ContainsKey("features"))
            {
                payload["features"] = new System.Text.Json.Nodes.JsonArray();
            }

            response.Content = new StringContent(payload.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            return response;
        }
    }

    private sealed class CountingHandler(HttpMessageHandler source, Action onRequest) : DelegatingHandler(source)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onRequest();
            return base.SendAsync(request, cancellationToken);
        }
    }
}
