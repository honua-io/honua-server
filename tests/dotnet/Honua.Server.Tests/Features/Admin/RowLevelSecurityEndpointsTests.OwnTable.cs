// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class RowLevelSecurityEndpointsTests
{
    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Operation(Operations.Query)]
    [Endpoint("GET /odata/Features({layerId})")]
    public async Task ODataRead_TwoDatasetsWithOneNumber_ReturnsTheRowsOfTheAuthorizedOneUnderItsPolicy(bool listedFirst)
    {
        var table = $"odata_own_{Guid.NewGuid():N}";
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE TABLE public.{table} (id integer PRIMARY KEY, name text NOT NULL, category text NOT NULL, geom geometry(Point, 4326) NOT NULL);
            INSERT INTO public.{table} (id, name, category, geom) VALUES
                (1, 'own-visible', 'test', ST_SetSRID(ST_MakePoint(1, 1), 4326)),
                (2, 'own-filtered', 'sample', ST_SetSRID(ST_MakePoint(2, 2), 4326));
            """);
        using var admin = CreateAdminClient();
        Guid? policyId = null;
        try
        {
            _fixture.MutateV2Graph(graph => AddDatasetWithItsOwnTable(graph, table, listedFirst));
            policyId = await CreatePolicyAsync(admin, table);
            using var client = _fixture.CreateClient();
            client.DefaultRequestHeaders.Add(RlsClaimsTestAuthHandler.UserHeader, "restricted-user");
            client.DefaultRequestHeaders.Add(RlsClaimsTestAuthHandler.CategoryHeader, "test");

            var rows = await ReadODataCollisionAttributesAsync(client);

            rows.Should().ContainSingle().Which.GetProperty("name").GetString().Should().Be("own-visible");
        }
        finally
        {
            if (policyId.HasValue)
            {
                await admin.DeleteAsync($"/api/v1/admin/rls-policies/{policyId.Value}");
            }

            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    private static MetadataV2Graph AddDatasetWithItsOwnTable(MetadataV2Graph graph, string table, bool listedFirst)
    {
        var numbered = graph.StorageBindings.First(binding => binding.StorageLayerId == WebAppFixture.TestLayerId
            && graph.Resources.Any(resource => resource.Metadata.Id == binding.ResourceId && resource.Type == MetadataV2ObjectType.FeatureDataset));
        var layer = graph.Publications.First(layer => layer.ResourceId == numbered.ResourceId && layer.ServiceId == "svc-test");
        var dataset = graph.Resources.Single(resource => resource.Metadata.Id == numbered.ResourceId);
        var ownBinding = numbered with
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"bind-{table}", Name = $"bind-{table}" },
            ResourceId = $"res-{table}",
            StorageType = MetadataV2StorageType.RelationalTable,
            Options = new Dictionary<string, JsonElement>
            {
                ["schemaName"] = JsonSerializer.SerializeToElement("public"),
                ["tableName"] = JsonSerializer.SerializeToElement(table),
                ["primaryKeyColumn"] = JsonSerializer.SerializeToElement("id"),
                ["geometryColumn"] = JsonSerializer.SerializeToElement("geom"),
                ["sourceBacked"] = JsonSerializer.SerializeToElement(true),
            },
        };
        var ownDataset = dataset with
        {
            Metadata = new MetadataV2ObjectMetadata { Id = ownBinding.ResourceId, Name = table },
            StorageBindingIds = [ownBinding.Metadata.Id],
            PrimaryStorageBindingId = ownBinding.Metadata.Id,
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
            Temporal = null,
            Relationships = [],
            SchemaFields =
            [
                new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = false },
                new MetadataV2Field { Name = "category", Type = MetadataV2FieldType.String, Nullable = false },
                new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry, Nullable = false, SemanticRoles = ["geometry.primary"] },
            ],
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "geom",
            },
        };
        var ownLayer = layer with
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"pub-{table}", Name = table },
            ResourceId = ownDataset.Metadata.Id,
            StorageBindingId = ownBinding.Metadata.Id,
            LayerIndex = 55,
            ServiceLocalId = "55",
        };
        var closed = dataset with { AccessPolicy = new AccessPolicy { AllowedRoles = ["admin"] } };
        return graph with
        {
            Resources = [.. graph.Resources.Where(resource => resource.Metadata.Id != closed.Metadata.Id), closed, ownDataset],
            StorageBindings = listedFirst ? [ownBinding, .. graph.StorageBindings] : [.. graph.StorageBindings, ownBinding],
            Publications = [.. graph.Publications, ownLayer],
        };
    }
}
