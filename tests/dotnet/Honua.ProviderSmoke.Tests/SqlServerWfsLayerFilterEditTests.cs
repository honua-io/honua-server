// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.SqlServer;
using Honua.Db.SqlServer.Features.FeatureStore.Services;
using Honua.TestKit;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.ProviderSmoke.Tests;

[Trait("Provider", "SqlServer")]
[Protocol(ProtocolNames.Wfs20)]
public sealed class SqlServerWfsLayerFilterEditTests : IClassFixture<SqlServerProviderWebAppFixture>, IAsyncLifetime
{
    private const string ServiceName = "sqlwfs";
    private const string ResourceId = "res-sqlwfs";
    private const string BindingId = "binding-sqlwfs";
    private const string AlphaLayerName = "alpha_layer";
    private const string BravoLayerName = "bravo_layer";
    private const string AlphaTypeName = "sqlwfs:sqlwfs_rows_10";
    private const string BravoTypeName = "sqlwfs:sqlwfs_rows_11";
    private const string AlphaResourceId = "sqlwfs.sqlwfs_rows_10";
    private const string BravoResourceId = "sqlwfs.sqlwfs_rows_11";
    private const string SqlWfsNamespace = "http://honua.io/wfs/sqlwfs";
    private const int AlphaLayerId = 10;
    private const int BravoLayerId = 11;
    private static readonly string[] Capabilities = ["Query", "Create", "Update", "Delete"];

    private readonly SqlServerProviderWebAppFixture _sqlServer;
    private readonly WebAppFixture _webApp = new();
    private string _tableName = string.Empty;

    public SqlServerWfsLayerFilterEditTests(SqlServerProviderWebAppFixture sqlServer)
    {
        _sqlServer = sqlServer;
    }

    public async Task InitializeAsync()
    {
        _tableName = $"wfs_filter_{Guid.NewGuid():N}";
        await CreateAndSeedTableAsync();

        var connectionId = Guid.NewGuid();
        var graph = BuildTwoLayerGraph(connectionId);
        var secretResolver = new FixedSecretResolver(_sqlServer.SecureConnectionString);

        _webApp.OverrideConfiguration(new Dictionary<string, string?>
        {
            ["SqlServer:EnableTransactionalEditing"] = "true",
        });
        _webApp.ConfigureServices(services => ConfigureSqlServerServices(services, graph, secretResolver));

        await _webApp.InitializeAsync();
        await RegisterSecretConnectionAsync(connectionId);
    }

