// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Crs;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed class DatumTransformSqlTests
{
    [UnitTheory]
    [InlineData("f.geometry", 4326, 3857)]
    [InlineData("f.geometry::geometry", 4269, 3857)]
    [InlineData("f.geometry", 3857, 4326)]
    public void CachedTransformExpression_MatchesTheBuiltExpression(string operand, int fromSrid, int toSrid)
    {
        var built = DatumTransformSql.BuildTransformExpression(operand, toSrid, selection: null, fromSrid);

        DatumTransformSql.CachedTransformExpression(operand, fromSrid, toSrid).Should().Be(built);
        DatumTransformSql.CachedTransformExpression(operand, fromSrid, toSrid)
            .Should().BeSameAs(DatumTransformSql.CachedTransformExpression(operand, fromSrid, toSrid));
    }

    [UnitTheory]
    [InlineData("f.geometry", 3857)]
    [InlineData("f.geometry", 4326)]
    public void CachedTransformExpressionForRuntimeSrid_MatchesTheBuiltExpression(string operand, int toSrid)
        => DatumTransformSql.CachedTransformExpressionForRuntimeSrid(operand, toSrid)
            .Should().Be(DatumTransformSql.BuildTransformExpressionForRuntimeSrid(operand, toSrid));

    [UnitTest]
    public void CachedTransformExpressionForRuntimeSrid_WhenCacheIsFull_StopsGrowing()
    {
        const string operand = "__b7_runtime_srid_test_geom";
        const int overflowSrid = 9_999_001;
        var addedKeys = new List<(string Operand, int ToSrid)>();
        try
        {
            var nextSrid = 9_000_000;
            while (DatumTransformSql.RuntimeSridTransforms.Count < DatumTransformSql.MaxCachedTransforms)
            {
                var key = (operand, nextSrid++);
                if (DatumTransformSql.RuntimeSridTransforms.TryAdd(key, "cached"))
                {
                    addedKeys.Add(key);
                }
            }

            var expected = DatumTransformSql.BuildTransformExpressionForRuntimeSrid(operand, overflowSrid);
            var first = DatumTransformSql.CachedTransformExpressionForRuntimeSrid(operand, overflowSrid);
            var second = DatumTransformSql.CachedTransformExpressionForRuntimeSrid(operand, overflowSrid);

            first.Should().Be(expected);
            second.Should().Be(expected);
            first.Should().NotBeSameAs(second);
            DatumTransformSql.RuntimeSridTransforms.Count.Should().Be(DatumTransformSql.MaxCachedTransforms);
            DatumTransformSql.RuntimeSridTransforms.ContainsKey((operand, overflowSrid)).Should().BeFalse();
        }
        finally
        {
            foreach (var key in addedKeys)
            {
                DatumTransformSql.RuntimeSridTransforms.TryRemove(key, out _);
            }
        }
    }

    [UnitTheory]
    [InlineData(4326, 2264)]
    [InlineData(4269, 4326)]
    [InlineData(3857, 4326)]
    [InlineData(2264, 2264)]
    public void BuildFilterTransformExpression_GeographicMercatorOrSameTarget_IsThePlainTransform(int toSrid, int fromSrid)
        => DatumTransformSql.BuildFilterTransformExpression("g", new DatumTransformSql.FilterTransform(fromSrid, toSrid, Selection: null))
            .Should().Be(DatumTransformSql.BuildTransformExpression("g", toSrid, selection: null, fromSrid));

    [UnitTheory]
    [InlineData(4326, 2264)]
    [InlineData(4269, 26904)]
    [InlineData(3857, 2264)]
    public void BuildFilterTransformExpression_ProjectedTarget_ClipsToTheAreaOfUseAndDensifies(int fromSrid, int toSrid)
    {
        var sql = DatumTransformSql.BuildFilterTransformExpression("g", new DatumTransformSql.FilterTransform(fromSrid, toSrid, Selection: null));

        sql.Should().StartWith("ST_Transform((SELECT CASE WHEN a.box IS NULL THEN f.g ELSE ");
        sql.Should().EndWith($", {toSrid})");
        sql.Should().Contain("ST_ClipByBox2D(").And.Contain("ST_Segmentize(").And.Contain("postgis_srs(");
        sql.Should().Contain($"WHERE r.srid = {toSrid} ");
    }

    [UnitTest]
    public void BuildFilterTransformExpression_AreaOfUseLookup_RunsOnlyWhenPostgisHasTheFunction()
    {
        var sql = DatumTransformSql.BuildFilterTransformExpression("g", new DatumTransformSql.FilterTransform(4326, 2264, Selection: null));

        sql.Should().Contain("WHERE to_regproc('postgis_srs') IS NOT NULL");
        sql.Should().Contain("query_to_xml('SELECT ");
    }

    [UnitTheory]
    [InlineData(SpatialRelationship.WithinDistance)]
    [InlineData(SpatialRelationship.BeyondDistance)]
    [InlineData(SpatialRelationship.NearestNeighbor)]
    public void BuildFilterTransformExpression_DistanceOrNearestFilter_KeepsTheWholeGeometry(SpatialRelationship relationship)
        => DatumTransformSql.BuildFilterTransformExpression(
                "g", new DatumTransformSql.FilterTransform(4326, 2264, Selection: null) { Relationship = relationship })
            .Should().Be(DatumTransformSql.BuildTransformExpression("g", 2264, selection: null, 4326));

    [UnitTest]
    public void BuildTransformExpression_NoSelection_EmitsTwoArgumentForm()
    {
        var sql = DatumTransformSql.BuildTransformExpression("geom", 4326, selection: null);

        sql.Should().Be("ST_Transform(geom, 4326)");
    }

    [UnitTest]
    public void BuildTransformExpression_SelectionWithoutPipeline_EmitsTwoArgumentForm()
    {
        var selection = new DatumTransformationSelection
        {
            Name = "identity",
            FromSrid = 4269,
            ToSrid = 4326,
            ProjPipeline = null
        };

        var sql = DatumTransformSql.BuildTransformExpression("geom", 4326, selection);

        sql.Should().Be("ST_Transform(geom, 4326)");
    }

    [UnitTest]
    public void BuildTransformExpression_SelectionWithPipeline_EmitsOperationPipelineForm()
    {
        var selection = new DatumTransformationSelection
        {
            Name = "NAD_1983_To_WGS_1984_1",
            FromSrid = 4269,
            ToSrid = 4326,
            ProjPipeline = "+proj=pipeline +step +proj=noop"
        };

        var sql = DatumTransformSql.BuildTransformExpression("geom", 4326, selection);

        sql.Should().Be("ST_TransformPipeline(geom, '+proj=pipeline +step +proj=noop', 4326)");
    }

    [UnitTest]
    public void BuildTransformExpression_ReverseSelection_InvertsPipeline()
    {
        // A reverse selection (e.g. NAD83 -> NAD27) carries the forward NADCON pipeline verbatim
        // with TransformForward=false. Emitting it as-is would shift coordinates the wrong way —
        // roughly twice the intended NADCON correction. The emitted pipeline must invert
        // the direction-sensitive hgridshift step (+inv) and reverse the step order.
        var selection = new DatumTransformationSelection
        {
            Name = "NAD_1927_To_NAD_1983_NADCON",
            FromSrid = 4326,
            ToSrid = 4269,
            ProjPipeline = "+proj=pipeline +step +proj=unitconvert +xy_in=deg +xy_out=rad +step +proj=hgridshift +grids=us_noaa_conus.tif +step +proj=unitconvert +xy_in=rad +xy_out=deg",
            TransformForward = false
        };

        var sql = DatumTransformSql.BuildTransformExpression("geom", 4269, selection);

        sql.Should().Be(
            "ST_TransformPipeline(geom, '+proj=pipeline " +
            "+step +proj=unitconvert +xy_in=rad +xy_out=deg +inv " +
            "+step +proj=hgridshift +grids=us_noaa_conus.tif +inv " +
            "+step +proj=unitconvert +xy_in=deg +xy_out=rad +inv', 4269)");
    }

    [UnitTest]
    public void BuildTransformExpression_ForwardSelection_KeepsPipelineVerbatim()
    {
        // The forward direction must be emitted exactly as catalogued (no +inv).
        var selection = new DatumTransformationSelection
        {
            Name = "NAD_1927_To_NAD_1983_NADCON",
            FromSrid = 4267,
            ToSrid = 4269,
            ProjPipeline = "+proj=pipeline +step +proj=hgridshift +grids=us_noaa_conus.tif",
            TransformForward = true
        };

        var sql = DatumTransformSql.BuildTransformExpression("geom", 4269, selection);

        sql.Should().Be("ST_TransformPipeline(geom, '+proj=pipeline +step +proj=hgridshift +grids=us_noaa_conus.tif', 4269)");
    }

    [UnitTest]
    public void BuildTransformExpression_ReverseNoopSelection_StaysNoop()
    {
        // +proj=noop is self-inverse; a reverse identity selection must stay identity.
        var selection = new DatumTransformationSelection
        {
            Name = "NAD_1983_To_WGS_1984_1",
            FromSrid = 4326,
            ToSrid = 4269,
            ProjPipeline = "+proj=noop",
            TransformForward = false
        };

        var sql = DatumTransformSql.BuildTransformExpression("geom", 4269, selection);

        sql.Should().Be("ST_SetSRID(geom, 4269)");
    }

    [UnitTest]
    public void BuildTransformExpression_PipelineWithSingleQuote_IsEscaped()
    {
        var selection = new DatumTransformationSelection
        {
            Name = "quoted",
            FromSrid = 4269,
            ToSrid = 4326,
            ProjPipeline = "a'b"
        };

        var sql = DatumTransformSql.BuildTransformExpression("geom", 4326, selection);

        sql.Should().Be("ST_TransformPipeline(geom, 'a''b', 4326)");
    }

    [UnitTheory]
    [InlineData(3857)]
    [InlineData(102100)]
    [InlineData(900913)]
    [InlineData(3785)]
    public void BuildTransformExpression_GeographicSourceToWebMercator_ClampsBeforeTransform(int toSrid)
    {
        var sql = DatumTransformSql.BuildTransformExpression("geom", toSrid, selection: null, fromSrid: 4326);

        AssertPointClamp(sql, "geom", 4326, toSrid);
    }

    [UnitTest]
    public void BuildTransformExpression_OtherGeographicSourceToWebMercator_UsesSourceSridOnClip()
    {
        var sql = DatumTransformSql.BuildTransformExpression("geom", 102100, selection: null, fromSrid: 4269);

        AssertPointClamp(sql, "geom", 4269, 102100);
    }

    [UnitTest]
    public void BuildTransformExpression_GeographicSourceToNonMercator_DoesNotClamp()
    {
        var sql = DatumTransformSql.BuildTransformExpression("geom", 4269, selection: null, fromSrid: 4326);

        sql.Should().Be("ST_Transform(geom, 4269)");
        sql.Should().NotContain("ST_ClipByBox2D");
        sql.Should().NotContain("85.0511287798066");
    }

    [UnitTest]
    public void BuildTransformExpression_ProjectedSourceToWebMercator_DoesNotClamp()
    {
        var sql = DatumTransformSql.BuildTransformExpression("geom", 3857, selection: null, fromSrid: 26911);

        sql.Should().Be("ST_Transform(geom, 3857)");
        sql.Should().NotContain("ST_ClipByBox2D");
    }

    [UnitTest]
    public void BuildTransformExpression_UnknownSourceToWebMercator_DoesNotClamp()
    {
        var sql = DatumTransformSql.BuildTransformExpression("geom", 3857, selection: null);

        sql.Should().Be("ST_Transform(geom, 3857)");
        sql.Should().NotContain("ST_ClipByBox2D");
    }

    [UnitTest]
    public void BuildTransformExpression_GeographicToWebMercator_PipelineClampsBeforeTransform()
    {
        var selection = new DatumTransformationSelection
        {
            Name = "WGS_1984_To_WebMercator",
            FromSrid = 4326,
            ToSrid = 3857,
            ProjPipeline = "+proj=pipeline +step +proj=merc"
        };

        var sql = DatumTransformSql.BuildTransformExpression("geom", 3857, selection, fromSrid: 4326);

        sql.Should().StartWith("ST_TransformPipeline(CASE ST_GeometryType(geom)");
        sql.Should().Contain("LEAST(GREATEST(ST_Y(geom), -85.0511287798066), 85.0511287798066)");
        sql.Should().Contain("'+proj=pipeline +step +proj=merc', 3857)");
    }

    [UnitTest]
    public void BuildTransformExpression_NoopToWebMercator_DoesNotClamp()
    {
        var selection = new DatumTransformationSelection
        {
            Name = "identity",
            FromSrid = 4326,
            ToSrid = 3857,
            ProjPipeline = "+proj=noop"
        };

        var sql = DatumTransformSql.BuildTransformExpression("geom", 3857, selection, fromSrid: 4326);

        sql.Should().Be("ST_SetSRID(geom, 3857)");
        sql.Should().NotContain("ST_ClipByBox2D");
    }

    [UnitTest]
    public void BuildTransformExpression_ProjectedEndpoints_ComposeExplicitDatumPipeline()
    {
        var selection = new DatumTransformationSelection
        {
            Name = "NAD_1927_To_NAD_1983_NADCON",
            FromSrid = 4267,
            ToSrid = 4269,
            Wkid = 1241,
            ProjPipeline = "+proj=pipeline +step +proj=hgridshift +grids=us_noaa_conus.tif",
            TransformForward = true
        };

        var sql = DatumTransformSql.BuildTransformExpression("geom", 26917, selection, fromSrid: 26717);

        sql.Should().Be(
            "ST_Transform(ST_TransformPipeline(ST_Transform(geom, 4267), '+proj=pipeline +step +proj=hgridshift +grids=us_noaa_conus.tif', 4269), 26917)");
        sql.Should().NotBe("ST_Transform(geom, 26917)");
    }

    [UnitTest]
    public void PostgresCrsUnitSql_MetersPerProjectedUnit_UsesAnchoredMeterWordBoundaryRegex()
    {
        var sql = PostgresCrsUnitSql.MetersPerProjectedUnit(3857);

        sql.Should().Contain(@"~ '\+units=m(\s|$)'");
        sql.Should().NotContain("ILIKE '%+units=m%'");
    }

    [UnitTheory]
    [InlineData(
        """PROJCRS["ETRS89 / UTM zone 32N",BASEGEOGCRS["ETRS89",DATUM["European Terrestrial Reference System 1989",ELLIPSOID["GRS 1980",6378137,298.257222101]],CS[ellipsoidal,2],AXIS["latitude",north],AXIS["longitude",east]],CONVERSION["UTM zone 32N",METHOD["Transverse Mercator"]],CS[Cartesian,2],AXIS["(E)",east],AXIS["(N)",north],LENGTHUNIT["metre",1]]""",
        AxisOrder.EastNorth)]
    [InlineData(
        """PROJECTEDCRS["WGS 84 / UTM zone 10N",BASEGEODCRS["WGS 84",DATUM["World Geodetic System 1984",ELLIPSOID["WGS 84",6378137,298.257223563]],CS[ellipsoidal,2],AXIS["lat",north],AXIS["lon",east]],CONVERSION["UTM zone 10N",METHOD["Transverse Mercator"]],CS[Cartesian,2],AXIS["Easting",east],AXIS["Northing",north],LENGTHUNIT["metre",1]]""",
        AxisOrder.EastNorth)]
    [InlineData(
        """PROJCS["Custom Mercator",GEOGCS["WGS 84",DATUM["WGS_1984",SPHEROID["WGS 84",6378137,298.257223563]],PRIMEM["Greenwich",0],UNIT["degree",0.0174532925199433],AXIS["Lat",NORTH],AXIS["Lon",EAST]],PROJECTION["Mercator_1SP"],PARAMETER["semi_major_axis",6378137],UNIT["metre",1],AXIS["X",EAST],AXIS["Y",NORTH]]""",
        AxisOrder.EastNorth)]
    [InlineData(
        """PROJCRS["ETRS89-extended / LAEA Europe",BASEGEOGCRS["ETRS89",DATUM["European Terrestrial Reference System 1989",ELLIPSOID["GRS 1980",6378137,298.257222101]],CS[ellipsoidal,2],AXIS["latitude",north],AXIS["longitude",east]],CONVERSION["Europe Equal Area",METHOD["Lambert Azimuthal Equal Area"]],CS[Cartesian,2],AXIS["Northing (Y)",north],AXIS["Easting (X)",east],LENGTHUNIT["metre",1]]""",
        AxisOrder.NorthEast)]
    [InlineData("""PROJCS["Krovak",GEOGCS["S-JTSK"],PROJECTION["Krovak"],UNIT["metre",1],AXIS["X",SOUTH],AXIS["Y",WEST]]""", AxisOrder.EastNorth)]
    public void PostgresCrsRegistry_TryParseAxisOrder_IgnoresInnerBaseGeographicAxesAndSemiMajorAxisParameter(
        string wkt, AxisOrder expected)
    {
        PostgresCrsRegistry.TryParseAxisOrder(wkt, out var axisOrder).Should().BeTrue();
        axisOrder.Should().Be(expected);
    }

    [UnitTheory]
    [InlineData(3035, AxisOrder.NorthEast)]
    [InlineData(2193, AxisOrder.NorthEast)]
    [InlineData(2180, AxisOrder.NorthEast)]
    [InlineData(3006, AxisOrder.NorthEast)]
    [InlineData(31466, AxisOrder.NorthEast)]
    [InlineData(25832, AxisOrder.EastNorth)]
    [InlineData(3857, AxisOrder.EastNorth)]
    public void PostgresCrsRegistry_DetermineAxisOrder_FallsBackToOfficialEpsgOrderWhenWkt1OmitsAxes(
        int epsgCode, AxisOrder expected)
    {
        const string wkt1WithoutAxes =
            """PROJCS["Projected without AXIS",GEOGCS["ETRS89",DATUM["ETRS89",SPHEROID["GRS 1980",6378137,298.257222101]],PRIMEM["Greenwich",0],UNIT["degree",0.0174532925199433]],PROJECTION["Lambert_Azimuthal_Equal_Area"],UNIT["metre",1]]""";

        PostgresCrsRegistry.DetermineAxisOrder(wkt1WithoutAxes, isGeographic: false, epsgCode)
            .Should().Be(expected);
    }

    [UnitTest]
    public void PostgresCrsRegistry_DetermineAxisOrder_PrefersExplicitWktAxesOverEpsgDefault()
    {
        const string explicitEastNorthWkt =
            """PROJCS["Override",GEOGCS["ETRS89",DATUM["ETRS89",SPHEROID["GRS 1980",6378137,298.257222101]],PRIMEM["Greenwich",0],UNIT["degree",0.0174532925199433]],PROJECTION["Lambert_Azimuthal_Equal_Area"],UNIT["metre",1],AXIS["X",EAST],AXIS["Y",NORTH]]""";

        PostgresCrsRegistry.DetermineAxisOrder(explicitEastNorthWkt, isGeographic: false, epsgCode: 3035)
            .Should().Be(AxisOrder.EastNorth);
        PostgresCrsRegistry.DetermineAxisOrder(wkt: null, isGeographic: false, epsgCode: null)
            .Should().Be(AxisOrder.EastNorth);
    }

    [UnitTest]
    public async Task PostgresCrsRegistry_NewScope_DoesNotReuseDatabaseDefinitions()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua_test;Username=honua"
            }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgreSqlServices(configuration, TestCoreSchemaMigrations.Manifest);
        services.AddSingleton<IAdoNetDatabaseConnectionProvider>(new ThrowingConnectionProvider());
        await using var provider = services.BuildServiceProvider();
        using var scope1 = provider.CreateScope();
        using var scope2 = provider.CreateScope();
        var scope1Registry = scope1.ServiceProvider.GetRequiredService<ICrsRegistry>();
        var scope2Registry = scope2.ServiceProvider.GetRequiredService<ICrsRegistry>();
        var cache = scope1.ServiceProvider.GetRequiredService<PostgresCrsRegistryCache>();

        var entry = new PostgresCrsRegistry.CrsCacheEntry(
            new CrsDefinition("http://www.opengis.net/def/crs/EPSG/0/25831", 25831, AxisOrder.EastNorth, false),
            DateTimeOffset.UtcNow);
        cache.SridCache.TryAdd(25831, entry);
        (await scope1Registry.ResolveBySridAsync(25831)).Should().Be(entry.Definition);

        var fromSecondScope = await scope2Registry.ResolveAsync("urn:ogc:def:crs:EPSG:6.9:25831");
        fromSecondScope.Should().BeNull();
    }

    private sealed class ThrowingConnectionProvider : IAdoNetDatabaseConnectionProvider
    {
        public string ProviderName => "Test";
        public bool IsHealthy => false;
        public string GetConnectionString() => string.Empty;
        public Task<System.Data.Common.DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("No database connection in unit test.");
        public Task<(System.Data.Common.DbConnection Connection, System.Data.Common.DbTransaction Transaction)> OpenTransactionAsync(
            System.Data.IsolationLevel isolationLevel = System.Data.IsolationLevel.ReadCommitted,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("No database connection in unit test.");
        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => operation();
        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => operation();
        public Task<NpgsqlConnectionLease> OpenNpgsqlConnectionAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("No database connection in unit test.");
        public Task<bool> CheckHealthAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(false);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static void AssertPointClamp(string sql, string operand, int fromSrid, int toSrid)
    {
        sql.Should().StartWith("ST_Transform(CASE ST_GeometryType(" + operand + ")");
        sql.Should().Contain("WHEN 'ST_Point' THEN CASE ST_Zmflag(" + operand + ")");
        sql.Should().Contain("LEAST(GREATEST(ST_Y(" + operand + "), -85.0511287798066), 85.0511287798066)");
        sql.Should().Contain("WHEN 'ST_MultiPoint' THEN (SELECT ST_Multi(ST_Collect(");
        sql.Should().Contain("FROM ST_Dump(" + operand + ") AS pt)");
        sql.Should().Contain(
            "ELSE ST_ClipByBox2D(" + operand + ", ST_MakeEnvelope(-180, -85.0511287798066, 180, 85.0511287798066, " + fromSrid + ")) END END, " + toSrid + ")");
    }
}
