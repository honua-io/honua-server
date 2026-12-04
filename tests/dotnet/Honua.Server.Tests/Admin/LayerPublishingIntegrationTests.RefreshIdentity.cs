// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task BackgroundImportRefresh_SameTableNameInAnotherSchema_LeavesThatSchemasLayerAlone()
    {
        var tableName = await ImportAndPublishAttributesAsync(TwoNamedPoints, ["id", "name", "pop"]);
        var physical = _importedTableName!;
        _importedTableSchema.Should().NotBe(OtherOperationalSchema);
        await CopyImportedTableIntoOtherSchemaAsync(physical);
        try
        {
            var other = await PublishLayerAsync(new PublishLayerRequest
            {
                Schema = OtherOperationalSchema,
                Table = physical,
                LayerName = "Same name, other schema",
                PrimaryKey = "id",
                Fields = ["id", "name", "pop"],
                ServiceName = _serviceName,
                Enabled = true
            });
            TrackPublishedLayer(other);
            (await GetManagedStoreRowCountAsync(other.StorageLayerId)).Should().Be(2);
            await _fixture.Postgres.ExecuteDdlUnderLockAsync(
                $"INSERT INTO \"{OtherOperationalSchema}\".\"{physical}\" (geometry, properties, name, pop) SELECT geometry, properties, 'added', 3 FROM \"{OtherOperationalSchema}\".\"{physical}\" LIMIT 1;");

            await ImportedSnapshotRefresher.RefreshAsync(
                new(_fixture.Services, error => throw error),
                ImportResult.CreateSuccess(tableName, SupportedFileFormat.GeoJson, 2, physicalTableName: physical, schema: _importedTableSchema),
                CancellationToken.None);

            (await GetManagedStoreRowCountAsync(other.StorageLayerId)).Should().Be(2,
                "a refresh for the imported dataset must not rebuild a same-named table's layer in another schema");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS \"{OtherOperationalSchema}\".\"{physical}\" CASCADE;");
        }
    }

    private const string OtherOperationalSchema = "public";

    private Task CopyImportedTableIntoOtherSchemaAsync(string physical)
        => _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE TABLE "{OtherOperationalSchema}"."{physical}" (LIKE "{_importedTableSchema}"."{physical}" INCLUDING ALL);
            INSERT INTO "{OtherOperationalSchema}"."{physical}" SELECT * FROM "{_importedTableSchema}"."{physical}";
            """);

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Import)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task AppendImport_ColumnNewInFile_LeavesLayerOnAnotherConnectionWithTheSameStorageIdUnchanged()
    {
        var tableName = await ImportAndPublishAttributesAsync(TwoNamedPoints, ["id", "name", "pop"]);
        var otherConnectionId = await CreateTransientSecureConnectionAsync(
            _fixture.Postgres.ConnectionString, $"same-id-{Guid.NewGuid():N}");
        string? otherResourceId = null;
        try
        {
            otherResourceId = AddBindingOnOtherConnectionWithSameStorageId(otherConnectionId);
            const string withZone = """
                {"type":"FeatureCollection","features":[
                  {"type":"Feature","geometry":{"type":"Point","coordinates":[-157.6,21.5]},"properties":{"name":"new-1","pop":3,"zone":"R-5"}}]}
                """;

            var appended = await UploadImportAsync(tableName, withZone, "next.geojson");

            appended.Success.Should().BeTrue(appended.ErrorMessage);
            using var metadata = await GetGeometryJsonAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}?f=json");
            metadata.RootElement.GetProperty("fields").EnumerateArray()
                .Select(field => field.GetProperty("name").GetString()).Should().Contain("zone");
            _fixture.GetCurrentV2GraphSnapshot().Graph.Resources.Single(resource => resource.Metadata.Id == otherResourceId)
                .SchemaFields.Select(field => field.Name).Should().NotContain("zone",
                    "a layer on another connection that happens to share the storage layer id reads a different table");
        }
        finally
        {
            _fixture.MutateV2Graph(graph => graph with
            {
                Resources = [.. graph.Resources.Where(resource => resource.Metadata.Id != otherResourceId)],
                StorageBindings = [.. graph.StorageBindings.Where(binding => binding.ResourceId != otherResourceId)]
            });
            await DeleteSecureConnectionAsync(otherConnectionId);
        }
    }

    private string AddBindingOnOtherConnectionWithSameStorageId(Guid otherConnectionId)
    {
        var otherResourceId = $"resource-other-{Guid.NewGuid():N}";
        _fixture.MutateV2Graph(graph =>
        {
            var binding = graph.StorageBindings.First(candidate => candidate.StorageLayerId == _layerId);
            var resource = graph.Resources.Single(candidate => candidate.Metadata.Id == binding.ResourceId);
            return graph with
            {
                Resources = [.. graph.Resources, resource with { Metadata = resource.Metadata with { Id = otherResourceId } }],
                StorageBindings =
                [
                    .. graph.StorageBindings,
                    binding with
                    {
                        Metadata = binding.Metadata with { Id = $"binding-{otherResourceId}" },
                        ResourceId = otherResourceId,
                        ConnectionId = otherConnectionId.ToString("D"),
                        Locator = $"elsewhere.{_importedTableName}",
                    }
                ]
            };
        });
        return otherResourceId;
    }
}
