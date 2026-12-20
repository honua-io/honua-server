// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.RegularExpressions;
using Honua.Core.Configuration;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Tiles;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.AuditLog;
using Honua.Db.Postgres.Features.Geoprocessing;
using Honua.Db.Postgres.Features.Infrastructure.Crs;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.Raster;
using Honua.Db.Postgres.Features.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NSubstitute;
using CoreParameterizedQuery = Honua.Core.Features.FeatureStore.Domain.ParameterizedQuery;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;
using FeatureQueryBuilder = Honua.Db.Postgres.Features.FeatureStore.Services.FeatureQueryBuilder;
using GeometryProcessor = Honua.Db.Postgres.Features.FeatureStore.Services.GeometryProcessor;

namespace Honua.Db.Postgres.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class AuditWave17PostgresHardeningTests
{
    private static FeatureQueryBuilder CreateQueryBuilder()
    {
        var pool = new DefaultObjectPoolProvider().Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        return new FeatureQueryBuilder(pool, new GeometryProcessor());
    }

    private static FeatureQuery CreateKnnProjectionQuery()
        => new()
        {
            SpatialReferenceSrid = 4326,
            OutFields = ["name"],
            EnforcedMaskedFields = ["secret"],
            PublicIdAttributeName = "pub_id",
            SpatialFilter = SpatialFilter.CreateKnnFilter([1, 2, 3], count: 3, returnDistance: true, srid: 4326)
        };

    private static CoreParameterizedQuery BuildDistanceQueryForFormat(string format)
    {
        var qb = CreateQueryBuilder();
        var query = CreateKnnProjectionQuery();
        return format switch
        {
            "default" => qb.BuildSelectQuery(1, query),
            "gml" => qb.BuildSelectGmlQuery(1, query),
            "geojson" => qb.BuildSelectGeoJsonQuery(1, query),
            "raw-geojson" => qb.BuildSelectRawGeoJsonQuery(1, query),
            "kml" => qb.BuildSelectKmlQuery(1, query),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
        };
    }

    [Theory]
    [InlineData("default")]
    [InlineData("gml")]
    [InlineData("geojson")]
    [InlineData("raw-geojson")]
    [InlineData("kml")]
    public void BuildSelectQuery_KnnWithDistanceAndProjection_BindsDistanceGeometryAtParameter2(string format)
    {
        var result = BuildDistanceQueryForFormat(format);

        // FeatureDataAccess.AddQueryParameters binds layerId at $1 and KNN distance geometry at $2.
        var match = Regex.Match(result.Sql, @"ST_Distance\([^,]+,\s*ST_SetSRID\(ST_GeomFromEWKB\(\$(\d+)\)");
        match.Success.Should().BeTrue($"SQL should contain ST_Distance with EWKB parameter: {result.Sql}");
        match.Groups[1].Value.Should().Be("2", $"SQL was: {result.Sql}");
    }

    [Theory]
    [InlineData(GeometryStorageType.Geography, "f.geometry::geometry")]
    [InlineData(GeometryStorageType.Bytea, "ST_SetSRID(ST_GeomFromEWKB(f.geometry), 4326)")]
    public void BuildH3TileQuery_NonGeometryStorage_UsesConvertedGeometryOperandInBboxFilter(
        GeometryStorageType storageType,
        string expectedOperand)
    {
        var qb = CreateQueryBuilder();
        var query = new FeatureQuery { SpatialReferenceSrid = 4326 };

        var result = qb.BuildH3TileQuery(
            layerId: 1,
            x: 0,
            y: 0,
            z: 0,
            resolution: 3,
            query: query,
            tileOptions: new TileOptions(),
            tileLimits: new TileLimits(),
            geometryStorageType: storageType);

        result.Sql.Should().Contain($"{expectedOperand} && ");
        result.Sql.Should().NotContain("AND f.geometry && ");
    }

    [Theory]
    [InlineData("53300")]
    [InlineData("53400")]
    [InlineData("57014")]
    [InlineData("08001")]
    [InlineData("08004")]
    public void PostgresCrsRegistry_IsTransientConnectionError_RecognizesTransientSqlStates(string sqlState)
    {
        var ex = new PostgresException("transient", "ERROR", "ERROR", sqlState);

        PostgresCrsRegistry.IsTransientConnectionError(ex).Should().BeTrue();
    }

    [UnitTest]
    public void PostgresCrsRegistry_IsTransientConnectionError_RecognizesWrappedIoAndTimeout()
    {
        var wrappedIo = new NpgsqlException("read failed", new IOException("connection reset"));
        var timeout = new TimeoutException("timed out");

        PostgresCrsRegistry.IsTransientConnectionError(wrappedIo).Should().BeTrue();
        PostgresCrsRegistry.IsTransientConnectionError(timeout).Should().BeTrue();
    }

    [UnitTest]
    public void PostgresCrsRegistry_IsTransientConnectionError_ReturnsFalseForSyntaxError()
    {
        var syntax = new PostgresException("bad sql", "ERROR", "ERROR", "42601");

        PostgresCrsRegistry.IsTransientConnectionError(syntax).Should().BeFalse();
    }

