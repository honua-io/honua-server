// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Databricks.Features.FeatureStore;
using Honua.Db.Databricks.Features.FeatureStore.Services;
using Honua.Db.Databricks.Features.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.Tests.ProviderUnitSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Db.Databricks.Tests;

[Trait("Tier", "Fast")]
public sealed class DatabricksWave4Tests
{
    private static readonly ParcelsLayerFixture Layer0 = new(DataProviderNames.Databricks, "main.gis.parcels")
    {
        LayerId = 0,
        ObjectIdField = "id",
        GeometryField = "geom",
        GeometryType = MetadataV2GeometryType.Point,
        AttributeFields = [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true }],
        ConnectionName = "warehouse",
        StorageOptions = new Dictionary<string, JsonElement>
        {
            ["catalogName"] = JsonSerializer.SerializeToElement("main"),
            ["schemaName"] = JsonSerializer.SerializeToElement("gis"),
            ["tableName"] = JsonSerializer.SerializeToElement("parcels"),
            ["geometryColumn"] = JsonSerializer.SerializeToElement("geom"),
            ["primaryKeyColumn"] = JsonSerializer.SerializeToElement("id"),
            ["storageSrid"] = JsonSerializer.SerializeToElement(4326)
        }
    };

    private static DatabricksLayerMapping Mapping(params string[] attributes) => new()
    {
        LayerId = 1,
        Table = "parcels",
        Catalog = "main",
        Schema = "gis",
        GeometryColumn = "geom",
        PrimaryKeyColumn = "id",
        Srid = 4326,
        GeometryType = GeometryType.Polygon,
        AttributeColumns = attributes.Length == 0 ? ["name", "owner", "pop"] : attributes,
    };

    [UnitTest]
    public async Task BoundReader_OrphanedRequiredConnectionId_FailsClosedWithoutAmbientFallback()
    {
        using var handler = new StubHttpMessageHandler();
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://example.cloud.databricks.com") };
        var store = CreateStore(httpClient);
        var binding = Layer0.CreateBinding(store, connection: null);
        var reader = store.CreateReaderForBinding(binding);

        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.QueryAsync(0, new FeatureQuery { Limit = 5 }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.CountAsync(0, new FeatureQuery()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.QueryObjectIdsAsync(0, new FeatureQuery()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.GetExtentAsync(0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.QueryStatisticsAsync(0, new FeatureQuery
        {
            OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "id", OutStatisticFieldName = "n" }]
        }));

        Assert.Empty(handler.Requests);
    }

    [UnitTest]
    public async Task ExecuteAsync_InactiveBoundConnection_FailsClosedWithoutAmbientFallback()
    {
        using var handler = new StubHttpMessageHandler();
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://example.cloud.databricks.com") };
        var client = CreateStatementClient(httpClient);
        var connection = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.Databricks,
            Name = "inactive-warehouse",
            IsActive = false,
            IsEncrypted = false,
            ConnectionString = "Host=tenant.cloud.databricks.com;WarehouseId=wh-1;Token=dapi-tenant"
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ExecuteAsync(
            DatabricksSqlStatement.WithoutParameters("SELECT 1"),
            new DatabricksConnectionTarget(connection, connection.ConnectionId.ToString("D")),
            CancellationToken.None));

        Assert.Contains("inactive", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Requests);
    }

    [UnitTest]
    public async Task ExecuteAsync_BoundConnectionMatchingDefaultWithoutCredentials_FailsClosed()
    {
        using var handler = new StubHttpMessageHandler();
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://example.cloud.databricks.com") };
        var client = CreateStatementClient(httpClient);

        var encryptedEmpty = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.Databricks,
            Name = "encrypted-empty",
            Host = "example.cloud.databricks.com",
            DatabaseName = "wh-123",
            IsActive = true,
            IsEncrypted = true
        };
        var emptyGuidNoCredentials = new DataConnection
        {
            ConnectionId = Guid.Empty,
            Provider = DataProviderNames.Databricks,
            Name = "empty-guid",
            Host = string.Empty,
            DatabaseName = string.Empty,
            IsActive = true,
            IsEncrypted = false
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ExecuteAsync(
            DatabricksSqlStatement.WithoutParameters("SELECT 1"),
            encryptedEmpty,
            CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ExecuteAsync(
            DatabricksSqlStatement.WithoutParameters("SELECT 1"),
            emptyGuidNoCredentials,
            CancellationToken.None));

        Assert.Empty(handler.Requests);
    }

    [UnitTest]
    public void AddDatabricksFeatureProvider_DefaultConfig_DisablesRedirectsProxyAndPinsDns()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Databricks:Host"] = "https://example.cloud.databricks.com",
                ["Databricks:WarehouseId"] = "wh-123",
                ["Databricks:Token"] = "dapi-secret",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddDatabricksFeatureProvider(configuration);
        using var provider = services.BuildServiceProvider();

        var handlerFactory = provider.GetRequiredService<IHttpMessageHandlerFactory>();
        using var rootHandler = handlerFactory.CreateHandler(DatabricksServiceClientName.Default);
        HttpMessageHandler? current = rootHandler;
        while (current is DelegatingHandler delegating)
        {
            current = delegating.InnerHandler;
        }

        var socketsHandler = Assert.IsType<SocketsHttpHandler>(current);
        Assert.False(socketsHandler.AllowAutoRedirect);
        Assert.False(socketsHandler.UseProxy);
        Assert.NotNull(socketsHandler.ConnectCallback);
    }

    [UnitTest]
    public async Task CreatePinnedDnsOptions_PrivateAndMetadataDestinations_RejectedByDefault()
    {
        foreach (var blockedAddress in new[] { "127.0.0.1", "169.254.169.254", "10.0.0.1" })
        {
            var options = DatabricksOutboundGuard.CreatePinnedDnsOptions(
                allowPrivateNetworkEndpoints: false,
                hostAddressResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse(blockedAddress) }));
            using var handler = PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(options);
            using var httpClient = new HttpClient(handler);

            var ex = await Assert.ThrowsAsync<HttpRequestException>(
                () => httpClient.GetAsync("https://rebind.example/api/2.0/sql/statements/"));

            Assert.Contains(DatabricksOutboundGuard.DisallowedWorkspaceAddressMessage, ex.Message, StringComparison.Ordinal);
        }
    }

    [UnitTest]
    public void CreatePinnedDnsOptions_PrivateOptIn_KeepsRedirectsAndProxyDisabled()
    {
        var options = DatabricksOutboundGuard.CreatePinnedDnsOptions(allowPrivateNetworkEndpoints: true);
        Assert.NotNull(options.AllowUnsafeLocalUrls);
        Assert.True(options.AllowUnsafeLocalUrls!());

        using var handler = PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(options);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.NotNull(handler.ConnectCallback);
    }

    [UnitTest]
    public void BuildQueries_NonDefaultVersionContext_ThrowsNotSupported()
    {
        var mapping = Mapping();
        var branchVersion = new VersionContext { VersionId = Guid.NewGuid(), VersionName = "sde.edit_branch" };
        var query = new FeatureQuery
        {
            VersionContext = branchVersion,
            OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "owner", OutStatisticFieldName = "n" }],
        };
        var h3Query = new H3AggregationQuery { Resolution = 6 };

        var exSelect = Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildSelect(mapping, query));
        Assert.Contains("sde.edit_branch", exSelect.Message, StringComparison.Ordinal);
        Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildCount(mapping, query));
        Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildExtent(mapping, query));
        Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildObjectIds(mapping, query));
        Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildStatistics(mapping, query));
        Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildH3Aggregation(mapping, query, h3Query));

        var defaultQuery = query with { VersionContext = VersionContext.Default };
        var selectDefault = DatabricksFeatureQueryBuilder.BuildSelect(mapping, defaultQuery);
        Assert.Contains("SELECT", selectDefault.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildQueries_DistinctTrue_ThrowsNotSupported()
    {
        var mapping = Mapping();
        var query = new FeatureQuery
        {
            Distinct = true,
            OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "owner", OutStatisticFieldName = "n" }],
        };
        var h3Query = new H3AggregationQuery { Resolution = 6 };

        var exSelect = Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildSelect(mapping, query));
        Assert.Contains("Distinct", exSelect.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildCount(mapping, query));
        Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildExtent(mapping, query));
        Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildObjectIds(mapping, query));
        Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildStatistics(mapping, query));
        Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildH3Aggregation(mapping, query, h3Query));
    }

    [UnitTest]
    public void BuildStatistics_HavingOrderByLimitAndOffset_EmitsParameterizedClausesInOrder()
    {
        var mapping = Mapping("name", "owner", "pop");
        var query = new FeatureQuery
        {
            Where = "name = 'north'",
            GroupByFields = ["owner"],
            OutStatistics =
            [
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "owner",
                    OutStatisticFieldName = "owner_count"
                }
            ],
            Having =
            [
                new HavingCondition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "owner",
                    Operator = HavingComparisonOperator.GreaterThan,
                    Value = 1
                }
            ],
            OrderBy =
            [
                new OrderByClause("OWNER_COUNT", ascending: false),
                new OrderByClause("owner", ascending: true)
            ],
            Limit = 1,
            Offset = 2
        };

        var statement = DatabricksFeatureQueryBuilder.BuildStatistics(mapping, query);

        var groupAt = statement.Sql.IndexOf("GROUP BY `owner`", StringComparison.Ordinal);
        var havingAt = statement.Sql.IndexOf("HAVING COUNT(`owner`) > :having1", StringComparison.Ordinal);
        var orderAt = statement.Sql.IndexOf("ORDER BY `owner_count` DESC, `owner` ASC", StringComparison.Ordinal);
        var limitAt = statement.Sql.IndexOf("LIMIT 1", StringComparison.Ordinal);
        var offsetAt = statement.Sql.IndexOf("OFFSET 2", StringComparison.Ordinal);

        Assert.True(groupAt > 0 && havingAt > groupAt && orderAt > havingAt && limitAt > orderAt && offsetAt > limitAt, statement.Sql);
        Assert.Equal(2, statement.Parameters.Count);
        Assert.Equal("f0", statement.Parameters[0].Name);
        Assert.Equal("north", statement.Parameters[0].Value);
        Assert.Equal("having1", statement.Parameters[1].Name);
        Assert.Equal("1", statement.Parameters[1].Value);
        Assert.Equal("DOUBLE", statement.Parameters[1].Type);
    }

    [UnitTest]
    public void BuildStatistics_UndeclaredHavingOrOrderByField_ThrowsArgumentException()
    {
        var mapping = Mapping("name", "owner");
        var badHaving = new FeatureQuery
        {
            GroupByFields = ["owner"],
            OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "owner", OutStatisticFieldName = "cnt" }],
            Having = [new HavingCondition { StatisticType = StatisticType.Count, OnStatisticField = "secret_col", Operator = HavingComparisonOperator.GreaterThan, Value = 1 }]
        };
        var badOrderBy = new FeatureQuery
        {
            GroupByFields = ["owner"],
            OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "owner", OutStatisticFieldName = "cnt" }],
            OrderBy = [new OrderByClause("secret_col", ascending: true)]
        };

        Assert.Throws<ArgumentException>(() => DatabricksFeatureQueryBuilder.BuildStatistics(mapping, badHaving));
        Assert.Throws<ArgumentException>(() => DatabricksFeatureQueryBuilder.BuildStatistics(mapping, badOrderBy));
    }

    private static DatabricksStatementClient CreateStatementClient(HttpClient httpClient)
    {
        var options = Options.Create(new DatabricksOptions
        {
            Host = "https://example.cloud.databricks.com",
            WarehouseId = "wh-123",
            Token = "dapi-ambient",
            CommandTimeoutSeconds = 30,
            PollIntervalMilliseconds = 1,
        });
        return new DatabricksStatementClient(httpClient, options);
    }

    private static DatabricksFeatureStore CreateStore(HttpClient httpClient)
        => new(
            new DatabricksLayerMappingRegistry([]),
            new DatabricksFeatureDataAccess(CreateStatementClient(httpClient)),
            new LayerReadSecurityResolver(null, null, null, null));
}
