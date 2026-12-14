// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using DuckDB.NET.Data;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Db.DuckDB.Features.FeatureStore;
using Honua.Db.DuckDB.Features.FeatureStore.Services;
using Honua.Db.DuckDB.Features.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.DuckDB.Tests;

[Trait("Tier", "Fast")]
public sealed class DuckDBWave4Tests
{
    private const int TestLayerId = 0;

    private static DuckDBLayerMapping CreateMapping() => new()
    {
        LayerId = TestLayerId,
        TableName = "parcels",
        GeometryColumn = "geom",
        ObjectIdColumn = "id",
        Srid = SpatialConstants.DefaultSrid,
        AttributeColumns = ["name", "area", "type", "observed_at"]
    };

    [UnitTest]
    public void CreateReaderForBinding_NonManagedBindingWithLayerDiscriminatorColumn_ThrowsInvalidOperationException()
    {
        var registry = new DuckDBLayerRegistry([CreateMapping()]);
        var connectionProvider = new DuckDBConnectionProvider(
            "Data Source=:memory:",
            static (_, _) => Task.CompletedTask,
            NullLogger<DuckDBConnectionProvider>.Instance);
        var store = new DuckDBFeatureStore(
            new DuckDBFeatureQueryBuilder(registry),
            new DuckDBFeatureDataAccess(connectionProvider, registry, performanceMonitor: null, NullLogger<DuckDBFeatureDataAccess>.Instance),
            new DuckDBFeatureCacheManager(registry),
            new LayerReadSecurityResolver(null, null, null, null),
            registry: registry);

        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-parcels", Name = "Parcels" },
            SpatialReference = MetadataV2SpatialReference.Wgs84
        };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "Parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry, Nullable = false, SemanticRoles = ["geometry.primary"] },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }
            ]
        };
        var storageBinding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "binding-parcels", Name = "binding-parcels" },
            ResourceId = resource.Metadata.Id,
            ConnectionId = string.Empty,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = "parcels",
            StorageLayerId = TestLayerId
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-parcels", Name = "Parcels" },
            ServiceId = service.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            StorageBindingId = storageBinding.Metadata.Id,
            Identifier = new MetadataV2LayerIdentifier { Value = "0", IsNumeric = true }
        };
        var storageMapping = new FeatureStorageMapping(
            TableName: "parcels",
            PrimaryKeyColumn: "id",
            GeometryColumn: "geom",
            StorageSrid: SpatialConstants.DefaultSrid,
            LayerDiscriminatorColumn: "layer_id",
            LayerDiscriminatorValue: TestLayerId);
        var binding = new FeatureProviderBinding(
            service,
            resource,
            publication,
            storageBinding,
            storageMapping,
            TestLayerId,
            store,
            Connection: null);

        var ex = Assert.Throws<InvalidOperationException>(() => store.CreateReaderForBinding(binding));
        Assert.Contains("layer_id", ex.Message, StringComparison.Ordinal);
        Assert.Contains("shared-table discriminator", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public void FromStorage_WithLayerDiscriminatorColumn_ThrowsArgumentException()
    {
        var storage = new FeatureStorageMapping(
            TableName: "shared_parcels",
            PrimaryKeyColumn: "id",
            GeometryColumn: "geom",
            StorageSrid: SpatialConstants.DefaultSrid,
            LayerDiscriminatorColumn: "layer_id",
            LayerDiscriminatorValue: TestLayerId);

        var ex = Assert.Throws<ArgumentException>(() => DuckDBLayerMapping.FromStorage(TestLayerId, storage, ["name"]));
        Assert.Contains("layer_id", ex.Message, StringComparison.Ordinal);
        Assert.Contains("shared-table discriminator", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public void BuildQueries_NonDefaultVersionContext_ThrowsNotSupported()
    {
        var builder = new DuckDBFeatureQueryBuilder(new DuckDBLayerRegistry([CreateMapping()]));
        var branchVersion = new VersionContext { VersionId = Guid.NewGuid(), VersionName = "sde.edit_branch" };
        var query = new FeatureQuery
        {
            VersionContext = branchVersion,
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "id",
                OutStatisticFieldName = "cnt"
            })
        };
        var dateBin = new DateBinDefinition { BinField = "observed_at", CalendarUnit = "day" };
        var bin = new BinDefinition { Field = "area", Type = BinType.FixedInterval, IntervalSize = 100 };
        var h3 = new H3AggregationQuery { Resolution = 6 };

        var ex = Assert.Throws<NotSupportedException>(() => builder.BuildSelectQuery(TestLayerId, query));
        Assert.Contains("sde.edit_branch", ex.Message, StringComparison.Ordinal);
        Assert.Throws<NotSupportedException>(() => builder.BuildProjectedPointQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildObjectIdsQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildCountQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildOptimizedSelectQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildSelectGeoJsonQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildOptimizedSelectGeoJsonQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildExtentQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildTemporalExtentQuery(TestLayerId, "observed_at", TemporalPropertyType.DateTime, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildStatisticsQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildTopFeaturesQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildDateBinsQuery(TestLayerId, query, dateBin));
        Assert.Throws<NotSupportedException>(() => builder.BuildBinsQuery(TestLayerId, query, bin));
        Assert.Throws<NotSupportedException>(() => builder.BuildH3AggregationQuery(TestLayerId, query, h3));

        var defaultResult = builder.BuildSelectQuery(TestLayerId, query with { VersionContext = VersionContext.Default });
        Assert.Contains("SELECT", defaultResult.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildQueries_DistinctTrue_ThrowsNotSupported()
    {
        var builder = new DuckDBFeatureQueryBuilder(new DuckDBLayerRegistry([CreateMapping()]));
        var query = new FeatureQuery
        {
            Distinct = true,
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "id",
                OutStatisticFieldName = "cnt"
            })
        };
        var dateBin = new DateBinDefinition { BinField = "observed_at", CalendarUnit = "day" };
        var bin = new BinDefinition { Field = "area", Type = BinType.FixedInterval, IntervalSize = 100 };
        var h3 = new H3AggregationQuery { Resolution = 6 };

        var ex = Assert.Throws<NotSupportedException>(() => builder.BuildSelectQuery(TestLayerId, query));
        Assert.Contains("Distinct", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<NotSupportedException>(() => builder.BuildProjectedPointQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildObjectIdsQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildCountQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildOptimizedSelectQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildSelectGeoJsonQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildOptimizedSelectGeoJsonQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildExtentQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildTemporalExtentQuery(TestLayerId, "observed_at", TemporalPropertyType.DateTime, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildStatisticsQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildTopFeaturesQuery(TestLayerId, query));
        Assert.Throws<NotSupportedException>(() => builder.BuildDateBinsQuery(TestLayerId, query, dateBin));
        Assert.Throws<NotSupportedException>(() => builder.BuildBinsQuery(TestLayerId, query, bin));
        Assert.Throws<NotSupportedException>(() => builder.BuildH3AggregationQuery(TestLayerId, query, h3));
    }

    [UnitTest]
    public async Task BuildStatisticsQuery_HavingOrderByLimitAndOffset_FiltersAndPaginatesInDuckDb()
    {
        var builder = new DuckDBFeatureQueryBuilder(new DuckDBLayerRegistry([CreateMapping()]));
        var query = new FeatureQuery
        {
            GroupByFields = ImmutableArray.Create("type"),
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "id",
                OutStatisticFieldName = "cnt"
            }),
            Having = ImmutableArray.Create(new HavingCondition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "id",
                Operator = HavingComparisonOperator.GreaterThan,
                Value = 1
            }),
            OrderBy = ImmutableArray.Create(
                new OrderByClause("cnt", ascending: false),
                new OrderByClause("type", ascending: true)),
            Limit = 1,
            Offset = 1
        };

        var parameterized = builder.BuildStatisticsQuery(TestLayerId, query);

        var groupAt = parameterized.Sql.IndexOf("GROUP BY \"type\"", StringComparison.Ordinal);
        var havingAt = parameterized.Sql.IndexOf("HAVING COUNT(\"id\") > $1", StringComparison.Ordinal);
        var orderAt = parameterized.Sql.IndexOf("ORDER BY \"cnt\" DESC, \"type\" ASC", StringComparison.Ordinal);
        var limitAt = parameterized.Sql.IndexOf("LIMIT $2", StringComparison.Ordinal);
        var offsetAt = parameterized.Sql.IndexOf("OFFSET $3", StringComparison.Ordinal);

        Assert.True(groupAt > 0 && havingAt > groupAt && orderAt > havingAt && limitAt > orderAt && offsetAt > limitAt, parameterized.Sql);
        Assert.Equal(new object[] { 1d, 1, 1 }, parameterized.WhereParameters.ToArray());

        // Execute the generated SQL on a real in-memory DuckDB table to prove HAVING + LIMIT + OFFSET semantics.
        await using var connection = new DuckDBConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = """
                CREATE TABLE "parcels" (id BIGINT, type VARCHAR);
                INSERT INTO "parcels" VALUES
                    (1, 'alpha'), (2, 'alpha'), (3, 'alpha'),
                    (4, 'beta'), (5, 'beta'),
                    (6, 'gamma');
                """;
            await setup.ExecuteNonQueryAsync();
        }

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = parameterized.Sql;
        for (var i = 0; i < parameterized.WhereParameters.Count; i++)
        {
            var parameter = cmd.CreateParameter();
            parameter.Value = parameterized.WhereParameters[i];
            cmd.Parameters.Add(parameter);
        }

        var rows = new List<(string Type, long Count)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        // 'gamma' (count=1) filtered out by HAVING > 1; 'alpha' (3) skipped by OFFSET 1; 'beta' (2) returned by LIMIT 1.
        var row = Assert.Single(rows);
        Assert.Equal("beta", row.Type);
        Assert.Equal(2L, row.Count);
    }

    [UnitTest]
    public void BuildCommands_WithResourceLimits_EmitsMemoryThreadsAndTempSizeBeforeLockConfiguration()
    {
        var limits = new DuckDBResourceLimits
        {
            MemoryLimit = "512MB",
            Threads = 2,
            MaxTempDirectorySize = "256MB"
        };

        var commands = DuckDBConnectionLockdown.BuildCommands(["/data/parcels.parquet"], "/var/tmp/honua.tmp", limits)
            .Select(command => command.Sql)
            .ToList();

        var memoryAt = commands.IndexOf("SET memory_limit = '512MB'");
        var threadsAt = commands.IndexOf("SET threads = 2");
        var tempAt = commands.IndexOf("SET max_temp_directory_size = '256MB'");
        var lockAt = commands.IndexOf("SET lock_configuration = true");

        Assert.True(memoryAt >= 0 && threadsAt > memoryAt && tempAt > threadsAt && lockAt > tempAt, string.Join(" | ", commands));
    }

    [UnitTest]
    public async Task Bootstrap_WithResourceLimits_AppliesAndLocksResourceSettingsInDuckDb()
    {
        var limits = DuckDBResourceLimits.ForManagedInstance(new DuckDBOptions
        {
            MemoryLimit = "256MiB",
            Threads = 2,
            MaxTempDirectorySize = "128MiB"
        });
        using var bootstrap = new DuckDBSpatialBootstrap(
            extensionPath: null,
            additionalExtensions: [],
            connectionSettingCommands: [],
            externalSourcePlans: [],
            logger: NullLogger<DuckDBSpatialBootstrap>.Instance,
            resourceLimits: limits);

        await using var connection = new DuckDBConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await bootstrap.EnsureSpatialExtensionAsync(connection, CancellationToken.None);

        var threads = await ReadSettingAsync(connection, "threads");
        var memoryLimit = await ReadSettingAsync(connection, "memory_limit");
        var maxTemp = await ReadSettingAsync(connection, "max_temp_directory_size");
        var locked = await DuckDBConnectionLockdown.IsLockedAsync(connection, CancellationToken.None);

        Assert.Equal("2", threads);
        Assert.Contains("256", memoryLimit, StringComparison.Ordinal);
        Assert.Contains("128", maxTemp, StringComparison.Ordinal);
        Assert.True(locked);
    }

    [UnitTest]
    public void DuckDBOptionsValidator_ResourceLimits_ValidatesAndAppliesManagedDefaults()
    {
        var defaults = DuckDBResourceLimits.ForManagedInstance(new DuckDBOptions());
        Assert.Equal(DuckDBResourceLimits.DefaultManagedMemoryLimit, defaults.MemoryLimit);
        Assert.Equal(DuckDBResourceLimits.DefaultManagedThreads, defaults.Threads);
        Assert.Equal(DuckDBResourceLimits.DefaultManagedMaxTempDirectorySize, defaults.MaxTempDirectorySize);

        var invalid = new DuckDBOptions
        {
            MemoryLimit = "512MB; SET enable_external_access = true",
            Threads = 0,
            MaxTempDirectorySize = "unlimited"
        };

        var errors = DuckDBOptionsValidator.Validate(invalid);
        Assert.Contains(errors, error => error.Contains("MemoryLimit", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("Threads", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("MaxTempDirectorySize", StringComparison.Ordinal));
    }

    private static async Task<string> ReadSettingAsync(DuckDBConnection connection, string name)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT current_setting('{name}')";
        var result = await cmd.ExecuteScalarAsync();
        return Convert.ToString(result, CultureInfo.InvariantCulture) ?? string.Empty;
    }
}