    [Theory]
    [InlineData("NaN,0,1,1")]
    [InlineData("-Infinity,0,1,1")]
    [InlineData("0,0,Infinity,1")]
    [InlineData("2,0,1,1")]
    [InlineData("0,2,1,1")]
    public void ExternalPostgisDagSource_ParseBbox_RejectsNonFiniteOrInvertedBounds(string bbox)
    {
        var act = () => ExternalPostgisDagSource.ParseBbox(bbox);

        act.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("NaN,0,1,1")]
    [InlineData("-Infinity,0,1,1")]
    [InlineData("0,0,Infinity,1")]
    [InlineData("2,0,1,1")]
    [InlineData("0,2,1,1")]
    public void HonuaLayerDagSource_BuildSpatialFilter_RejectsNonFiniteOrInvertedBounds(string bbox)
    {
        var request = new DagSourceRequest { Bbox = bbox };

        var act = () => HonuaLayerDagSource.BuildSpatialFilter(request);

        act.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("1\n0\n0\n-1\nNaN\n0")]
    [InlineData("1\nInfinity\n0\n-1\n0\n0")]
    [InlineData("1\n0\n-Infinity\n-1\n0\n0")]
    [InlineData("-1.7e308\n0\n0\n-1\n1.7e308\n0")]
    public void PostgresRasterImportService_ParseWorldFileGeoReference_RejectsNonFiniteValuesAndOverflow(string content)
    {
        var act = () => PostgresRasterImportService.ParseWorldFileGeoReference(content);

        act.Should().Throw<RasterImportRequestException>();
    }

    [Theory]
    [InlineData("99")]
    [InlineData("-1")]
    [InlineData("7")]
    [InlineData("None")]
    public void NormalizeGeometryType_RejectsNumericAndNoneValues(string raw)
    {
        var act = () => PostgreSqlLayerPublishingService.NormalizeGeometryType(raw);

        act.Should().Throw<LayerPublishingException>();
    }

    [Theory]
    [InlineData("99")]
    [InlineData("-1")]
    public void AddPostgreSqlServices_WithUndefinedGeometryValidityMode_FallsBackToDefault(string raw)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua_test;Username=honua;Password=test",
                ["Import:Limits:GeometryValidityMode"] = raw
            })
            .Build();

        var services = new ServiceCollection();
        services.AddPostgreSqlServices(configuration, TestCoreSchemaMigrations.Manifest);

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ImportLimits>().GeometryValidityMode
            .Should().Be(new ImportLimits().GeometryValidityMode);
    }

    [UnitTest]
    public void OgcWfsImportService_BuildTableName_RespectsPostgresIdentifierLimit()
    {
        var name = OgcWfsImportService.BuildTableName(new string('a', 70));

        name.Length.Should().BeLessOrEqualTo(63);
    }

    [UnitTest]
    public void PostgresAuditLogReader_AppendTimeRangeFilters_NormalizesOffsetsToUtc()
    {
        using var command = new NpgsqlCommand();
        var sql = new StringBuilder();
        var filter = new AuditLogFilter
        {
            From = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.FromHours(2)),
            To = new DateTimeOffset(2026, 1, 2, 10, 0, 0, TimeSpan.FromHours(-5))
        };

        PostgresAuditLogReader.AppendTimeRangeFilters(filter, sql, command);

        ((DateTimeOffset)command.Parameters["from"].Value!).Offset.Should().Be(TimeSpan.Zero);
        ((DateTimeOffset)command.Parameters["to"].Value!).Offset.Should().Be(TimeSpan.Zero);
    }

    [UnitTest]
    public async Task SecureConnectionResolver_DiagnoseConnectionAsync_PropagatesTenantMismatchWithoutUpdatingHealth()
    {
        var connection = DataConnection.CreateWithSecretReference(
            name: "tenant-a-db",
            host: "db.example.com",
            port: 5432,
            databaseName: "analytics",
            username: "app",
            secretRef: "env:TEST_SECRET",
            secretType: "environment",
            createdBy: "test");
        connection.TenantId = "tenant-a";

        var registry = Substitute.For<ISecureConnectionRegistry>();
        registry.GetConnectionByNameAsync("tenant-a-db", Arg.Any<CancellationToken>())
            .Returns(connection);
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns("tenant-b");

        var resolver = new SecureConnectionResolver(
            registry,
            Substitute.For<IConnectionEncryptionService>(),
            Substitute.For<IRequestSecretReferenceResolver>(),
            NullLogger<SecureConnectionResolver>.Instance,
            tenantContext: tenantContext);

        var act = () => resolver.DiagnoseConnectionAsync("tenant-a-db");

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        await registry.DidNotReceiveWithAnyArgs()
            .UpdateHealthStatusAsync(default!, default, default);
    }

    [UnitTest]
    public async Task SecureConnectionResolver_DiagnoseConnectionAsync_PropagatesCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var registry = Substitute.For<ISecureConnectionRegistry>();
        registry.GetConnectionByNameAsync("db", Arg.Any<CancellationToken>())
            .Returns<Task<DataConnection?>>(_ => throw new OperationCanceledException(cts.Token));

        var resolver = new SecureConnectionResolver(
            registry,
            Substitute.For<IConnectionEncryptionService>(),
            Substitute.For<IRequestSecretReferenceResolver>(),
            NullLogger<SecureConnectionResolver>.Instance);

        var act = () => resolver.DiagnoseConnectionAsync("db", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
