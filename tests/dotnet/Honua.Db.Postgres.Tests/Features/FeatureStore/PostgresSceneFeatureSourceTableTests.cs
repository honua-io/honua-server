// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Scene;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

// A layer published from a customer's table generates a scene from that table, not from the publish-time copy.
public sealed partial class PostgresStorageMappedFeatureReaderEncodedFormatsIntegrationTests
{
    private const int TowerLayer = 21;

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task SceneStream_SourceTableChangedAfterPublish_ReadsTheCurrentRows()
    {
        await CreateTowerTablesAsync();

        var features = await StreamTowersAsync(TowerRouter());

        features.Select(feature => feature.Id).Should().Equal(1, 3);
        features[0].Attributes["height"].Should().Be(25.5);
        features[0].Geometry.Vertices.Should().ContainSingle();
        var vertex = features[0].Geometry.Vertices[0];
        vertex.Longitude.Should().BeApproximately(-122.0, 1e-9);
        vertex.Latitude.Should().BeApproximately(37.0, 1e-9);
        vertex.Height.Should().Be(12.0);
        features[1].Attributes["height"].Should().BeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task SceneStream_SourceTableWithoutAReader_IsRefused()
    {
        await CreateTowerTablesAsync();

        var act = () => StreamTowersAsync(router: null);

        (await act.Should().ThrowAsync<ValidationException>())
            .Which.Message.Should().StartWith(SceneGenerationErrorCodes.SourceTableUnreadable);
    }

    private Task CreateTowerTablesAsync() => _fixture.ExecuteAsync($"""
        CREATE TABLE {_schema}.features (
            objectid bigint PRIMARY KEY, layer_id integer, geometry geometry(PointZ, 4326), attributes jsonb);
        INSERT INTO {_schema}.features VALUES
            (1, {TowerLayer}, ST_SetSRID(ST_MakePoint(-122, 37, 12), 4326), jsonb_build_object('height', 10)),
            (2, {TowerLayer}, ST_SetSRID(ST_MakePoint(-121, 37, 12), 4326), jsonb_build_object('height', 20));
        CREATE TABLE {_schema}.towers (objectid bigint PRIMARY KEY, height double precision, geometry geometry(PointZ, 3857));
        INSERT INTO {_schema}.towers VALUES
            (1, 25.5, ST_Transform(ST_SetSRID(ST_MakePoint(-122, 37, 12), 4326), 3857)),
            (3, NULL, ST_Transform(ST_SetSRID(ST_MakePoint(-120, 37, 12), 4326), 3857));
        """);

    private async Task<List<SceneFeature>> StreamTowersAsync(FeatureProviderQueryRouter? router)
    {
        var snapshot = TowerSnapshot();
        var resource = snapshot.Graph.Resources[0];
        var source = new PostgresSceneFeatureSource(
            new FixtureConnectionProvider(_fixture.ConnectionString),
            NullLogger<PostgresSceneFeatureSource>.Instance)
        {
            SchemaName = _schema,
            Router = router,
        };
        var layer = new SceneSourceLayer(resource, TowerLayer)
        {
            StorageBinding = snapshot.Graph.StorageBindings[0],
            Snapshot = snapshot,
        };
        var features = new List<SceneFeature>();
        await foreach (var feature in source.StreamAsync(layer, []))
        {
            features.Add(feature);
        }

        return features;
    }

    private FeatureProviderQueryRouter TowerRouter()
    {
        var connections = new FixtureConnectionProvider(_fixture.ConnectionString);
        var pool = new DefaultObjectPoolProvider().Create(new DictionaryPooledObjectPolicy());
        var provider = Substitute.For<IFeatureDataProvider, IBindableFeatureDataProvider>();
        provider.ProviderName.Returns(DataProviderNames.Postgis);
        provider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(Arg.Any<FeatureProviderBinding>()).Returns(call =>
        {
            var binding = call.Arg<FeatureProviderBinding>();
            return new PostgresStorageMappedFeatureReader(
                connections, pool, binding.Resource, binding.StorageMapping, null, null);
        });
        return new FeatureProviderQueryRouter(
            Substitute.For<ISecureConnectionRegistry>(),
            new FeatureDataProviderRegistry([provider]),
            DataProviderNames.Postgis);
    }

    private MetadataV2GraphSnapshot TowerSnapshot() => new(
        new MetadataV2Graph
        {
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new() { Id = "towers", Name = "Towers" },
                    Type = MetadataV2ObjectType.FeatureDataset,
                    StorageBindingIds = ["binding-towers"],
                    Spatial = new()
                    {
                        SpatialReference = new() { Srid = 3857, Crs = "EPSG:3857" },
                        GeometryType = MetadataV2GeometryType.Point,
                        PrimaryGeometryField = "geometry",
                    },
                    SchemaFields =
                    [
                        new() { Name = "objectid", Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] },
                        new() { Name = "height", Type = MetadataV2FieldType.Double },
                        new() { Name = "geometry", Type = MetadataV2FieldType.Geometry },
                    ],
                },
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new() { Id = "binding-towers" },
                    ResourceId = "towers",
                    StorageType = MetadataV2StorageType.RelationalTable,
                    StorageLayerId = TowerLayer,
                    Locator = _schema + ".towers",
                    Options = new Dictionary<string, JsonElement>
                    {
                        ["sourceBacked"] = JsonSerializer.SerializeToElement(true),
                        ["geometryColumn"] = JsonSerializer.SerializeToElement("geometry"),
                    },
                },
            ],
            Services = [new MetadataV2Service { Metadata = new() { Id = "service" } }],
            Publications =
            [
                new MetadataV2Layer
                {
                    Metadata = new() { Id = "publication-towers" },
                    ResourceId = "towers",
                    ServiceId = "service",
                    StorageBindingId = "binding-towers",
                    Identifier = new() { Value = TowerLayer.ToString(CultureInfo.InvariantCulture), IsNumeric = true },
                },
            ],
        },
        "test",
        DateTimeOffset.UtcNow);
}
