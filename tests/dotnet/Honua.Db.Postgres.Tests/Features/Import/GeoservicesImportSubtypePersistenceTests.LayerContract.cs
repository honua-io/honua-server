// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoservicesImportSubtypePersistenceTests
{
    private const string LayerPathEnding = "/FeatureServer/0";

    public static TheoryData<string> EitherPublication => ["republished", "import only"];

    [IntegrationTheory]
    [MemberData(nameof(EitherPublication))]
    public async Task ImportLayerAsync_ReplacementRepeatsTheKeyOfThePublishedLayer_KeepsTheRows(string publication)
    {
        await using var published = await PublishEditedParcelsAsync();
        await IdentifyParcelsByAsync(published, "buildingtype");
        using var source = new EditedSourceHandler(ParcelsSource(), RepeatTheFirstParcel);

        var result = await CreateService(published.Store, published.Request.TargetSchema!, false, handler: source)
            .ImportLayerAsync(published.Request with { OverwriteExisting = true, AutoPublish = publication == "republished" });

        (await ReadParcelStatusAsync(published)).Should().Be("edited here");
        result.DataCommitted.Should().BeFalse();
        result.ErrorCode.Should().Be("import.publication_refused");
        result.ErrorMessage.Should().Contain("Key column 'buildingtype' repeats or is null");
    }

    [IntegrationTheory]
    [MemberData(nameof(EitherPublication))]
    public async Task ImportLayerAsync_ReplacementInAnotherCoordinateSystem_KeepsTheRows(string publication)
    {
        await using var published = await PublishEditedParcelsAsync();

        var result = await CreateService(published.Store, published.Request.TargetSchema!, false, handler: ParcelsSource())
            .ImportLayerAsync(published.Request with { OverwriteExisting = true, AutoPublish = publication == "republished", TargetSrid = 3857 });

        (await ReadParcelStatusAsync(published)).Should().Be("edited here");
        result.DataCommitted.Should().BeFalse();
        result.ErrorCode.Should().Be("import.publication_refused");
        result.ErrorMessage.Should().Contain("coordinate system changes from EPSG:4326 to EPSG:3857");
    }

    [IntegrationTheory]
    [MemberData(nameof(EitherPublication))]
    public async Task ImportLayerAsync_ReplacementWithoutGeometry_KeepsTheRows(string publication)
    {
        await using var published = await PublishEditedParcelsAsync();
        using var source = new EditedSourceHandler(ParcelsSource(), (_, response) =>
        {
            response.Remove("geometryType");
            foreach (var feature in Features(response))
            {
                feature!.AsObject().Remove("geometry");
            }
        });

        var result = await CreateService(published.Store, published.Request.TargetSchema!, false, handler: source)
            .ImportLayerAsync(published.Request with { OverwriteExisting = true, AutoPublish = publication == "republished" });

        (await ReadParcelStatusAsync(published)).Should().Be("edited here");
        result.DataCommitted.Should().BeFalse();
        result.ErrorCode.Should().Be("import.publication_refused");
    }

    [IntegrationTheory]
    [MemberData(nameof(EitherPublication))]
    public async Task ImportLayerAsync_LayerReadsAnotherGeometryColumn_KeepsTheRows(string publication)
    {
        await using var published = await PublishEditedParcelsAsync();
        await fixture.ApplyGlobalSeedSqlAsync($"""
            ALTER TABLE "{published.Request.TargetSchema}".existing_parcels RENAME COLUMN geom TO shape;
            UPDATE honua.layers SET geometry_column = 'shape'
            WHERE table_schema = '{published.Request.TargetSchema}' AND table_name = 'existing_parcels';
            """);

        var result = await CreateService(published.Store, published.Request.TargetSchema!, false, handler: ParcelsSource())
            .ImportLayerAsync(published.Request with { OverwriteExisting = true, AutoPublish = publication == "republished" });

        (await ReadParcelStatusAsync(published)).Should().Be("edited here");
        result.DataCommitted.Should().BeFalse();
        result.ErrorCode.Should().Be("import.publication_refused");
        result.ErrorMessage.Should().Contain("reads its geometry from column 'shape'");
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_GlobalIdFieldThatHoldsNoGuids_IsPublishedAsAnOrdinaryField()
    {
        await using var parcels = await ImportUnpublishedParcelsAsync();
        var serviceName = $"text_global_id_{Guid.NewGuid():N}";
        using var source = new EditedSourceHandler(ParcelsSource(), (path, response) =>
        {
            if (path.EndsWith(LayerPathEnding, StringComparison.Ordinal))
            {
                response["globalIdField"] = "status";
            }
        });
        try
        {
            var result = await CreateService(parcels.Store, parcels.Request.TargetSchema!, false, handler: source)
                .ImportLayerAsync(parcels.Request with { AutoPublish = true, OverwriteExisting = true, ServiceName = serviceName });

            result.PublishedLayerId.Should().NotBeNull($"{result.ErrorMessage} {string.Join("; ", result.Warnings)}");
            result.Warnings.Should().Contain(warning => warning.Contains("'status' as its global ID field"));
        }
        finally
        {
            await CleanupCatalogAsync(serviceName);
        }
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_ReplacementThatDoesNotPublish_RefreshesTheLayerAlreadyPublished()
    {
        await using var published = await PublishEditedParcelsAsync();
        using var source = new EditedSourceHandler(ParcelsSource(), (_, response) =>
        {
            foreach (var feature in Features(response))
            {
                feature!["attributes"]!["status"] = "vacant";
            }
        });

        var result = await CreateService(published.Store, published.Request.TargetSchema!, false, handler: source)
            .ImportLayerAsync(published.Request with { OverwriteExisting = true, AutoPublish = false });

        result.DataCommitted.Should().BeTrue(result.ErrorMessage);
        (await ReadParcelStatusAsync(published)).Should().Be("vacant");
        (await ReadServedStatusAsync(published)).Should().Be("vacant");
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_SourceBecamePolygonsAndWasRepublished_CanBeReplacedWithoutPublishing()
    {
        await using var published = await PublishEditedParcelsAsync();
        using var source = new EditedSourceHandler(ParcelsSource(), (_, response) =>
        {
            if (response.ContainsKey("geometryType"))
            {
                response["geometryType"] = "esriGeometryPolygon";
            }

            foreach (var feature in Features(response))
            {
                feature!["geometry"] = JsonNode.Parse("""{ "rings": [[[-157.2, 21.2], [-157.2, 21.4], [-157.0, 21.4], [-157.2, 21.2]]] }""");
            }
        });
        var importer = CreateService(published.Store, published.Request.TargetSchema!, false, handler: source);

        var republished = await importer.ImportLayerAsync(published.Request with { OverwriteExisting = true });
        var replaced = await importer.ImportLayerAsync(published.Request with { OverwriteExisting = true, AutoPublish = false });

        republished.PublishedLayerId.Should().NotBeNull($"{republished.ErrorMessage} {string.Join("; ", republished.Warnings)}");
        replaced.DataCommitted.Should().BeTrue(replaced.ErrorMessage);
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_CancelledWhileTheLayersAreRefreshed_ServesTheNewRows()
    {
        await using var published = await PublishEditedParcelsAsync();
        using var source = ParcelsSource();
        using var cancellation = new CancellationTokenSource();
        using var observer = new DatabaseCommandObserver(command =>
        {
            if (command.Contains("DELETE FROM", StringComparison.Ordinal) && command.Contains("features", StringComparison.Ordinal))
            {
                cancellation.Cancel();
            }
        });

        var result = await CreateService(published.Store, published.Request.TargetSchema!, false, handler: source)
            .ImportLayerAsync(published.Request with { OverwriteExisting = true, AutoPublish = false }, cancellationToken: cancellation.Token);

        cancellation.IsCancellationRequested.Should().BeTrue();
        result.DataCommitted.Should().BeTrue();
        (await ReadServedStatusAsync(published)).Should().Be(await ReadParcelStatusAsync(published)).And.NotBe("edited here");
    }

    [IntegrationTest]
    public async Task RecoverCommittedImportAsync_LayersWereNotRefreshed_RefreshesThem()
    {
        await using var published = await PublishEditedParcelsAsync();
        var request = published.Request with { OverwriteExisting = true, AutoPublish = false, JobId = Guid.NewGuid().ToString("N") };
        using var source = ParcelsSource();
        var importer = CreateService(published.Store, request.TargetSchema!, false, handler: source);
        (await importer.ImportLayerAsync(request)).DataCommitted.Should().BeTrue();
        await using var edit = fixture.DataSource.CreateCommand($"UPDATE \"{request.TargetSchema}\".existing_parcels SET status = 'not refreshed'");
        await edit.ExecuteNonQueryAsync();

        var recovered = await importer.RecoverCommittedImportAsync(request);

        recovered!.DataCommitted.Should().BeTrue();
        (await ReadServedStatusAsync(published)).Should().Be("not refreshed");
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_ReplacementThatDoesNotPublishDropsAServedField_KeepsTheRows()
    {
        await using var published = await PublishEditedParcelsAsync();
        using var source = new EditedSourceHandler(ParcelsSource(), (_, response) =>
        {
            if (response["fields"] is JsonArray fields)
            {
                fields.Remove(fields.Single(field => (string?)field!["name"] == "status"));
            }
        });

        var result = await CreateService(published.Store, published.Request.TargetSchema!, false, handler: source)
            .ImportLayerAsync(published.Request with { OverwriteExisting = true, AutoPublish = false });

        (await ReadParcelStatusAsync(published)).Should().Be("edited here");
        result.DataCommitted.Should().BeFalse();
        result.ErrorCode.Should().Be("import.publication_refused");
        result.ErrorMessage.Should().Contain("field 'status' is missing");
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_ReplacementThatDoesNotPublish_NeedsTheTenantOfThePublishedLayer()
    {
        await using var published = await PublishEditedParcelsAsync("maps");
        var request = published.Request with { OverwriteExisting = true, AutoPublish = false, Target = null };
        var schema = request.TargetSchema!;

        var withoutTenant = await CreateService(published.Store, schema, false, handler: ParcelsSource()).ImportLayerAsync(request);

        (await ReadParcelStatusAsync(published)).Should().Be("edited here");
        withoutTenant.ErrorCode.Should().Be("import.publication_refused");

        var owner = await CreateService(published.Store, schema, false, handler: ParcelsSource(), tenantContext: ParcelsOwner())
            .ImportLayerAsync(request);

        owner.Success.Should().BeTrue(owner.ErrorMessage);
        (await ReadServedStatusAsync(published)).Should().Be(await ReadParcelStatusAsync(published)).And.NotBe("edited here");
    }

    private static JsonArray Features(JsonObject response) => response["features"] as JsonArray ?? [];

    private static void RepeatTheFirstParcel(string path, JsonObject response)
    {
        if (response.ContainsKey("count"))
        {
            response["count"] = 2;
        }

        if (Features(response) is { Count: > 0 } features)
        {
            var second = features[0]!.DeepClone();
            second["attributes"]!["OBJECTID"] = 2;
            features.Add(second);
        }
    }

    private async Task IdentifyParcelsByAsync(PublishedParcels published, string keyColumn)
    {
        await using var update = fixture.DataSource.CreateCommand(
            "UPDATE honua.layers SET primary_key_column = @key WHERE table_schema = @schema AND table_name = 'existing_parcels'");
        update.Parameters.AddWithValue("key", keyColumn);
        update.Parameters.AddWithValue("schema", published.Request.TargetSchema!);
        (await update.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private async Task<object?> ReadServedStatusAsync(PublishedParcels published)
    {
        await using var read = fixture.DataSource.CreateCommand("""
            SELECT feature.attributes ->> 'status'
            FROM honua.features feature
            INNER JOIN honua.layers layer ON layer.layer_id = feature.layer_id
            WHERE layer.table_schema = @schema AND layer.table_name = 'existing_parcels'
            """);
        read.Parameters.AddWithValue("schema", published.Request.TargetSchema!);
        return await read.ExecuteScalarAsync();
    }

    private sealed class EditedSourceHandler(HttpMessageHandler source, Action<string, JsonObject> edit) : DelegatingHandler(source)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!.AsObject();
            edit(request.RequestUri!.AbsolutePath, body);
            response.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            return response;
        }
    }
}
