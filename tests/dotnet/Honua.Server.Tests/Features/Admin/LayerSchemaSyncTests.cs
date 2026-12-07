// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using static Honua.Server.Tests.Features.Admin.LayerSettingsTestHost;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class LayerSchemaSyncTests
{
    [IntegrationTheory]
    [InlineData(ParcelsLayerId)]
    [InlineData(ManagedLayerId)]
    [Endpoint("POST /api/v1/admin/metadata/layers/{storageLayerId}/sync-schema")]
    public async Task SyncSchema_LayerWithoutRegisteredSourceConnection_AnswersConflictAndChangesNothing(int storageLayerId)
    {
        await using var fixture = await StartAsync(Graph());
        using var client = CreateAdminClient(fixture);
        var etag = fixture.GetCurrentV2GraphSnapshot().Etag;

        using var response = await client.PostAsync($"/api/v1/admin/metadata/layers/{storageLayerId}/sync-schema", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        fixture.GetCurrentV2GraphSnapshot().Etag.Should().Be(etag);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/metadata/layers/{storageLayerId}/sync-schema")]
    public async Task SyncSchema_UnknownLayer_AnswersNotFound()
    {
        await using var fixture = await StartAsync(Graph());
        using var client = CreateAdminClient(fixture);

        using var response = await client.PostAsync("/api/v1/admin/metadata/layers/9999/sync-schema", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [UnitTest]
    public void DescribeSchemaSync_NamesAddedRemovedAndReshapedFields_AndKeepsFieldSettings()
    {
        MetadataV2Field[] before =
        [
            new() { Name = "objectid", Type = MetadataV2FieldType.Integer },
            new() { Name = "parcel_name", Type = MetadataV2FieldType.String, Length = 100 },
            new() { Name = "legacy_notes", Type = MetadataV2FieldType.String },
        ];
        var synced = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = ParcelsResourceId, Name = "Parcels" },
            SchemaFields =
            [
                before[0],
                before[1] with { Length = 250 },
                new() { Name = "zoning_code", Type = MetadataV2FieldType.String },
            ],
        };
        LayerFieldConfiguration[] settings = [new("parcel_name", "Parcel Name", null, Hidden: false)];

        var response = AdminLayerFieldConfigurationEndpoints.DescribeSchemaSync(
            new SchemaSyncBaseline(ParcelsLayerId, before), new SyncedLayer(synced, []), settings);

        response.AddedFields.Should().Equal("zoning_code");
        response.RemovedFields.Should().Equal("legacy_notes");
        response.UpdatedFields.Should().Equal("parcel_name");
        response.UnpublishedSourceColumns.Should().BeEmpty();
        response.Fields.Single(field => field.Name == "parcel_name").Alias.Should().Be("Parcel Name");
    }

    [UnitTest]
    public void DescribeSchemaSync_SourceColumnRenamed_RemovesTheOldFieldAndNamesTheNewColumnAsUnpublished()
    {
        MetadataV2Field[] before =
        [
            new() { Name = "objectid", Type = MetadataV2FieldType.Integer },
            new() { Name = "status", Type = MetadataV2FieldType.String },
        ];
        var synced = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = ParcelsResourceId, Name = "Parcels" },
            SchemaFields = [before[0]],
        };

        var response = AdminLayerFieldConfigurationEndpoints.DescribeSchemaSync(
            new SchemaSyncBaseline(ParcelsLayerId, before), new SyncedLayer(synced, ["state"]), []);

        response.RemovedFields.Should().Equal("status");
        response.AddedFields.Should().BeEmpty();
        response.UnpublishedSourceColumns.Should().Equal("state");
    }
}
