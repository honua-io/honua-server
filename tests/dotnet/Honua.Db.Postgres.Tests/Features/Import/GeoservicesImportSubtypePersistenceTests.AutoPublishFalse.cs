// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Db.Postgres.Features.FileImport;
using Honua.Db.Postgres.Features.Migration;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoservicesImportSubtypePersistenceTests
{
    [IntegrationTest]
    public async Task ImportLayerAsync_ReplaceWithAutoPublishFalse_UpdatesPublishedFieldsExtentAndAttachmentLinks()
    {
        await using var published = await PublishEditedParcelsAsync();
        var layerId = await ReadPublishedLayerIdAsync(published.Request);
        var remaps = new List<(int LayerId, string ImportSource, Dictionary<long, long> ObjectIds)>();
        var attachmentStore = CreateRecordingAttachmentStore(remaps);
        using var source = new EditedSourceHandler(ParcelsSource(), AddZoneShiftExtentAndRenumber);

        var result = await CreateService(
                published.Store,
                published.Request.TargetSchema!,
                false,
                handler: source,
                attachmentStore: attachmentStore)
            .ImportLayerAsync(published.Request with { OverwriteExisting = true, AutoPublish = false });

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.DataCommitted.Should().BeTrue();
        (await ReadPublishedFieldNamesAsync(layerId)).Should().Contain("zone");
        (await ReadServedZoneAsync(layerId)).Should().Be("residential");
        (await ReadLayerExtentMinXAsync(layerId)).Should().BeApproximately(-120.5, 0.01);
        var updatedGraph = await published.Store.GetCurrentAsync();
        updatedGraph.Graph.Resources.Single(r => r.SchemaFields.Any(f => f.Name == "buildingtype"))
            .SchemaFields.Should().Contain(f => f.Name == "zone");
        remaps.Should().ContainSingle(remap => remap.LayerId == layerId && remap.ObjectIds.ContainsKey(101))
            .Which.ImportSource.Should().Be(GeoservicesLayerPublicationService.ComputeAttachmentImportSource(published.Request));
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_ReplaceTableWithoutGeometryWithAutoPublishFalse_UpdatesPublishedFieldsAndAttachmentLinks()
    {
        await using var rows = await ImportAttributeRowsAsync();
        var remaps = new List<(int LayerId, string ImportSource, Dictionary<long, long> ObjectIds)>();

        await ReplaceAttributeRowsAsync(rows, AddZone, CreateRecordingAttachmentStore(remaps));

        (await ReadPublishedFieldNamesAsync(rows.LayerId)).Should().Contain("zone");
        (await ReadServedZoneAsync(rows.LayerId)).Should().Be("residential");
        remaps.Should().ContainSingle(remap => remap.LayerId == rows.LayerId);
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_ReplacementAddsGeometryToATableWithoutIt_DoesNotPublishTheGeometryAsAField()
    {
        await using var rows = await ImportAttributeRowsAsync();

        await ReplaceAttributeRowsAsync(rows, AddZoneAndGeometry, CreateRecordingAttachmentStore([]));

        (await ReadPublishedFieldNamesAsync(rows.LayerId)).Should().Contain("zone").And.NotContain("geom");
        (await ReadColumnCommentAsync(rows.Request, "geom")).Should().NotStartWith(ImportAddedColumns.Marker);
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_ReplacedAgainAfterTheRefreshFailed_StillPublishesTheNewField()
    {
        await using var rows = await ImportAttributeRowsAsync();
        await fixture.ExecuteAsync($"""
            ALTER TABLE "{rows.Request.TargetSchema}"."{rows.Request.TableName}" ADD COLUMN zone text;
            COMMENT ON COLUMN "{rows.Request.TargetSchema}"."{rows.Request.TableName}".zone IS '{ImportAddedColumns.Marker}';
            """);

        await ReplaceAttributeRowsAsync(rows, AddZone, CreateRecordingAttachmentStore([]));

        (await ReadPublishedFieldNamesAsync(rows.LayerId)).Should().Contain("zone");
        (await ReadServedZoneAsync(rows.LayerId)).Should().Be("residential");
    }

    private sealed record AttributeRows(PublishedParcels Parcels, GeoservicesImportRequest Request, int LayerId) : IAsyncDisposable
    {
        public required Func<Task> CleanUpAsync { get; init; }

        public async ValueTask DisposeAsync()
        {
            await CleanUpAsync();
            await Parcels.DisposeAsync();
        }
    }

    private async Task<AttributeRows> ImportAttributeRowsAsync()
    {
        var parcels = await ImportUnpublishedParcelsAsync();
        var serviceName = $"attributes_{Guid.NewGuid():N}";
        var request = parcels.Request with { TableName = "attribute_rows", AutoPublish = true, ServiceName = serviceName };
        var imported = await CreateService(parcels.Store, request.TargetSchema!, false, handler: AttributeRowsSource())
            .ImportLayerAsync(request);
        imported.Success.Should().BeTrue(imported.ErrorMessage);
        return new(parcels, request, await ReadPublishedLayerIdAsync(request)) { CleanUpAsync = () => CleanupCatalogAsync(serviceName) };
    }

    private async Task ReplaceAttributeRowsAsync(
        AttributeRows rows, Action<string, JsonObject> editSource, IAttachmentStore attachments)
    {
        using var edited = new EditedSourceHandler(AttributeRowsSource(), editSource);
        var replaced = await CreateService(
                rows.Parcels.Store, rows.Request.TargetSchema!, false, handler: edited, attachmentStore: attachments)
            .ImportLayerAsync(rows.Request with { OverwriteExisting = true, AutoPublish = false });
        replaced.Success.Should().BeTrue(replaced.ErrorMessage);
    }

    private async Task<string> ReadColumnCommentAsync(GeoservicesImportRequest request, string column)
    {
        await using var command = fixture.DataSource.CreateCommand("""
            SELECT COALESCE(col_description(attrelid, attnum), '') FROM pg_catalog.pg_attribute
            WHERE attrelid = format('%I.%I', @schema, @table)::regclass AND attname = @column
            """);
        command.Parameters.AddWithValue("schema", request.TargetSchema!);
        command.Parameters.AddWithValue("table", request.TableName);
        command.Parameters.AddWithValue("column", column);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static SubtypeFeatureServerHandler AttributeRowsSource() => new(false, false, false, true, false, ReplacedServicePath);

    private static void AddZone(string _, JsonObject response)
    {
        if (response["fields"] is JsonArray fields)
        {
            fields.Add(new JsonObject { ["name"] = "zone", ["type"] = "esriFieldTypeString", ["nullable"] = true });
        }

        foreach (var feature in Features(response))
        {
            feature!["attributes"]!["zone"] = "residential";
        }
    }

    private static void AddZoneAndGeometry(string path, JsonObject response)
    {
        AddZone(path, response);
        if (response.ContainsKey("fields"))
        {
            response["type"] = "Feature Layer";
            response["geometryType"] = "esriGeometryPoint";
        }

        foreach (var feature in Features(response))
        {
            response["spatialReference"] = new JsonObject { ["wkid"] = 4326 };
            feature!["geometry"] = JsonNode.Parse("""{ "x": -157.1, "y": 21.3 }""");
        }
    }

    private static IAttachmentStore CreateRecordingAttachmentStore(List<(int LayerId, string ImportSource, Dictionary<long, long> ObjectIds)> remaps)
    {
        var store = Substitute.For<IAttachmentStore, IImportedAttachmentStore>();
        ((IImportedAttachmentStore)store)
            .RemapImportedAttachmentsAsync(Arg.Any<ImportedAttachmentRemap>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var remap = call.ArgAt<ImportedAttachmentRemap>(0);
                remaps.Add((remap.LayerId, remap.ImportSource, new Dictionary<long, long>(remap.SourceObjectIds)));
                return Task.CompletedTask;
            });
        return store;
    }

    private static void AddZoneShiftExtentAndRenumber(string path, JsonObject response)
    {
        AddZone(path, response);
        foreach (var feature in Features(response))
        {
            var attrs = feature!["attributes"]!.AsObject();
            attrs["OBJECTID"] = 101;
            attrs["status"] = "vacant";
            feature["geometry"] = JsonNode.Parse("""{ "x": -120.5, "y": 38.5 }""");
        }
    }

    private async Task<int> ReadPublishedLayerIdAsync(GeoservicesImportRequest request)
    {
        await using var command = fixture.DataSource.CreateCommand("""
            SELECT layer_id FROM honua.layers
            WHERE table_schema = @schema AND table_name = @table
            LIMIT 1
            """);
        command.Parameters.AddWithValue("schema", request.TargetSchema!);
        command.Parameters.AddWithValue("table", request.TableName);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private async Task<List<string>> ReadPublishedFieldNamesAsync(int layerId)
    {
        var names = new List<string>();
        await using var command = fixture.DataSource.CreateCommand(
            "SELECT field_name FROM honua.layer_fields WHERE layer_id = @layerId");
        command.Parameters.AddWithValue("layerId", layerId);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private async Task<string?> ReadServedZoneAsync(int layerId)
    {
        await using var command = fixture.DataSource.CreateCommand(
            "SELECT attributes->>'zone' FROM honua.features WHERE layer_id = @layerId LIMIT 1");
        command.Parameters.AddWithValue("layerId", layerId);
        return (string?)await command.ExecuteScalarAsync();
    }

    private async Task<double> ReadLayerExtentMinXAsync(int layerId)
    {
        await using var command = fixture.DataSource.CreateCommand(
            "SELECT ST_XMin(extent)::double precision FROM honua.layers WHERE layer_id = @layerId");
        command.Parameters.AddWithValue("layerId", layerId);
        return (double)(await command.ExecuteScalarAsync())!;
    }
}
