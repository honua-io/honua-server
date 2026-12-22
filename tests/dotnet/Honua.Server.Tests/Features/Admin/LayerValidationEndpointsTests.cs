// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;
using Honua.Infrastructure.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed class LayerValidationEndpointsTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();
    private HttpClient _client = null!;
    private string _schema = string.Empty;
    private string _tableName = string.Empty;
    private string _serviceName = string.Empty;
    private int? _layerId;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateAdminClient();
        _schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Test schema was not initialized.");
        _tableName = $"layer_validation_{Guid.NewGuid():N}";
        _serviceName = $"svc_validation_{Guid.NewGuid():N}";

        await CreateSpatialTableAsync();
        await CreateLayerMetadataAsync();
    }

    public async Task DisposeAsync()
    {
        await CleanupLayerMetadataAsync();
        await DropSpatialTableAsync();
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/validation")]
    public async Task GetLayerValidation_WithAttributeOnlyStorage_ReturnsValid()
    {
        await using (var connection = await _fixture.Postgres.GetConnectionAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"ALTER TABLE \"{_schema}\".\"{_tableName}\" DROP COLUMN geom";
            await command.ExecuteNonQueryAsync();
        }
        var provider = _fixture.GetService<IMetadataV2GraphProvider>() as TestMetadataV2GraphProvider
            ?? throw new InvalidOperationException("Test V2 graph provider was not registered.");
        var snapshot = await provider.GetCurrentAsync();
        var layerId = _layerId ?? throw new InvalidOperationException("Layer setup failed.");
        var resourceId = snapshot.Index.ResourcesByStorageLayerId[layerId].Metadata.Id;
        provider.SetGraph(snapshot.Graph with
        {
            Resources = snapshot.Graph.Resources.Select(resource => resource.Metadata.Id == resourceId
                ? resource with
                {
                    Type = MetadataV2ObjectType.Table,
                    Spatial = null,
                    SchemaFields = resource.SchemaFields.Where(field => field.Name != "geom").ToArray()
                }
                : resource).ToArray(),
            Revision = snapshot.Graph.Revision + 1
        });

        using var response = await _client.GetAsync($"/api/v1/admin/metadata/layers/{layerId}/validation");
        response.Be200Ok();
        var result = await ReadValidationResponseAsync(response);
        result.Data.Should().NotBeNull();
        result.Data!.IsValid.Should().BeTrue();
        result.Data.Checks.Should().NotContain(check => check.Severity == "error");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/validation")]
    public async Task GetLayerValidation_WithMatchingStorage_ReturnsValid()
    {
        var response = await _client.GetAsync($"/api/v1/admin/metadata/layers/{_layerId}/validation");

        response.Be200Ok();
        var apiResponse = await ReadValidationResponseAsync(response);

        apiResponse.Success.Should().BeTrue();
        apiResponse.Data.Should().NotBeNull();
        apiResponse.Data!.IsValid.Should().BeTrue();
        apiResponse.Data.Status.Should().Be("valid");
        apiResponse.Data.StorageSchema.Should().Be(_schema);
        apiResponse.Data.StorageTable.Should().Be(_tableName);
        apiResponse.Data.Checks.Should().NotContain(check => check.Severity == "error");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/validation")]
    public async Task GetLayerValidation_WhenDeclaredColumnIsDropped_ReturnsInvalid()
    {
        await DropPopulationColumnAsync();

        var response = await _client.GetAsync($"/api/v1/admin/metadata/layers/{_layerId}/validation");

        response.Be200Ok();
        var apiResponse = await ReadValidationResponseAsync(response);

        apiResponse.Success.Should().BeTrue();
        apiResponse.Data.Should().NotBeNull();
        apiResponse.Data!.IsValid.Should().BeFalse();
        apiResponse.Data.Status.Should().Be("invalid");
        apiResponse.Data.Checks.Should().Contain(check =>
            check.Code == "declared-field" &&
            check.Severity == "error" &&
            check.Expected == "population" &&
            check.Actual == null);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/validation")]
    public async Task GetLayerValidation_WithInvalidSavedPermanentFilter_ReturnsInvalid()
    {
        await SetLayerPermanentFilterMetadataAsync("missing_field = 'test'", "arcgis-sql");

        var response = await _client.GetAsync($"/api/v1/admin/metadata/layers/{_layerId}/validation");

        response.Be200Ok();
        var apiResponse = await ReadValidationResponseAsync(response);

        apiResponse.Success.Should().BeTrue();
        apiResponse.Data.Should().NotBeNull();
        apiResponse.Data!.IsValid.Should().BeFalse();
        apiResponse.Data.Status.Should().Be("invalid");
        apiResponse.Data.Checks.Should().Contain(check =>
            check.Code == "permanent-filter" &&
            check.Severity == "error" &&
            check.Expected == "missing_field = 'test'" &&
            check.Actual != null &&
            check.Actual.Contains("missing_field", StringComparison.OrdinalIgnoreCase));
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/validation")]
    public async Task GetLayerValidation_WithSecondGeometryColumn_ValidatesConfiguredColumnAndSrid()
    {
        var multiGeomTable = $"layer_val_multi_{Guid.NewGuid():N}";
        await using (var connection = await _fixture.Postgres.GetConnectionAsync(_schema))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"""
                CREATE TABLE {QuoteIdentifier(multiGeomTable)} (
                    id integer PRIMARY KEY,
                    name text NOT NULL,
                    centroid geometry(Point, 4326) NOT NULL,
                    geom geometry(Point, 3857) NOT NULL
                );
                """;
            await command.ExecuteNonQueryAsync();
        }

        try
        {
            var provider = _fixture.GetService<IMetadataV2GraphProvider>() as TestMetadataV2GraphProvider
                ?? throw new InvalidOperationException("Test V2 graph provider was not registered.");
            var snapshot = await provider.GetCurrentAsync();
            var layerId = Random.Shared.Next(100_000, int.MaxValue);
            var resourceId = $"resource.layer-validation.{layerId}";
            var bindingId = $"storage.layer-validation.{layerId}";
            var serviceId = $"service.layer-validation.{layerId}";
            var publicationId = $"publication.layer-validation.{layerId}";
            var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["schemaName"] = JsonSerializer.SerializeToElement(_schema),
                ["tableName"] = JsonSerializer.SerializeToElement(multiGeomTable),
                ["primaryKeyColumn"] = JsonSerializer.SerializeToElement("id"),
                ["geometryColumn"] = JsonSerializer.SerializeToElement("geom"),
                ["storageSrid"] = JsonSerializer.SerializeToElement(3857)
            };

            provider.SetGraph(snapshot.Graph with
            {
                Resources = snapshot.Graph.Resources.Append(new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = resourceId, Name = multiGeomTable },
                    Type = MetadataV2ObjectType.FeatureDataset,
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                    StorageBindingIds = [bindingId],
                    SchemaFields =
                    [
                        new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                        new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = false },
                        new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry, Nullable = false, SemanticRoles = ["geometry.primary"] }
                    ],
                    Spatial = new MetadataV2ObjectSpatial
                    {
                        SpatialReference = new MetadataV2SpatialReference { Srid = 3857 },
                        StorageCrs = new MetadataV2SpatialReference { Srid = 3857 },
                        GeometryType = MetadataV2GeometryType.Point,
                        PrimaryGeometryField = "geom"
                    }
                }).ToArray(),
                StorageBindings = snapshot.Graph.StorageBindings.Append(new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = bindingId, Name = bindingId },
                    ResourceId = resourceId,
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                    StorageType = MetadataV2StorageType.RelationalTable,
                    Locator = $"{_schema}.{multiGeomTable}",
                    StorageLayerId = layerId,
                    Options = options
                }).ToArray(),
                Services = snapshot.Graph.Services.Append(new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = serviceId, Name = $"svc_{layerId}" },
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                    Route = "/api/v1/admin/metadata/layers"
                }).ToArray(),
                Publications = snapshot.Graph.Publications.Append(new MetadataV2Layer
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = publicationId, Name = layerId.ToString(CultureInfo.InvariantCulture) },
                    ServiceId = serviceId,
                    ResourceId = resourceId,
                    StorageBindingId = bindingId,
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                    Identifier = new MetadataV2LayerIdentifier { Value = layerId.ToString(CultureInfo.InvariantCulture), IsNumeric = true },
                    PublicationType = MetadataV2LayerType.EsriFeatureLayer,
                    IsPrimary = true
                }).ToArray(),
                Revision = snapshot.Graph.Revision + 1
            });

            using var response = await _client.GetAsync($"/api/v1/admin/metadata/layers/{layerId}/validation");
            response.Be200Ok();
            var result = await ReadValidationResponseAsync(response);
            result.Data.Should().NotBeNull();
            result.Data!.IsValid.Should().BeTrue();
            result.Data.Checks.Should().Contain(check => check.Code == "geometry-column" && check.Severity == "pass");
            result.Data.Checks.Should().Contain(check => check.Code == "storage-srid" && check.Severity == "pass");
        }
        finally
        {
            await using var connection = await _fixture.Postgres.GetConnectionAsync(_schema);
            await using var command = connection.CreateCommand();
            command.CommandText = $"DROP TABLE IF EXISTS {QuoteIdentifier(multiGeomTable)};";
            await command.ExecuteNonQueryAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/validation")]
    public async Task GetLayerValidation_WithManagedFeatureStoreLayer_ReturnsValid()
    {
        var provider = _fixture.GetService<IMetadataV2GraphProvider>() as TestMetadataV2GraphProvider
            ?? throw new InvalidOperationException("Test V2 graph provider was not registered.");
        var snapshot = await provider.GetCurrentAsync();
        var layerId = Random.Shared.Next(100_000, int.MaxValue);
        var resourceId = $"resource.layer-validation.{layerId}";
        var bindingId = $"storage.layer-validation.{layerId}";
        var serviceId = $"service.layer-validation.{layerId}";
        var publicationId = $"publication.layer-validation.{layerId}";
        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["tableName"] = JsonSerializer.SerializeToElement("features"),
            ["primaryKeyColumn"] = JsonSerializer.SerializeToElement("objectid"),
            ["geometryColumn"] = JsonSerializer.SerializeToElement("geometry"),
            ["storageSrid"] = JsonSerializer.SerializeToElement(4326),
            ["attributesColumn"] = JsonSerializer.SerializeToElement("attributes"),
            ["layerDiscriminatorColumn"] = JsonSerializer.SerializeToElement("layer_id")
        };

        provider.SetGraph(snapshot.Graph with
        {
            Resources = snapshot.Graph.Resources.Append(new MetadataV2Object
            {
                Metadata = new MetadataV2ObjectMetadata { Id = resourceId, Name = "Managed Layer" },
                Type = MetadataV2ObjectType.FeatureDataset,
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                StorageBindingIds = [bindingId],
                SchemaFields =
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.Integer, Nullable = true },
                    new MetadataV2Field { Name = "geometry", Type = MetadataV2FieldType.Geometry, Nullable = true, SemanticRoles = ["geometry.primary"] }
                ],
                Spatial = new MetadataV2ObjectSpatial
                {
                    SpatialReference = MetadataV2SpatialReference.Wgs84,
                    StorageCrs = MetadataV2SpatialReference.Wgs84,
                    GeometryType = MetadataV2GeometryType.Point,
                    PrimaryGeometryField = "geometry"
                }
            }).ToArray(),
            StorageBindings = snapshot.Graph.StorageBindings.Append(new MetadataV2StorageBinding
            {
                Metadata = new MetadataV2ObjectMetadata { Id = bindingId, Name = bindingId },
                ResourceId = resourceId,
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                StorageType = MetadataV2StorageType.RelationalTable,
                Locator = "features",
                StorageLayerId = layerId,
                Options = options
            }).ToArray(),
            Services = snapshot.Graph.Services.Append(new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = serviceId, Name = $"svc_managed_{layerId}" },
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                Route = "/api/v1/admin/metadata/layers"
            }).ToArray(),
            Publications = snapshot.Graph.Publications.Append(new MetadataV2Layer
            {
                Metadata = new MetadataV2ObjectMetadata { Id = publicationId, Name = layerId.ToString(CultureInfo.InvariantCulture) },
                ServiceId = serviceId,
                ResourceId = resourceId,
                StorageBindingId = bindingId,
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                Identifier = new MetadataV2LayerIdentifier { Value = layerId.ToString(CultureInfo.InvariantCulture), IsNumeric = true },
                PublicationType = MetadataV2LayerType.EsriFeatureLayer,
                IsPrimary = true
            }).ToArray(),
            Revision = snapshot.Graph.Revision + 1
        });

        using var response = await _client.GetAsync($"/api/v1/admin/metadata/layers/{layerId}/validation");
        response.Be200Ok();
        var result = await ReadValidationResponseAsync(response);
        result.Data.Should().NotBeNull();
        result.Data!.IsValid.Should().BeTrue();
        result.Data.Checks.Should().Contain(check => check.Code == "storage-table" && check.Severity == "pass");
        result.Data.Checks.Should().Contain(check => check.Code == "attributes-column" && check.Severity == "pass");
        result.Data.Checks.Should().Contain(check => check.Code == "layer-discriminator-column" && check.Severity == "pass");
        result.Data.Checks.Should().Contain(check => check.Code == "declared-field" && check.Expected == "population" && check.Severity == "pass");
    }

    [UnitTest]
    public async Task ValidateLayerAsync_WithExternalConnectionId_UsesConnectionResolverInsteadOfServerConnection()
    {
        var externalConnectionId = Guid.NewGuid();
        var layerId = 9001;
        var graphProvider = new TestMetadataV2GraphProvider(new MetadataV2Graph
        {
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "res-ext", Name = "External" },
                    Type = MetadataV2ObjectType.FeatureDataset,
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                    StorageBindingIds = ["bind-ext"],
                    SchemaFields =
                    [
                        new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] }
                    ]
                }
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "bind-ext", Name = "bind-ext" },
                    ResourceId = "res-ext",
                    ConnectionId = externalConnectionId.ToString("D"),
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                    StorageType = MetadataV2StorageType.RelationalTable,
                    Locator = "public.ext_table",
                    StorageLayerId = layerId
                }
            ],
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "svc-ext", Name = "svc_ext" },
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                    Route = "/api/v1/admin/metadata/layers"
                }
            ],
            Publications =
            [
                new MetadataV2Layer
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "pub-ext", Name = "9001" },
                    ServiceId = "svc-ext",
                    ResourceId = "res-ext",
                    StorageBindingId = "bind-ext",
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                    Identifier = new MetadataV2LayerIdentifier { Value = "9001", IsNumeric = true },
                    PublicationType = MetadataV2LayerType.EsriFeatureLayer,
                    IsPrimary = true
                }
            ]
        });
        var serverConnections = NSubstitute.Substitute.For<Honua.Core.Features.Infrastructure.Abstractions.IAdoNetDatabaseConnectionProvider>();
        var resolver = NSubstitute.Substitute.For<Honua.Core.Features.Security.Abstractions.ISecureConnectionResolver>();
        NSubstitute.SubstituteExtensions.Returns(
            resolver.ResolveConnectionStringAsync(externalConnectionId, Arg.Any<CancellationToken>()),
            _ => Task.FromException<string>(new Honua.Core.Exceptions.ResourceNotFoundException("missing")));
        var discovery = NSubstitute.Substitute.For<Honua.Core.Features.Admin.Abstractions.ITableDiscoveryService>();
        var filterService = NSubstitute.Substitute.For<Honua.Core.Queries.Filters.IFilterExpressionService>();
        var service = new Honua.Server.Features.Admin.Services.LayerValidationService(
            discovery,
            serverConnections,
            filterService,
            graphProvider,
            resolver);

        var result = await service.ValidateLayerAsync(layerId, CancellationToken.None);

        result.IsValid.Should().BeTrue();
        result.Resource!.IsValid.Should().BeFalse();
        result.Resource.Checks.Should().Contain(check => check.Code == "storage-connection" && check.Severity == "error");
        await serverConnections.DidNotReceiveWithAnyArgs().OpenConnectionAsync(default);
    }

    private static async Task<ApiResponse<LayerValidationResponse>> ReadValidationResponseAsync(
        HttpResponseMessage response)
    {
        var payload = await response.Content.ReadAsStringAsync();
        var apiResponse = JsonSerializer.Deserialize(
            payload,
            LayerValidationJsonContext.Default.ApiResponseLayerValidationResponse);

        apiResponse.Should().NotBeNull($"response payload was: {payload}");
        return apiResponse!;
    }

    private async Task CreateSpatialTableAsync()
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_schema);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE {QuoteIdentifier(_tableName)} (
                id integer PRIMARY KEY,
                name text NOT NULL,
                population integer,
                geom geometry(Point, 4326) NOT NULL
            );

            INSERT INTO {QuoteIdentifier(_tableName)} (id, name, population, geom)
            VALUES
                (1, 'Feature One', 100, ST_SetSRID(ST_Point(-157.8583, 21.3069), 4326)),
                (2, 'Feature Two', 250, ST_SetSRID(ST_Point(-157.8167, 21.2970), 4326));
            """;

        await command.ExecuteNonQueryAsync();
    }

    private async Task CreateLayerMetadataAsync()
    {
        _layerId = Random.Shared.Next(100_000, int.MaxValue);
        await UpsertLayerValidationMetadataAsync();
    }

    private async Task DropPopulationColumnAsync()
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_schema);
        await using var command = connection.CreateCommand();
        command.CommandText = $"ALTER TABLE {QuoteIdentifier(_tableName)} DROP COLUMN population;";

        await command.ExecuteNonQueryAsync();
    }

    private async Task SetLayerPermanentFilterMetadataAsync(string expression, string language)
        => await UpsertLayerValidationMetadataAsync(new MetadataV2PermanentFilter
        {
            Expression = expression,
            Language = language
        });

    private async Task UpsertLayerValidationMetadataAsync(MetadataV2PermanentFilter? permanentFilter = null)
    {
        var provider = _fixture.GetService<IMetadataV2GraphProvider>() as TestMetadataV2GraphProvider
            ?? throw new InvalidOperationException("Test V2 graph provider was not registered.");
        var snapshot = await provider.GetCurrentAsync();
        var layerId = _layerId!.Value;
        var layerIdText = layerId.ToString(CultureInfo.InvariantCulture);
        var resourceId = $"resource.layer-validation.{layerId}";
        var bindingId = $"storage.layer-validation.{layerId}";
        var serviceId = $"service.layer-validation.{layerId}";
        var publicationId = $"publication.layer-validation.{layerId}";
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = resourceId,
                Name = $"Layer {_tableName}"
            },
            Type = MetadataV2ObjectType.FeatureDataset,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            StorageBindingIds = [bindingId],
            SchemaFields =
            [
                new MetadataV2Field
                {
                    Name = "id",
                    Type = MetadataV2FieldType.Integer,
                    Nullable = false,
                    SemanticRoles = ["id.primary"]
                },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = false },
                new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.Integer, Nullable = true },
                new MetadataV2Field
                {
                    Name = "geom",
                    Type = MetadataV2FieldType.Geometry,
                    Nullable = false,
                    SemanticRoles = ["geometry.primary"]
                }
            ],
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                StorageCrs = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "geom"
            },
            PermanentFilter = permanentFilter
        };
        var storageBinding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = bindingId,
                Name = bindingId
            },
            ResourceId = resourceId,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = $"{_schema}.{_tableName}",
            StorageLayerId = layerId
        };
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = serviceId,
                Name = _serviceName
            },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            Route = "/api/v1/admin/metadata/layers"
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = publicationId,
                Name = layerIdText
            },
            ServiceId = serviceId,
            ResourceId = resourceId,
            StorageBindingId = bindingId,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            Identifier = new MetadataV2LayerIdentifier
            {
                Value = layerIdText,
                IsNumeric = true
            },
            PublicationType = MetadataV2LayerType.EsriFeatureLayer,
            IsPrimary = true
        };

        provider.SetGraph(snapshot.Graph with
        {
            Resources = snapshot.Graph.Resources
                .Where(existing => !string.Equals(existing.Metadata.Id, resourceId, StringComparison.Ordinal))
                .Append(resource)
                .ToArray(),
            StorageBindings = snapshot.Graph.StorageBindings
                .Where(existing => !string.Equals(existing.Metadata.Id, bindingId, StringComparison.Ordinal))
                .Append(storageBinding)
                .ToArray(),
            Services = snapshot.Graph.Services
                .Where(existing => !string.Equals(existing.Metadata.Id, serviceId, StringComparison.Ordinal))
                .Append(service)
                .ToArray(),
            Publications = snapshot.Graph.Publications
                .Where(existing => !string.Equals(existing.Metadata.Id, publicationId, StringComparison.Ordinal))
                .Append(publication)
                .ToArray(),
            Revision = snapshot.Graph.Revision + 1
        });
    }

    private async Task CleanupLayerMetadataAsync()
    {
        if (!_layerId.HasValue)
        {
            return;
        }

        var provider = _fixture.GetService<IMetadataV2GraphProvider>() as TestMetadataV2GraphProvider
            ?? throw new InvalidOperationException("Test V2 graph provider was not registered.");
        var snapshot = await provider.GetCurrentAsync();
        var layerId = _layerId.Value.ToString(CultureInfo.InvariantCulture);
        var suffix = $".layer-validation.{layerId}";
        provider.SetGraph(snapshot.Graph with
        {
            Resources = snapshot.Graph.Resources
                .Where(existing => !existing.Metadata.Id.EndsWith(suffix, StringComparison.Ordinal))
                .ToArray(),
            StorageBindings = snapshot.Graph.StorageBindings
                .Where(existing => !existing.Metadata.Id.EndsWith(suffix, StringComparison.Ordinal))
                .ToArray(),
            Services = snapshot.Graph.Services
                .Where(existing => !existing.Metadata.Id.EndsWith(suffix, StringComparison.Ordinal))
                .ToArray(),
            Publications = snapshot.Graph.Publications
                .Where(existing => !existing.Metadata.Id.EndsWith(suffix, StringComparison.Ordinal))
                .ToArray(),
            Revision = snapshot.Graph.Revision + 1
        });
    }

    private async Task DropSpatialTableAsync()
    {
        if (string.IsNullOrWhiteSpace(_tableName))
        {
            return;
        }

        await using var connection = await _fixture.Postgres.GetConnectionAsync(_schema);
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP TABLE IF EXISTS {QuoteIdentifier(_tableName)};";

        await command.ExecuteNonQueryAsync();
    }

    private static string QuoteIdentifier(string identifier)
    {
        if (identifier.Any(static ch => !char.IsLetterOrDigit(ch) && ch != '_'))
        {
            throw new ArgumentException($"Invalid identifier '{identifier}'.", nameof(identifier));
        }

        return "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}
