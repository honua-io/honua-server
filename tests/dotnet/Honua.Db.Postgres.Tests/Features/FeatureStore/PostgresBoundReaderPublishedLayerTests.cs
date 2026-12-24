// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Queries.Filters;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Formats;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

// The reader comes from the registered feature store, bound to a source table whose published layer has a filter.
[Collection("Database")]
public sealed class PostgresBoundReaderPublishedLayerTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const int LayerId = 1;
    private const long PublishedId = 1;
    private const long OtherId = 2;
    private string _schema = null!;

    public async Task InitializeAsync()
    {
        _schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresBoundReaderPublishedLayerTests));
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.source_points (id bigint PRIMARY KEY, name text, geom geometry(Point, 4326));
            INSERT INTO {{_schema}}.source_points VALUES
                ({{PublishedId}}, 'published', ST_SetSRID(ST_MakePoint(-122, 37), 4326)),
                ({{OtherId}}, 'other', ST_SetSRID(ST_MakePoint(-60, 37), 4326));
            """);
    }

    public Task DisposeAsync() => fixture.DropSchemaAsync(_schema);

    [IntegrationTheory]
    [InlineData("query", "1")]
    [InlineData("page", "1")]
    [InlineData("stream", "1")]
    [InlineData("object-ids", "1")]
    [InlineData("count", "1")]
    [InlineData("get", "")]
    [InlineData("extent", "-122")]
    [InlineData("tile", "1")]
    public async Task BoundReader_LayerNamed_ReadsTheRowsOfThatLayer(string operation, string expected)
    {
        var graph = PublishWith("name = 'published'");

        var read = await RunBoundReaderAsync(
            new ReadServices(new TestMetadataV2GraphProvider(graph), Rows: null),
            async reader =>
            {
                using var scope = LayerDefinitionFilterScope.Push(graph.Publications[0]);
                return await ReadAsync(reader, operation);
            });

        read.Should().Be(expected);
    }

    [IntegrationTheory]
    [InlineData("query")]
    [InlineData("page")]
    [InlineData("stream")]
    [InlineData("object-ids")]
    [InlineData("count")]
    [InlineData("get")]
    [InlineData("extent")]
    [InlineData("tile")]
    public async Task BoundReader_NoLayerNamedAndTheLayersDiffer_RefusesTheRead(string operation)
    {
        var provider = new TestMetadataV2GraphProvider(PublishWithAndWithout("name = 'published'"));

        var read = () => RunBoundReaderAsync(new ReadServices(provider, Rows: null), reader => ReadAsync(reader, operation));

        await read.Should().ThrowAsync<PublishedLayerNotNamedException>();
    }

    [IntegrationTheory]
    [InlineData("query", "1,2")]
    [InlineData("page", "1,2")]
    [InlineData("stream", "1,2")]
    [InlineData("object-ids", "1,2")]
    [InlineData("count", "2")]
    [InlineData("get", "2")]
    [InlineData("extent", "-60")]
    [InlineData("tile", "2")]
    public async Task BoundReader_AnotherLayerOfTheDatasetHasAFilter_ReadsEveryRowOfTheBoundLayer(string operation, string expected)
    {
        var graph = PublishWithAndWithout("name = 'published'");
        var services = new ReadServices(new TestMetadataV2GraphProvider(graph), Rows: null) { BoundLayer = graph.Publications[1] };

        var read = await RunBoundReaderAsync(services, reader => ReadAsync(reader, operation));

        read.Should().Be(expected);
    }

    [IntegrationTest]
    public async Task BoundReader_CallerReadsTheWholeDataset_ReadsEveryRow()
    {
        var graph = PublishWithAndWithout("name = 'published'");

        var read = await RunBoundReaderAsync(
            new ReadServices(new TestMetadataV2GraphProvider(graph), Rows: null) { BoundLayer = graph.Publications[0] },
            async reader =>
            {
                using var scope = LayerDefinitionFilterScope.PushWholeResource();
                return await ReadAsync(reader, "query");
            });

        read.Should().Be("1,2");
    }

    [IntegrationTest]
    public async Task BoundReader_NoLayerNamedAndOneIsPublished_ReadsTheRowsOfThatLayer()
    {
        var provider = new TestMetadataV2GraphProvider(PublishWith("name = 'published'"));

        var read = await RunBoundReaderAsync(new ReadServices(provider, Rows: null), reader => ReadAsync(reader, "query"));

        read.Should().Be("1");
    }

    [IntegrationTest]
    public async Task BoundReader_NamedLayerDiffersFromTheCatalog_UsesTheNamedLayersFilter()
    {
        var graph = PublishWith("name = 'published'");
        var named = graph.Publications[0] with { PermanentFilter = new() { Expression = "name = 'other'" } };

        var read = await RunBoundReaderAsync(
            new ReadServices(new TestMetadataV2GraphProvider(graph), Rows: null),
            async reader =>
            {
                using var scope = LayerDefinitionFilterScope.Push(named);
                return await ReadAsync(reader, "query");
            });

        read.Should().Be("2");
    }

    [IntegrationTest]
    public async Task BoundReader_RequestHasValidatedSnapshot_ReadsItInsteadOfTheCurrentGraph()
    {
        var current = Substitute.For<IMetadataV2GraphProvider>();
        var rows = Substitute.For<IRowLevelSecurityFilterSource>();
        rows.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>()).Returns((SqlFragment?)null);
        rows.FindValidatedSnapshot(Arg.Any<MetadataV2Object>())
            .Returns(new MetadataV2GraphSnapshot(PublishWithAndWithout("name = 'other'"), "validated", DateTimeOffset.UtcNow));

        var read = () => RunBoundReaderAsync(new ReadServices(current, rows), reader => ReadAsync(reader, "query"));

        await read.Should().ThrowAsync<PublishedLayerNotNamedException>("the layers of the validated snapshot differ");
        await current.DidNotReceive().GetCurrentAsync(Arg.Any<CancellationToken>());
    }

    private static async Task<string> ReadAsync(IFeatureReader reader, string operation)
    {
        var query = new FeatureQuery { Limit = 10 };
        switch (operation)
        {
            case "query":
                return Ids((await reader.QueryAsync(LayerId, query)).Items.Select(static row => row.Id));
            case "page":
                return Ids((await ((IPagedFeatureReader)reader).QueryPageAsync(LayerId, query)).Items.Select(static row => row.Id));
            case "stream":
                var streamed = new List<long>();
                await foreach (var row in ((IStreamingFeatureStore)reader).StreamFeaturesAsync(LayerId, query))
                {
                    streamed.Add(row.Id);
                }

                return Ids(streamed);
            case "object-ids":
                return Ids(await reader.QueryObjectIdsAsync(LayerId, query));
            case "count":
                return Text(await reader.CountAsync(LayerId, new FeatureQuery()));
            case "get":
                return (await reader.GetAsync(LayerId, OtherId))?.Id.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            case "extent":
                return Text((await reader.GetExtentAsync(LayerId))!.Value.MaxX);
            default:
                var tile = await ((ITileProvider)reader).GetMvtTileAsync(
                    LayerId, 0, 0, 0, new FeatureQuery(), new TileOptions(), new TileLimits());
                return Text(MvtTileDecoder.Decode(tile!).FeatureCount);
        }
    }

    private static string Ids(IEnumerable<long> ids) => string.Join(',', ids);

    private static string Text(IFormattable value) => value.ToString(null, CultureInfo.InvariantCulture);

    private Task<string> RunBoundReaderAsync(ReadServices services, Func<IFeatureReader, Task<string>> read)
    {
        var graph = PublishWith("name = 'published'");
        return RegisteredPostgresFeatureStore.RunWithServicesAsync(
            new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = fixture.ConnectionString },
            registrations =>
            {
                registrations.AddSingleton(CreateConnections());
                registrations.AddSingleton(services.Graph);
                registrations.AddSingleton<IFilterExpressionService>(new FilterExpressionService(
                    new FilterExpressionTranslator(new PostgresSqlFilterTranslator(useJsonAttributes: true))));
                if (services.Rows is not null)
                {
                    registrations.AddSingleton(services.Rows);
                }
            },
            store => read(store.CreateReaderForBinding(new FeatureProviderBinding(
                graph.Services[0],
                graph.Resources[0],
                graph.Publications[0],
                graph.StorageBindings[0],
                new FeatureStorageMapping(
                    "source_points", SchemaName: _schema, PrimaryKeyColumn: "id", GeometryColumn: "geom", StorageSrid: 4326,
                    ProviderOptions: new Dictionary<string, string> { [FeatureStorageMapping.SourceBackedOption] = "true" }),
                LayerId,
                (IFeatureDataProvider)store,
                Connection: null)
            {
                NamedLayer = services.BoundLayer,
            })));
    }

    private IAdoNetDatabaseConnectionProvider CreateConnections()
    {
        var connections = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        connections.OpenConnectionAsync(Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(call.Arg<CancellationToken>());
            return (DbConnection)connection;
        });
        return connections;
    }

    private static MetadataV2Graph PublishWith(string filter)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource(
                "source-points",
                "source-points",
                fields:
                [
                    new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                ],
                spatial: new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Point })
            .AddStorageBinding("source-points-binding", "source-points", "source_points", storageLayerId: LayerId)
            .AddService("points", "points")
            .AddPublication("points-layer", "points", "source-points", layerIndex: 0)
            .Build();
        return graph with
        {
            Publications = [graph.Publications[0] with { PermanentFilter = new() { Expression = filter } }],
        };
    }

    private static MetadataV2Graph PublishWithAndWithout(string filter)
    {
        var graph = PublishWith(filter);
        var layer = graph.Publications[0];
        return graph with
        {
            Publications = [layer, layer with
            {
                Metadata = layer.Metadata with { Id = "points-unfiltered" },
                LayerIndex = 1,
                ServiceLocalId = "1",
                PermanentFilter = null,
            }],
        };
    }

    private sealed record ReadServices(IMetadataV2GraphProvider Graph, IRowLevelSecurityFilterSource? Rows)
    {
        public MetadataV2Layer? BoundLayer { get; init; }
    }
}
