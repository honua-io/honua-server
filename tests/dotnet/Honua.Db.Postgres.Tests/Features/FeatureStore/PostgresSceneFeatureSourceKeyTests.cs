// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Db.Postgres.Features.Scene;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

// Scene metadata carries the id a feature query returns for the same row.
public sealed partial class PostgresStorageMappedFeatureReaderEncodedFormatsIntegrationTests
{
    private const int SourceBackedLayer = 7;
    private const int DocumentStoreLayer = 8;

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task SceneStream_IntegerKey_CarriesTheIdAFeatureQueryReturns()
    {
        await _fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.features (
                objectid bigint PRIMARY KEY, layer_id integer, geometry geometry(Point, 4326), attributes jsonb);
            INSERT INTO {_schema}.features VALUES
                (1, {SourceBackedLayer}, ST_SetSRID(ST_MakePoint(1, 1), 4326), jsonb_build_object('id', 501)),
                (2, {SourceBackedLayer}, ST_SetSRID(ST_MakePoint(2, 2), 4326), jsonb_build_object()),
                (3, {DocumentStoreLayer}, ST_SetSRID(ST_MakePoint(3, 3), 4326), jsonb_build_object('gid', 701));
            """);

        var sourceBacked = await StreamSceneIdsAsync(new SceneSourceLayer(SceneResource("id"), SourceBackedLayer), "id");
        var documentStore = await StreamSceneIdsAsync(
            new SceneSourceLayer(SceneResource("gid"), DocumentStoreLayer) { StorageBinding = DocumentStoreBinding() },
            "gid");

        sourceBacked.Should().Equal(new Dictionary<long, long> { [1] = 501, [2] = 2 });
        documentStore.Should().Equal(new Dictionary<long, long> { [3] = 3 });
    }

    private async Task<Dictionary<long, long>> StreamSceneIdsAsync(SceneSourceLayer layer, string keyField)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { SearchPath = $"{_schema},public" }.ConnectionString;
        var source = new PostgresSceneFeatureSource(
            new FixtureConnectionProvider(connectionString),
            NullLogger<PostgresSceneFeatureSource>.Instance)
        {
            SchemaName = _schema,
        };
        var ids = new Dictionary<long, long>();
        await foreach (var feature in source.StreamAsync(layer, []))
        {
            ids[feature.Id] = Convert.ToInt64(feature.Attributes[keyField], CultureInfo.InvariantCulture);
        }

        return ids;
    }

    private static MetadataV2Object SceneResource(string keyField) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-scene-" + keyField, Name = "Scene" },
        Type = MetadataV2ObjectType.FeatureDataset,
        Spatial = new MetadataV2ObjectSpatial { SpatialReference = MetadataV2SpatialReference.Wgs84, PrimaryGeometryField = "geometry" },
        SchemaFields = [new() { Name = keyField, Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] }],
    };

    private static MetadataV2StorageBinding DocumentStoreBinding() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "binding-scene", Name = "Scene" },
        StorageType = MetadataV2StorageType.RelationalTable,
        StorageLayerId = DocumentStoreLayer,
        Options = new Dictionary<string, JsonElement>
        {
            ["attributesColumn"] = JsonSerializer.SerializeToElement("attributes"),
            ["primaryKeyColumn"] = JsonSerializer.SerializeToElement("objectid"),
        },
    };
}