    private static void ConfigureSqlServerServices(
        IServiceCollection services,
        MetadataV2Graph graph,
        FixedSecretResolver secretResolver)
    {
        services.RemoveAll<IMetadataV2GraphProvider>();
        services.RemoveAll<IMetadataV2GraphStore>();
        var graphProvider = new TestMetadataV2GraphProvider(graph);
        services.AddSingleton(graphProvider);
        services.AddSingleton<IMetadataV2GraphProvider>(sp => sp.GetRequiredService<TestMetadataV2GraphProvider>());
        services.AddSingleton<IMetadataV2GraphStore>(sp => sp.GetRequiredService<TestMetadataV2GraphProvider>());
        services.Replace(ServiceDescriptor.Singleton<ISecureConnectionResolver>(secretResolver));

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SqlServer:EnableTransactionalEditing"] = "true",
            })
            .Build();
        Honua.Db.SqlServer.ServiceCollectionExtensions.AddSqlServerFeatureProvider(services, config);
        services.Replace(ServiceDescriptor.Scoped<SqlServerFeatureDataAccess>(static sp =>
            new SqlServerFeatureDataAccess(
                sp.GetRequiredService<ISqlServerConnectionFactory>(),
                sp.GetRequiredService<IOptions<SqlServerOptions>>(),
                sp.GetRequiredService<ILogger<SqlServerFeatureDataAccess>>())
            {
                HasPrivateSecretsEndpoint = static () => true,
            }));
    }

    public async Task DisposeAsync()
    {
        try
        {
            await _webApp.DisposeAsync();
        }
        finally
        {
            await DropTableAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(ProtocolNames.Wfs20, "Transaction")]
    public async Task WfsInsert_RespectsAddressedLayerFilter()
    {
        var allowedBody = await PostTransactionAsync(
            $"<wfs:Insert><{AlphaTypeName} xmlns:sqlwfs=\"{SqlWfsNamespace}\"><sqlwfs:name>Alpha</sqlwfs:name></{AlphaTypeName}></wfs:Insert>");
        allowedBody.Should().Contain("<wfs:totalInserted>1</wfs:totalInserted>", allowedBody);
        (await CountRowsWhereAsync("name", "Alpha")).Should().Be(2);

        var refusedBody = await PostTransactionAsync(
            $"<wfs:Insert><{AlphaTypeName} xmlns:sqlwfs=\"{SqlWfsNamespace}\"><sqlwfs:name>Bravo</sqlwfs:name></{AlphaTypeName}></wfs:Insert>");
        refusedBody.Should().NotContain("<wfs:totalInserted>1</wfs:totalInserted>", refusedBody);
        (await CountRowsWhereAsync("name", "Bravo")).Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(ProtocolNames.Wfs20, "Transaction")]
    public async Task WfsUpdate_RespectsAddressedLayerFilter()
    {
        var hiddenBody = await PostTransactionAsync($"""
            <wfs:Update typeName="{AlphaTypeName}" xmlns:sqlwfs="{SqlWfsNamespace}">
              <wfs:Property><wfs:ValueReference>name</wfs:ValueReference><wfs:Value>Alpha</wfs:Value></wfs:Property>
              <fes:Filter><fes:ResourceId rid="{AlphaResourceId}.2"/></fes:Filter>
            </wfs:Update>
            """);
        hiddenBody.Should().Contain("<wfs:totalUpdated>0</wfs:totalUpdated>", hiddenBody);
        (await CountRowsWhereAsync("name", "Bravo")).Should().Be(1);

        var visibleBody = await PostTransactionAsync($"""
            <wfs:Update typeName="{AlphaTypeName}" xmlns:sqlwfs="{SqlWfsNamespace}">
              <wfs:Property><wfs:ValueReference>tag</wfs:ValueReference><wfs:Value>updated</wfs:Value></wfs:Property>
              <fes:Filter><fes:ResourceId rid="{AlphaResourceId}.1"/></fes:Filter>
            </wfs:Update>
            """);
        visibleBody.Should().Contain("<wfs:totalUpdated>1</wfs:totalUpdated>", visibleBody);
        (await CountRowsWhereAsync("tag", "updated")).Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(ProtocolNames.Wfs20, "Transaction")]
    public async Task WfsDelete_RespectsAddressedLayerFilter()
    {
        var hiddenBody = await PostTransactionAsync($"""
            <wfs:Delete typeName="{AlphaTypeName}" xmlns:sqlwfs="{SqlWfsNamespace}">
              <fes:Filter><fes:ResourceId rid="{AlphaResourceId}.2"/></fes:Filter>
            </wfs:Delete>
            """);
        hiddenBody.Should().Contain("<wfs:totalDeleted>0</wfs:totalDeleted>", hiddenBody);
        (await CountRowsWhereAsync("name", "Bravo")).Should().Be(1);

        var visibleBody = await PostTransactionAsync($"""
            <wfs:Delete typeName="{BravoTypeName}" xmlns:sqlwfs="{SqlWfsNamespace}">
              <fes:Filter><fes:ResourceId rid="{BravoResourceId}.2"/></fes:Filter>
            </wfs:Delete>
            """);
        visibleBody.Should().Contain("<wfs:totalDeleted>1</wfs:totalDeleted>", visibleBody);
        (await CountRowsWhereAsync("name", "Bravo")).Should().Be(0);
    }

    private async Task<string> PostTransactionAsync(string actions)
    {
        var xml = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0">
              {{actions}}
            </wfs:Transaction>
            """;
        using var content = new StringContent(xml, Encoding.UTF8, "application/xml");
        using var response = await _webApp.Client.PostAsync("/wfs", content);
        return await response.Content.ReadAsStringAsync();
    }

    private MetadataV2Graph BuildTwoLayerGraph(Guid connectionId)
    {
        var anonymous = new AccessPolicy { AllowAnonymous = true, AllowAnonymousWrite = true };
        var builder = new TestMetadataV2GraphBuilder();
        builder
            .AddConnection(connectionId.ToString(), "sqlwfs-conn", MetadataV2ConnectionType.Database, "sqlserver")
            .AddResource(ResourceId, "sqlwfs_rows", MetadataV2ObjectType.FeatureDataset, fields: BuildFields(), accessPolicy: anonymous, spatial: BuildSpatial())
            .AddStorageBinding(BindingId, ResourceId, $"dbo.{_tableName}", connectionId: connectionId.ToString(), storageLayerId: AlphaLayerId, options: BuildBindingOptions())
            .AddService("svc-sqlwfs", ServiceName, route: "/wfs", protocols: MetadataV2ServiceProtocols.All, accessPolicy: anonymous, options: BuildServiceOptions())
            .AddPublication("pub-sqlwfs-alpha", serviceId: "svc-sqlwfs", resourceId: ResourceId, layerIndex: AlphaLayerId, storageBindingId: BindingId, serviceLocalId: AlphaLayerName, publicationType: MetadataV2LayerType.OgcCollection)
            .AddPublication("pub-sqlwfs-bravo", serviceId: "svc-sqlwfs", resourceId: ResourceId, layerIndex: BravoLayerId, storageBindingId: BindingId, serviceLocalId: BravoLayerName, publicationType: MetadataV2LayerType.OgcCollection);

        return ApplyLayerFilters(builder.Build());
    }

    private static MetadataV2Field[] BuildFields() =>
    [
        new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
        new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = true, SemanticRoles = ["geometry.primary", "geometry"] },
        new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true },
        new MetadataV2Field { Name = "tag", Type = MetadataV2FieldType.String, Nullable = true },
    ];

    private static MetadataV2ObjectSpatial BuildSpatial() => new()
    {
        SpatialReference = MetadataV2SpatialReference.Wgs84,
        GeometryType = MetadataV2GeometryType.Point,
        PrimaryGeometryField = "shape",
    };

    private static Dictionary<string, JsonElement> BuildBindingOptions() => new()
    {
        ["primaryKeyColumn"] = JsonSerializer.SerializeToElement("objectid"),
        ["geometryColumn"] = JsonSerializer.SerializeToElement("shape"),
    };

    private static Dictionary<string, JsonElement> BuildServiceOptions() => new()
    {
        ["capabilities"] = JsonSerializer.SerializeToElement(Capabilities),
    };

    private static MetadataV2Graph ApplyLayerFilters(MetadataV2Graph graph) => graph with
    {
        Publications = [.. graph.Publications.Select(static layer => layer.Metadata.Id switch
        {
            "pub-sqlwfs-alpha" => layer with { PermanentFilter = new MetadataV2PermanentFilter { Expression = "name = 'Alpha'" } },
            "pub-sqlwfs-bravo" => layer with { PermanentFilter = new MetadataV2PermanentFilter { Expression = "name = 'Bravo'" } },
            _ => layer,
        })],
    };

    private async Task RegisterSecretConnectionAsync(Guid connectionId)
    {
        var registry = _webApp.GetService<ISecureConnectionRegistry>();
        var builder = new SqlConnectionStringBuilder(_sqlServer.SecureConnectionString);
        var hostPort = builder.DataSource.Split(',', 2);
        var port = hostPort.Length > 1 && int.TryParse(hostPort[1], out var parsedPort) ? parsedPort : 1433;
        var connection = DataConnection.CreateWithSecretReference(
            name: $"sqlwfs-{connectionId:N}",
            host: hostPort[0],
            port: port,
            databaseName: string.IsNullOrWhiteSpace(builder.InitialCatalog) ? "master" : builder.InitialCatalog,
            username: builder.UserID,
            secretRef: "aws:secretsmanager:test",
            secretType: "aws",
            createdBy: "test",
            sslRequired: true,
            sslMode: SslMode.VerifyFull);
        connection.ConnectionId = connectionId;
        connection.Provider = "sqlserver";
        await registry.CreateConnectionAsync(connection);
    }

    private async Task CreateAndSeedTableAsync()
    {
        await using var connection = new SqlConnection(_sqlServer.SecureConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, $"""
            CREATE TABLE [dbo].[{_tableName}] (
                [objectid] bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
                [shape] geometry NULL,
                [name] nvarchar(64) NULL,
                [tag] nvarchar(64) NULL
            );
            INSERT INTO [dbo].[{_tableName}] ([shape], [name], [tag]) VALUES
                (geometry::STGeomFromText('POINT(0 0)', 4326), N'Alpha', N'initial'),
                (geometry::STGeomFromText('POINT(1 1)', 4326), N'Bravo', N'initial');
            """);
    }

    private async Task DropTableAsync()
    {
        if (string.IsNullOrEmpty(_tableName))
        {
            return;
        }

        await using var connection = new SqlConnection(_sqlServer.SecureConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, $"DROP TABLE IF EXISTS [dbo].[{_tableName}]");
    }

    private async Task<int> CountRowsWhereAsync(string column, string value)
    {
        await using var connection = new SqlConnection(_sqlServer.SecureConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM [dbo].[{_tableName}] WHERE [{column}] = @value";
        command.Parameters.AddWithValue("@value", value);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class FixedSecretResolver(string connectionString) : ISecureConnectionResolver
    {
        public Task<string> ResolveConnectionStringAsync(string connectionName, CancellationToken cancellationToken = default)
            => Task.FromResult(connectionString);

        public Task<string> ResolveConnectionStringAsync(Guid connectionId, CancellationToken cancellationToken = default)
            => Task.FromResult(connectionString);

        public Task<string> ResolvePrivateSqlServerSecretAsync(DataConnection binding, CancellationToken cancellationToken = default)
            => Task.FromResult(connectionString);

        public Task<bool> TestConnectionHealthAsync(string connectionName, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<IReadOnlyList<string>> GetAvailableConnectionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);
    }
}
