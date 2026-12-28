// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Exports;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.TestInfrastructure)]
public sealed class ExportViewSnapshotFenceTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    [IntegrationTest]
    public async Task ViewSnapshotFence_AttributeEditWithSameKeysAndExtent_IsDetected()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var baseTable = $"export_vbase_{suffix}";
        var viewName = $"export_view_{suffix}";
        const int layerIndex = 78;
        try
        {
            await CreateAndRegisterViewAsync(baseTable, viewName, layerIndex);
            using var scope = fixture.Services.CreateScope();
            var graphProvider = new TestMetadataV2GraphProvider(fixture.GetCurrentV2GraphSnapshot().Graph);
            var opened = await ExportLayerSource.OpenAsync(
                graphProvider, scope.ServiceProvider, WebAppFixture.TestServiceId, layerIndex, CancellationToken.None);

            (await opened.IsUnchangedAsync(graphProvider, CancellationToken.None)).Should().BeTrue();
            await fixture.Postgres.ExecuteDdlUnderLockAsync($"UPDATE public.{baseTable} SET name = 'alpha-edited' WHERE id = 1;");
            (await opened.IsUnchangedAsync(graphProvider, CancellationToken.None)).Should().BeFalse();
        }
        finally
        {
            await fixture.Postgres.ExecuteDdlUnderLockAsync(
                $"DROP VIEW IF EXISTS public.{viewName}; DROP TABLE IF EXISTS public.{baseTable};");
        }
    }

    private async Task CreateAndRegisterViewAsync(string baseTable, string viewName, int layerIndex)
    {
        await fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE TABLE public.{baseTable} (id integer PRIMARY KEY, name text NOT NULL, geom geometry(Polygon, 4326) NOT NULL);
            INSERT INTO public.{baseTable} (id, name, geom) VALUES
                (1, 'alpha', ST_GeomFromText('POLYGON((-122 36, -120 36, -120 38, -122 38, -122 36))', 4326)),
                (2, 'bravo', ST_GeomFromText('POLYGON((-120 36, -118 36, -118 38, -120 38, -120 36))', 4326));
            CREATE VIEW public.{viewName} AS SELECT id, name, geom FROM public.{baseTable};
            """);

        var service = fixture.GetCurrentV2GraphSnapshot().FindService(WebAppFixture.TestServiceId)!;
        var resource = BuildResource(viewName);
        var binding = BuildBinding(resource.Metadata.Id, viewName);
        var publication = BuildPublication(service.Metadata.Id, binding, layerIndex);
        fixture.MutateV2Graph(graph => graph with
        {
            Resources = [.. graph.Resources, resource],
            StorageBindings = [.. graph.StorageBindings, binding],
            Publications = [.. graph.Publications, publication],
        });
    }

    private static MetadataV2Object BuildResource(string viewName) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = $"res-{viewName}", Name = viewName, Title = "View Parcels" },
        Type = MetadataV2ObjectType.FeatureDataset,
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        StorageBindingIds = [$"bind-{viewName}"],
        SchemaFields =
        [
            new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = false },
            new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry, Nullable = false, SemanticRoles = ["geometry.primary"] },
        ],
        Spatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            GeometryType = MetadataV2GeometryType.Polygon,
            PrimaryGeometryField = "geom",
        },
    };

    private static MetadataV2StorageBinding BuildBinding(string resourceId, string viewName) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = $"bind-{viewName}", Name = $"bind-{viewName}" },
        ResourceId = resourceId,
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        StorageType = MetadataV2StorageType.RelationalTable,
        StorageLayerId = 7801,
        Options = new Dictionary<string, JsonElement>
        {
            ["schemaName"] = JsonSerializer.SerializeToElement("public"),
            ["tableName"] = JsonSerializer.SerializeToElement(viewName),
            ["primaryKeyColumn"] = JsonSerializer.SerializeToElement("id"),
            ["geometryColumn"] = JsonSerializer.SerializeToElement("geom"),
            ["sourceBacked"] = JsonSerializer.SerializeToElement(true),
        },
    };

    private static MetadataV2Layer BuildPublication(string serviceId, MetadataV2StorageBinding binding, int layerIndex) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = $"pub-{binding.Metadata.Name}", Name = binding.Metadata.Name },
        ServiceId = serviceId,
        ResourceId = binding.ResourceId,
        StorageBindingId = binding.Metadata.Id,
        LayerIndex = layerIndex,
        Identifier = new MetadataV2LayerIdentifier { Value = layerIndex.ToString(CultureInfo.InvariantCulture), IsNumeric = true },
        IsPrimary = true,
    };
}
