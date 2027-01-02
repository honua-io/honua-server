// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Tests.Infrastructure;
using Honua.Infrastructure.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed class LayerValidationEndpointsTests : IAsyncLifetime
{
    private const MetadataV2LayerType FeatureLayerType = MetadataV2LayerType.EsriFeatureLayer;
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
        var table = $"layer_val_multi_{Guid.NewGuid():N}";
        await ExecuteSqlAsync($"CREATE TABLE {QuoteIdentifier(table)} (id integer PRIMARY KEY, name text NOT NULL, centroid geometry(Point, 4326) NOT NULL, geom geometry(Point, 3857) NOT NULL);");
        try
        {
            var layerId = Random.Shared.Next(100_000, int.MaxValue);
            await AddValidationLayerAsync(new ValidationLayerSpec
            {
                LayerId = layerId,
                Name = table,
                Locator = $"{_schema}.{table}",
                Srid = 3857,
                GeometryField = "geom",
                Fields = [Field("id", MetadataV2FieldType.Integer, "id.primary"), Field("name", MetadataV2FieldType.String), Field("geom", MetadataV2FieldType.Geometry, "geometry.primary")],
                Options = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["schemaName"] = Elem(_schema), ["tableName"] = Elem(table), ["primaryKeyColumn"] = Elem("id"), ["geometryColumn"] = Elem("geom"), ["storageSrid"] = Elem(3857) }
            });

            using var response = await _client.GetAsync($"/api/v1/admin/metadata/layers/{layerId}/validation");
            response.Be200Ok();
            var result = await ReadValidationResponseAsync(response);
            result.Data!.IsValid.Should().BeTrue();
            result.Data.Checks.Should().Contain(check => check.Code == "geometry-column" && check.Severity == "pass");
            result.Data.Checks.Should().Contain(check => check.Code == "storage-srid" && check.Severity == "pass");
        }
        finally
        {
            await ExecuteSqlAsync($"DROP TABLE IF EXISTS {QuoteIdentifier(table)};");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/validation")]
    public async Task GetLayerValidation_WithManagedFeatureStoreLayer_ReturnsValid()
    {
        var layerId = Random.Shared.Next(100_000, int.MaxValue);
        await AddValidationLayerAsync(new ValidationLayerSpec
        {
            LayerId = layerId,
            Name = "Managed Layer",
            Locator = "features",
            Srid = 4326,
            GeometryField = "geometry",
            Fields = [Field("objectid", MetadataV2FieldType.Integer, "id.primary"), Field("population", MetadataV2FieldType.Integer), Field("geometry", MetadataV2FieldType.Geometry, "geometry.primary")],
            Options = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["tableName"] = Elem("features"), ["primaryKeyColumn"] = Elem("objectid"), ["geometryColumn"] = Elem("geometry"), ["storageSrid"] = Elem(4326), ["attributesColumn"] = Elem("attributes"), ["layerDiscriminatorColumn"] = Elem("layer_id") }
        });

        using var response = await _client.GetAsync($"/api/v1/admin/metadata/layers/{layerId}/validation");
        response.Be200Ok();
        var result = await ReadValidationResponseAsync(response);
        result.Data!.IsValid.Should().BeTrue();
        result.Data.Checks.Should().Contain(check => check.Code == "storage-table" && check.Severity == "pass");
        result.Data.Checks.Should().Contain(check => check.Code == "attributes-column" && check.Severity == "pass");
        result.Data.Checks.Should().Contain(check => check.Code == "layer-discriminator-column" && check.Severity == "pass");
        result.Data.Checks.Should().Contain(check => check.Code == "declared-field" && check.Expected == "population" && check.Severity == "pass");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/validation")]
    public async Task GetLayerValidation_WithDocumentSourceTable_ValidatesTheMappedTable()
    {
        var table = $"layer_val_document_{Guid.NewGuid():N}";
        await ExecuteSqlAsync($"CREATE TABLE {QuoteIdentifier(table)} (parcel_id integer PRIMARY KEY, layer_id integer NOT NULL, attributes jsonb NOT NULL, shape geometry(Point, 3857));");
        try
        {
            var layerId = Random.Shared.Next(100_000, int.MaxValue);
            await AddValidationLayerAsync(DocumentSourceLayer(layerId, _schema, table));

            using var response = await _client.GetAsync($"/api/v1/admin/metadata/layers/{layerId}/validation");
            response.Be200Ok();
            var result = await ReadValidationResponseAsync(response);
            result.Data!.Checks.Should().NotContain(check => check.Severity == "error");
            result.Data.Checks.Should().Contain(check => check.Code == "storage-table" && check.Message.Contains($"{_schema}.{table}", StringComparison.Ordinal));
            result.Data.Checks.Should().Contain(check => check.Code == "declared-field" && check.Expected == "population" && check.Actual == "attributes");
        }
        finally
        {
            await ExecuteSqlAsync($"DROP TABLE IF EXISTS {QuoteIdentifier(table)};");
        }
    }

    [UnitTest]
    public async Task ValidateLayerAsync_WithSourceTableNamedLikeTheManagedStore_LooksUpTheMappedTable()
    {
        var discovery = Substitute.For<Honua.Core.Features.Admin.Abstractions.ITableDiscoveryService>();
        SubstituteExtensions.Returns(
            discovery.DiscoverTableAsync(Arg.Any<System.Data.Common.DbConnection>(), Arg.Any<Honua.Core.Features.Admin.Domain.TableDiscoveryLookup>(), Arg.Any<CancellationToken>()),
            new Honua.Core.Features.Admin.Domain.TableInfo { Schema = "parcels", Table = "features" });
        var service = new Honua.Server.Features.Admin.Services.LayerValidationService(
            new Honua.Server.Features.Admin.Services.LayerValidationDependencies(
                discovery, Substitute.For<Honua.Core.Features.Infrastructure.Abstractions.IAdoNetDatabaseConnectionProvider>()),
            Substitute.For<Honua.Core.Queries.Filters.IFilterExpressionService>(),
            new TestMetadataV2GraphProvider(BuildValidationGraph(DocumentSourceLayer(9002, "parcels", "features"))));

        await service.ValidateLayerAsync(9002, CancellationToken.None);

        await discovery.DidNotReceiveWithAnyArgs().DiscoverManagedFeatureTableAsync(default!, default!, default);
        await discovery.Received(1).DiscoverTableAsync(
            Arg.Any<System.Data.Common.DbConnection>(),
            Arg.Is<Honua.Core.Features.Admin.Domain.TableDiscoveryLookup>(lookup => lookup.Schema == "parcels" && lookup.Table == "features"),
            Arg.Any<CancellationToken>());
    }

    private static ValidationLayerSpec DocumentSourceLayer(int layerId, string schema, string table) => new()
    {
        LayerId = layerId,
        Name = "Document source",
        Locator = $"{schema}.{table}",
        Srid = 3857,
        GeometryField = "shape",
        Fields = [Field("parcel_id", MetadataV2FieldType.Integer, "id.primary"), Field("population", MetadataV2FieldType.Integer), Field("shape", MetadataV2FieldType.Geometry, "geometry.primary")],
        Options = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["schemaName"] = Elem(schema), ["tableName"] = Elem(table), ["primaryKeyColumn"] = Elem("parcel_id"), ["geometryColumn"] = Elem("shape"), ["storageSrid"] = Elem(3857), ["attributesColumn"] = Elem("attributes"), ["layerDiscriminatorColumn"] = Elem("layer_id"), ["sourceBacked"] = Elem("true") }
    };

    [UnitTest]
    public async Task ValidateLayerAsync_WithExternalConnectionId_UsesConnectionResolverInsteadOfServerConnection()
        => await AssertUnresolvableConnectionIsReportedAsync(new Honua.Core.Exceptions.ResourceNotFoundException("missing"));

    [UnitTest]
    public async Task ValidateLayerAsync_WithInactiveExternalConnection_ReportsConnectionError()
        => await AssertUnresolvableConnectionIsReportedAsync(new Honua.Core.Exceptions.DataConnectionInactiveException("inactive"));

    [UnitTest]
    public async Task ValidateLayerAsync_WithNonPostgresExternalConnectionString_ReportsConnectionError()
    {
        var externalConnectionId = Guid.NewGuid();
        var graph = BuildValidationGraph(new ValidationLayerSpec
        {
            LayerId = 9003,
            Name = "External Non-Postgres",
            Locator = "dbo.ext_table",
            Srid = 4326,
            GeometryField = "geom",
            Fields = [Field("id", MetadataV2FieldType.Integer, "id.primary"), Field("geom", MetadataV2FieldType.Geometry, "geometry.primary")],
            Options = [],
            ConnectionId = externalConnectionId.ToString("D")
        });
        var serverConnections = Substitute.For<Honua.Core.Features.Infrastructure.Abstractions.IAdoNetDatabaseConnectionProvider>();
        var resolver = Substitute.For<Honua.Core.Features.Security.Abstractions.ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync(externalConnectionId, Arg.Any<CancellationToken>())
            .Returns("Data Source=sql.example.test;Initial Catalog=gis;User ID=reader;Password=secret;Encrypt=True;");
        var service = new Honua.Server.Features.Admin.Services.LayerValidationService(
            new Honua.Server.Features.Admin.Services.LayerValidationDependencies(
                Substitute.For<Honua.Core.Features.Admin.Abstractions.ITableDiscoveryService>(), serverConnections, resolver),
            Substitute.For<Honua.Core.Queries.Filters.IFilterExpressionService>(),
            new TestMetadataV2GraphProvider(graph));

        var result = await service.ValidateLayerAsync(9003, CancellationToken.None);

        result.IsValid.Should().BeTrue();
        result.Resource!.IsValid.Should().BeFalse();
        result.Resource.Checks.Should().Contain(check => check.Code == "storage-connection" && check.Severity == "error");
        await serverConnections.DidNotReceiveWithAnyArgs().OpenConnectionAsync(default);
    }

    private static async Task AssertUnresolvableConnectionIsReportedAsync(Exception resolutionFailure)
    {
        var externalConnectionId = Guid.NewGuid();
        var graph = BuildValidationGraph(new ValidationLayerSpec
        {
            LayerId = 9001,
            Name = "External",
            Locator = "public.ext_table",
            Srid = 4326,
            GeometryField = "geom",
            Fields = [Field("id", MetadataV2FieldType.Integer, "id.primary"), Field("geom", MetadataV2FieldType.Geometry, "geometry.primary")],
            Options = [],
            ConnectionId = externalConnectionId.ToString("D")
        });
        var serverConnections = Substitute.For<Honua.Core.Features.Infrastructure.Abstractions.IAdoNetDatabaseConnectionProvider>();
        var resolver = Substitute.For<Honua.Core.Features.Security.Abstractions.ISecureConnectionResolver>();
        SubstituteExtensions.Returns(
            resolver.ResolveConnectionStringAsync(externalConnectionId, Arg.Any<CancellationToken>()),
            _ => Task.FromException<string>(resolutionFailure));
        var service = new Honua.Server.Features.Admin.Services.LayerValidationService(
            new Honua.Server.Features.Admin.Services.LayerValidationDependencies(
                Substitute.For<Honua.Core.Features.Admin.Abstractions.ITableDiscoveryService>(), serverConnections, resolver),
            Substitute.For<Honua.Core.Queries.Filters.IFilterExpressionService>(),
            new TestMetadataV2GraphProvider(graph));

        var result = await service.ValidateLayerAsync(9001, CancellationToken.None);

        result.IsValid.Should().BeTrue();
        result.Resource!.IsValid.Should().BeFalse();
        result.Resource.Checks.Should().Contain(check => check.Code == "storage-connection" && check.Severity == "error");
        await serverConnections.DidNotReceiveWithAnyArgs().OpenConnectionAsync(default);
    }

    [UnitTest]
    public async Task ValidateLayerAsync_WithNonPostgresExternalConnectionString_LogsWarningWithoutSecrets()
    {
        var connectionId = Guid.NewGuid();
        var logger = new MockLogger<Honua.Server.Features.Admin.Services.LayerValidationService>();
        var resolver = Substitute.For<Honua.Core.Features.Security.Abstractions.ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync(connectionId, Arg.Any<CancellationToken>())
            .Returns("Data Source=sql.example.test;Initial Catalog=gis;User ID=reader;Password=super-secret-value;Encrypt=True;");
        var service = CreateExternalValidationService(new() { LayerId = 9004, ConnectionId = connectionId, Resolver = resolver, Logger = logger });

        var result = await service.ValidateLayerAsync(9004, CancellationToken.None);

        result.Resource!.Checks.Should().Contain(check =>
            check.Code == "storage-connection" &&
            check.Message == "Mapped external storage connection is not a supported PostgreSQL connection.");
        var warning = logger.LogCalls.Should().ContainSingle(call => call.LogLevel == LogLevel.Warning).Subject;
        warning.Message.Should().Contain("9004").And.Contain(connectionId.ToString("D")).And.NotContain("super-secret-value");
    }

    [UnitTest]
    public async Task ValidateLayerAsync_WhenExternalConnectionResolutionFails_PreservesGenericErrorAndLogsWarning()
    {
        var connectionId = Guid.NewGuid();
        var logger = new MockLogger<Honua.Server.Features.Admin.Services.LayerValidationService>();
        var failure = new UnauthorizedAccessException("vault access denied");
        var resolver = Substitute.For<Honua.Core.Features.Security.Abstractions.ISecureConnectionResolver>();
        SubstituteExtensions.Returns(
            resolver.ResolveConnectionStringAsync(connectionId, Arg.Any<CancellationToken>()),
            _ => Task.FromException<string>(failure));
        var service = CreateExternalValidationService(new() { LayerId = 9005, ConnectionId = connectionId, Resolver = resolver, Logger = logger });

        var result = await service.ValidateLayerAsync(9005, CancellationToken.None);

        result.Resource!.Checks.Should().Contain(check =>
            check.Code == "storage-connection" &&
            check.Message == "Mapped external storage connection could not be resolved.");
        var warning = logger.LogCalls.Should().ContainSingle(call => call.LogLevel == LogLevel.Warning).Subject;
        warning.Exception.Should().BeSameAs(failure);
        warning.Message.Should().Contain("9005").And.Contain(connectionId.ToString("D"));
    }

    [UnitTest]
    public async Task ValidateLayerAsync_WhenExternalConnectionOpenFails_PreservesGenericErrorAndLogsWarning()
    {
        var connectionId = Guid.NewGuid();
        var logger = new MockLogger<Honua.Server.Features.Admin.Services.LayerValidationService>();
        var resolver = Substitute.For<Honua.Core.Features.Security.Abstractions.ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync(connectionId, Arg.Any<CancellationToken>())
            .Returns("Host=127.0.0.1;Port=1;Database=missing;Username=reader;Password=super-secret-open;Timeout=1");
        var service = CreateExternalValidationService(new() { LayerId = 9006, ConnectionId = connectionId, Resolver = resolver, Logger = logger });

        var result = await service.ValidateLayerAsync(9006, CancellationToken.None);

        result.Resource!.Checks.Should().Contain(check =>
            check.Code == "storage-connection" &&
            check.Message == "Mapped external storage connection could not be opened.");
        var warning = logger.LogCalls.Should().ContainSingle(call => call.LogLevel == LogLevel.Warning).Subject;
        warning.Exception.Should().BeAssignableTo<System.Data.Common.DbException>();
        warning.Message.Should().Contain("9006").And.Contain(connectionId.ToString("D")).And.NotContain("super-secret-open");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/validation")]
    public async Task ValidateLayerAsync_WhenExternalTableReadFails_PreservesGenericErrorAndLogsWarning()
    {
        var connectionId = Guid.NewGuid();
        var logger = new MockLogger<Honua.Server.Features.Admin.Services.LayerValidationService>();
        var timeout = new TimeoutException("external catalog read timed out");
        var discovery = Substitute.For<Honua.Core.Features.Admin.Abstractions.ITableDiscoveryService>();
        SubstituteExtensions.Returns(
            discovery.DiscoverTableAsync(
                Arg.Any<System.Data.Common.DbConnection>(),
                Arg.Any<Honua.Core.Features.Admin.Domain.TableDiscoveryLookup>(),
                Arg.Any<CancellationToken>()),
            _ => Task.FromException<Honua.Core.Features.Admin.Domain.TableInfo?>(timeout));
        var resolver = Substitute.For<Honua.Core.Features.Security.Abstractions.ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync(connectionId, Arg.Any<CancellationToken>())
            .Returns(_fixture.Postgres.ConnectionString);
        var service = CreateExternalValidationService(new() { LayerId = 9007, ConnectionId = connectionId, Resolver = resolver, Logger = logger, Discovery = discovery });

        var result = await service.ValidateLayerAsync(9007, CancellationToken.None);

        result.Resource!.Checks.Should().Contain(check =>
            check.Code == "storage-table-discovery" &&
            check.Message == "Tables on the mapped external storage connection could not be read.");
        var warning = logger.LogCalls.Should().ContainSingle(call => call.LogLevel == LogLevel.Warning).Subject;
        warning.Exception.Should().BeSameAs(timeout);
        warning.Message.Should().Contain("9007").And.Contain(connectionId.ToString("D"));
    }

    private sealed record ExternalValidationSetup
    {
        public required int LayerId { get; init; }
        public required Guid ConnectionId { get; init; }
        public required Honua.Core.Features.Security.Abstractions.ISecureConnectionResolver Resolver { get; init; }
        public required ILogger<Honua.Server.Features.Admin.Services.LayerValidationService> Logger { get; init; }
        public Honua.Core.Features.Admin.Abstractions.ITableDiscoveryService? Discovery { get; init; }
    }

    private static Honua.Server.Features.Admin.Services.LayerValidationService CreateExternalValidationService(
        ExternalValidationSetup setup)
    {
        var graph = BuildValidationGraph(new ValidationLayerSpec
        {
            LayerId = setup.LayerId,
            Name = $"External {setup.LayerId}",
            Locator = "public.ext_table",
            Srid = 4326,
            GeometryField = "geom",
            Fields = [Field("id", MetadataV2FieldType.Integer, "id.primary"), Field("geom", MetadataV2FieldType.Geometry, "geometry.primary")],
            Options = [],
            ConnectionId = setup.ConnectionId.ToString("D")
        });
        return new Honua.Server.Features.Admin.Services.LayerValidationService(
            new Honua.Server.Features.Admin.Services.LayerValidationDependencies(
                setup.Discovery ?? Substitute.For<Honua.Core.Features.Admin.Abstractions.ITableDiscoveryService>(),
                Substitute.For<Honua.Core.Features.Infrastructure.Abstractions.IAdoNetDatabaseConnectionProvider>(),
                setup.Resolver)
            {
                Logger = setup.Logger,
            },
            Substitute.For<Honua.Core.Queries.Filters.IFilterExpressionService>(),
            new TestMetadataV2GraphProvider(graph));
    }

    private sealed record ValidationLayerSpec
    {
        public required int LayerId { get; init; }
        public required string Name { get; init; }
        public required string Locator { get; init; }
        public required int Srid { get; init; }
        public required string GeometryField { get; init; }
        public required MetadataV2Field[] Fields { get; init; }
        public required Dictionary<string, JsonElement> Options { get; init; }
        public string? ConnectionId { get; init; }
    }

    private static JsonElement Elem<T>(T value) => JsonSerializer.SerializeToElement(value);

    private static MetadataV2Field Field(string name, MetadataV2FieldType type, string? role = null)
        => new() { Name = name, Type = type, Nullable = role is null, SemanticRoles = role is null ? [] : [role] };

    private async Task ExecuteSqlAsync(string sql)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_schema);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task AddValidationLayerAsync(ValidationLayerSpec spec)
    {
        var provider = _fixture.GetService<IMetadataV2GraphProvider>() as TestMetadataV2GraphProvider
            ?? throw new InvalidOperationException("Test V2 graph provider was not registered.");
        var snapshot = await provider.GetCurrentAsync();
        var addition = BuildValidationGraph(spec);
        provider.SetGraph(snapshot.Graph with
        {
            Resources = [.. snapshot.Graph.Resources, .. addition.Resources],
            StorageBindings = [.. snapshot.Graph.StorageBindings, .. addition.StorageBindings],
            Services = [.. snapshot.Graph.Services, .. addition.Services],
            Publications = [.. snapshot.Graph.Publications, .. addition.Publications],
            Revision = snapshot.Graph.Revision + 1
        });
    }

    private static MetadataV2Graph BuildValidationGraph(ValidationLayerSpec spec)
    {
        var idText = spec.LayerId.ToString(CultureInfo.InvariantCulture);
        var resourceId = $"resource.layer-validation.{spec.LayerId}";
        var bindingId = $"storage.layer-validation.{spec.LayerId}";
        var serviceId = $"service.layer-validation.{spec.LayerId}";
        var active = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active };
        return new MetadataV2Graph
        {
            Resources = [new MetadataV2Object { Metadata = new() { Id = resourceId, Name = spec.Name }, Type = MetadataV2ObjectType.FeatureDataset, Status = active, StorageBindingIds = [bindingId], SchemaFields = spec.Fields, Spatial = new() { SpatialReference = new() { Srid = spec.Srid }, StorageCrs = new() { Srid = spec.Srid }, GeometryType = MetadataV2GeometryType.Point, PrimaryGeometryField = spec.GeometryField } }],
            StorageBindings = [new MetadataV2StorageBinding { Metadata = new() { Id = bindingId, Name = bindingId }, ResourceId = resourceId, ConnectionId = spec.ConnectionId, Status = active, StorageType = MetadataV2StorageType.RelationalTable, Locator = spec.Locator, StorageLayerId = spec.LayerId, Options = spec.Options }],
            Services = [new MetadataV2Service { Metadata = new() { Id = serviceId, Name = $"svc_{spec.LayerId}" }, Status = active, Route = "/api/v1/admin/metadata/layers" }],
            Publications = [new MetadataV2Layer { Metadata = new() { Id = $"publication.layer-validation.{spec.LayerId}", Name = idText }, ServiceId = serviceId, ResourceId = resourceId, StorageBindingId = bindingId, Status = active, Identifier = new() { Value = idText, IsNumeric = true }, PublicationType = FeatureLayerType, IsPrimary = true }]
        };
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
            PublicationType = FeatureLayerType,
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
