// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Metadata;
using Honua.TestKit;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoservicesImportDomainPersistenceTests
{
    private const string NameField = """{ "name": "name", "type": "esriFieldTypeString", "nullable": true }""";
    private const string StatusField = """{ "name": "status", "type": "esriFieldTypeString", "nullable": true }""";

    [Fact]
    public async Task ImportLayerAsync_ReplacingAPublishedLayer_KeepsTheLayersFieldSettings()
    {
        await using var layer = await ReplaceableLayer.CreateAsync(this, fixture);
        await layer.ImportAsync(NameField, StatusField);
        await layer.SaveNameSettingsAsync();

        await layer.ImportAsync(NameField, StatusField);

        await layer.AssertNameSettingsAsync();
        (await layer.PublishedFieldAsync("status")).Should().Match<MetadataV2Field>(field =>
            !field.Hidden && field.Alias == "status" && field.Domain == null);
    }

    [Fact]
    public async Task ImportLayerAsync_ReplacementsDropAndRestoreAField_KeepTheFieldsSettings()
    {
        await using var layer = await ReplaceableLayer.CreateAsync(this, fixture);
        await layer.ImportAsync(NameField, StatusField);
        await layer.SaveNameSettingsAsync();

        await layer.ImportAsync(StatusField);
        (await layer.PublishedFieldAsync("name")).Should().BeNull();
        await layer.ImportAsync(StatusField);
        await layer.ImportAsync(NameField, StatusField);

        await layer.AssertNameSettingsAsync();
    }

    private sealed class ReplaceableLayer : IAsyncDisposable
    {
        private const string TableName = "geoservices_import_field_settings";

        private static readonly MetadataV2FieldDomain SavedDomain = new()
        {
            Name = "Owners",
            Type = "codedValue",
            CodedValues = [new MetadataV2CodedValue { Name = "First owner", Code = JsonSerializer.SerializeToElement("Alpha") }],
        };

        private readonly GeoservicesImportDomainPersistenceTests _tests;
        private readonly PostgresFixture _database;
        private readonly string _schema;
        private readonly string _serviceName = $"field_settings_{Guid.NewGuid():N}";
        private readonly PostgresMetadataV2GraphStore _graphStore;
        private readonly PostgresLayerFieldConfigurationStore _fieldStore;
        private readonly FieldListHandler _source = new();
        private int _layerId;

        private ReplaceableLayer(GeoservicesImportDomainPersistenceTests tests, PostgresFixture database, string schema)
        {
            _tests = tests;
            _database = database;
            _schema = schema;
            var connections = new FixtureConnectionProvider(database);
            _graphStore = new PostgresMetadataV2GraphStore(
                connections,
                $"FieldSettings-{Guid.NewGuid():N}",
                FixtureBypassDatabaseSchemaGuard.Instance,
                schemaName: "honua");
            _fieldStore = new PostgresLayerFieldConfigurationStore(connections, "honua");
        }

        public static async Task<ReplaceableLayer> CreateAsync(GeoservicesImportDomainPersistenceTests tests, PostgresFixture database)
        {
            var schema = await database.CreateIsolatedSchemaAsync("ImportSettings");
            await tests.EnsureCatalogSchemaAsync();
            await CoreMigrationTestFixture.ApplyMetadataV2Async(database, "honua");
            return new ReplaceableLayer(tests, database, schema);
        }

        public async Task ImportAsync(params string[] fields)
        {
            _source.Fields = fields;
            var result = await _tests.CreateService(_graphStore, _schema, _source).ImportLayerAsync(new GeoservicesImportRequest
            {
                ServiceUrl = "https://example.com/server/rest/services/Settings/FeatureServer",
                LayerId = 0,
                TableName = TableName,
                TargetSchema = _schema,
                TargetSrid = 4326,
                BatchSize = 10,
                RequestTimeoutSeconds = 5,
                MaxRetries = 0,
                AutoPublish = true,
                OverwriteExisting = _layerId != 0,
                ServiceName = _serviceName
            });

            result.Success.Should().BeTrue();
            result.PublishedLayerId.Should().NotBeNull(string.Join("; ", result.Warnings));
            if (_layerId != 0)
            {
                result.PublishedLayerId.Should().Be(_layerId);
            }

            _layerId = result.PublishedLayerId!.Value;
        }

        public async Task SaveNameSettingsAsync()
        {
            var snapshot = await _graphStore.GetCurrentAsync();
            await _graphStore.SaveAsync(
                snapshot.Graph with
                {
                    Resources = [.. snapshot.Graph.Resources.Select(resource => resource with
                    {
                        SchemaFields = [.. resource.SchemaFields.Select(field => field.Name == "name"
                            ? field with { Alias = "Owner", Domain = SavedDomain, Hidden = true, Description = "Registered owner" }
                            : field)]
                    })]
                },
                snapshot.Etag);
            await _fieldStore.UpdateFieldConfigurationsAsync(
                _layerId, [new LayerFieldConfigurationUpdate("name", "Owner", SavedDomain, true)]);
        }

        public async Task AssertNameSettingsAsync()
        {
            var published = await PublishedFieldAsync("name");
            published.Should().NotBeNull();
            published!.Hidden.Should().BeTrue();
            published.Alias.Should().Be("Owner");
            published.Description.Should().Be("Registered owner");
            published.Domain!.Name.Should().Be("Owners");

            var stored = (await _fieldStore.GetFieldConfigurationsAsync(_layerId)).Single(field => field.Name == "name");
            stored.Hidden.Should().BeTrue();
            stored.Alias.Should().Be("Owner");
            stored.Domain!.Name.Should().Be("Owners");
        }

        public async Task<MetadataV2Field?> PublishedFieldAsync(string name)
            => (await _graphStore.GetCurrentAsync()).Graph.Resources
                .SelectMany(resource => resource.SchemaFields)
                .SingleOrDefault(field => field.Name == name);

        public async ValueTask DisposeAsync()
        {
            await _tests.CleanupCatalogAsync(_serviceName);
            await _database.DropSchemaAsync(_schema);
        }
    }

    private sealed class FieldListHandler : HttpMessageHandler
    {
        public IReadOnlyList<string> Fields { get; set; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var pathAndQuery = request.RequestUri!.PathAndQuery;
            var payload = pathAndQuery switch
            {
                _ when pathAndQuery.EndsWith("/0?f=json", StringComparison.Ordinal) => $$"""
                    {
                      "id": 0,
                      "name": "Settings Layer",
                      "geometryType": "esriGeometryPoint",
                      "maxRecordCount": 10,
                      "fields": [
                        {{string.Join(",", Fields.Prepend("""{ "name": "OBJECTID", "type": "esriFieldTypeOID", "nullable": false }"""))}}
                      ]
                    }
                    """,
                _ when pathAndQuery.Contains("returnCountOnly=true", StringComparison.Ordinal) => """{"count":1}""",
                _ when pathAndQuery.Contains("resultOffset=0", StringComparison.Ordinal) => """
                    {
                      "features": [
                        { "attributes": { "OBJECTID": 1, "name": "Alpha", "status": "A" }, "geometry": { "x": -157.1, "y": 21.3 } }
                      ],
                      "exceededTransferLimit": false,
                      "spatialReference": { "wkid": 4326 }
                    }
                    """,
                _ => """{ "features": [], "exceededTransferLimit": false, "spatialReference": { "wkid": 4326 } }"""
            };
            return Task.FromResult<HttpResponseMessage>(new CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }
    }
}
