// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Reflection;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.SqlServer;
using Honua.Db.SqlServer.Features.FeatureStore.Services;
using Honua.Db.SqlServer.Queries.Filters;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Db.SqlServer.Tests;

[Trait("Tier", "Fast")]
public sealed class SqlServerMultiDbAuditTests
{
    private const int TestLayerId = 19;

    [Fact]
    public void WrapException_TimeoutException_ReturnsTimeoutExceptionAndPreservesInnerException()
    {
        var inner = new TimeoutException("command timed out");

        var wrapped = SqlServerFeatureDataAccess.WrapException(TestLayerId, "select", inner);

        var timeout = Assert.IsType<TimeoutException>(wrapped);
        Assert.Same(inner, timeout.InnerException);
        Assert.Contains("timed out", timeout.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WrapException_SqlExceptionCommandTimeout_ReturnsTimeoutExceptionAndPreservesInnerException()
    {
        var sqlTimeout = CreateSqlException(SqlServerFeatureDataAccess.CommandTimeoutErrorNumber);

        var wrapped = SqlServerFeatureDataAccess.WrapException(TestLayerId, "select", sqlTimeout);

        var timeout = Assert.IsType<TimeoutException>(wrapped);
        Assert.Same(sqlTimeout, timeout.InnerException);
        Assert.Contains("timed out", timeout.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WrapException_SqlExceptionMultiErrorContainingTimeout_ReturnsTimeoutException()
    {
        var sqlTimeout = CreateSqlException(50000, SqlServerFeatureDataAccess.CommandTimeoutErrorNumber);

        var wrapped = SqlServerFeatureDataAccess.WrapException(TestLayerId, "count", sqlTimeout);

        var timeout = Assert.IsType<TimeoutException>(wrapped);
        Assert.Same(sqlTimeout, timeout.InnerException);
    }

    [Fact]
    public void WrapException_DbExceptionWrappingTimeout_ReturnsTimeoutExceptionAndPreservesInnerException()
    {
        var dbEx = new SyntheticDbException("transport read failed", new TimeoutException("read timeout"));

        var wrapped = SqlServerFeatureDataAccess.WrapException(TestLayerId, "extent", dbEx);

        var timeout = Assert.IsType<TimeoutException>(wrapped);
        Assert.Same(dbEx, timeout.InnerException);
    }

    [Fact]
    public void WrapException_NonTimeoutSqlException_ReturnsInvalidOperationAndPreservesInnerException()
    {
        var sqlFailure = CreateSqlException(208);

        var wrapped = SqlServerFeatureDataAccess.WrapException(TestLayerId, "select", sqlFailure);

        var invalidOp = Assert.IsType<InvalidOperationException>(wrapped);
        Assert.Same(sqlFailure, invalidOp.InnerException);
        Assert.Contains("failed", invalidOp.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("select")]
    [InlineData("count")]
    [InlineData("extent")]
    [InlineData("objectids")]
    public async Task ExecuteOperations_SqlCommandTimeout_ThrowsTimeoutExceptionPreservingInner(string operation)
    {
        var sqlTimeout = CreateSqlException(SqlServerFeatureDataAccess.CommandTimeoutErrorNumber);
        var dataAccess = CreateDataAccess(new ThrowingConnectionFactory(sqlTimeout));
        var mapping = CreateMapping(3857);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => InvokeOperationAsync(dataAccess, mapping, operation));

        Assert.Same(sqlTimeout, ex.InnerException);
    }

    [Theory]
    [InlineData("select")]
    [InlineData("count")]
    [InlineData("extent")]
    [InlineData("objectids")]
    public async Task ExecuteOperations_NonTimeoutSqlException_ThrowsInvalidOperationPreservingInner(string operation)
    {
        var sqlFailure = CreateSqlException(208);
        var dataAccess = CreateDataAccess(new ThrowingConnectionFactory(sqlFailure));
        var mapping = CreateMapping(3857);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeOperationAsync(dataAccess, mapping, operation));

        Assert.Same(sqlFailure, ex.InnerException);
    }

    [Fact]
    public void CreateCommand_BinaryAndSpatialParameters_UseVarBinaryMaxAndRespectParameterBoundaries()
    {
        var dataAccess = CreateDataAccess(new ThrowingConnectionFactory(new InvalidOperationException()));
        var wkb = CreatePointWkb(1.0, 2.0);
        var sql = "SELECT 1 WHERE [shape].STIntersects(geometry::STGeomFromWKB(@p0, 3857)) = 1 "
            + "AND [name] = @p1 "
            + "AND [shape].STIntersects(geometry::STGeomFromWKB(@p2, 3857)) = 1 "
            + "AND [shape].STIntersects(geometry::STGeomFromWKB(@p10, 3857)) = 1";
        var parameters = new List<object> { wkb, null!, null!, 3, 4, 5, 6, 7, 8, 9, null! };

        using var connection = new SqlConnection();
        using var command = dataAccess.CreateCommand(connection, new ParameterizedQuery(sql, parameters));

        Assert.Equal(SqlDbType.VarBinary, command.Parameters["@p0"].SqlDbType);
        Assert.Equal(-1, command.Parameters["@p0"].Size);
        Assert.Same(wkb, command.Parameters["@p0"].Value);

        Assert.NotEqual(SqlDbType.VarBinary, command.Parameters["@p1"].SqlDbType);
        Assert.Equal(DBNull.Value, command.Parameters["@p1"].Value);

        Assert.Equal(SqlDbType.VarBinary, command.Parameters["@p2"].SqlDbType);
        Assert.Equal(-1, command.Parameters["@p2"].Size);
        Assert.Equal(DBNull.Value, command.Parameters["@p2"].Value);

        Assert.Equal(SqlDbType.VarBinary, command.Parameters["@p10"].SqlDbType);
        Assert.Equal(-1, command.Parameters["@p10"].Size);
        Assert.Equal(DBNull.Value, command.Parameters["@p10"].Value);
    }

    [Theory]
    [InlineData(3857, 102100)]
    [InlineData(3857, 102113)]
    [InlineData(3857, 900913)]
    [InlineData(3857, 3785)]
    [InlineData(102100, 3857)]
    public void FilterTranslator_WebMercatorAlias_AcceptsAndBindsLayerStorageSrid(int layerSrid, int filterSrid)
    {
        var mapping = CreateMapping(layerSrid);
        var translator = new SqlServerFilterTranslator(mapping);
        var resource = CreateResource(layerSrid);
        var predicate = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("shape"),
            new GeometryLiteral(CreatePointWkb(0.0, 0.0), filterSrid, "POINT"));

        var fragment = translator.Translate(predicate, resource);

        Assert.Contains("geometry::STGeomFromWKB(@p0, @p1)", fragment.Sql, StringComparison.Ordinal);
        Assert.Equal(2, fragment.Parameters.Count);
        Assert.Equal(layerSrid, fragment.Parameters[1]);
    }

    [Theory]
    [InlineData(4326, 3857)]
    [InlineData(4326, 102100)]
    [InlineData(3857, 4326)]
    public void FilterTranslator_NonEquivalentCrossSrid_ThrowsNotSupported(int layerSrid, int filterSrid)
    {
        var translator = new SqlServerFilterTranslator(CreateMapping(layerSrid));
        var resource = CreateResource(layerSrid);
        var predicate = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("shape"),
            new GeometryLiteral(CreatePointWkb(0.0, 0.0), filterSrid, "POINT"));

        Assert.Throws<NotSupportedException>(() => translator.Translate(predicate, resource));
    }

    [Fact]
    public void FilterTranslator_ValueListAtMaxParameters_SucceedsAndResetsAcrossCalls()
    {
        var translator = new SqlServerFilterTranslator(CreateMapping(4326));
        var resource = CreateResource(4326);
        var literals = Enumerable.Range(0, SqlServerFilterTranslator.MaxParameters)
            .Select(i => (FilterExpression)new Literal(i, LiteralType.Number))
            .ToArray();
        var filter = new BinaryExpression(new PropertyReference("code"), BinaryOperator.In, new ValueList(literals));

        var first = translator.Translate(filter, resource);
        var second = translator.Translate(filter, resource);

        Assert.Equal(SqlServerFilterTranslator.MaxParameters, first.Parameters.Count);
        Assert.Equal(SqlServerFilterTranslator.MaxParameters, second.Parameters.Count);
    }

    [Theory]
    [InlineData("code", LiteralType.Number)]
    [InlineData("name", LiteralType.Text)]
    public void FilterTranslator_ValueListExceedingMaxParameters_ThrowsNotSupported(string fieldName, LiteralType literalType)
    {
        var translator = new SqlServerFilterTranslator(CreateMapping(4326));
        var resource = CreateResource(4326);
        var literals = Enumerable.Range(0, SqlServerFilterTranslator.MaxParameters + 1)
            .Select(i => (FilterExpression)(literalType == LiteralType.Text
                ? new Literal("v" + i, LiteralType.Text)
                : new Literal(i, LiteralType.Number)))
            .ToArray();
        var filter = new BinaryExpression(new PropertyReference(fieldName), BinaryOperator.In, new ValueList(literals));

        var ex = Assert.Throws<NotSupportedException>(() => translator.Translate(filter, resource));

        Assert.Contains("2000", ex.Message, StringComparison.Ordinal);
        Assert.Contains("2,100", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FilterTranslator_SpatialPredicateCrossingMaxParameters_ThrowsNotSupported()
    {
        var translator = new SqlServerFilterTranslator(CreateMapping(3857));
        var resource = CreateResource(3857);
        var literals = Enumerable.Range(0, SqlServerFilterTranslator.MaxParameters - 1)
            .Select(i => (FilterExpression)new Literal(i, LiteralType.Number))
            .ToArray();
        var listFilter = new BinaryExpression(new PropertyReference("code"), BinaryOperator.In, new ValueList(literals));
        var spatial = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("shape"),
            new GeometryLiteral(CreatePointWkb(0.0, 0.0), 3857, "POINT"));
        var combined = new BinaryExpression(listFilter, BinaryOperator.And, spatial);

        Assert.Throws<NotSupportedException>(() => translator.Translate(combined, resource));
    }

    private static SqlServerFeatureDataAccess CreateDataAccess(ISqlServerConnectionFactory factory)
        => new(factory, Options.Create(new SqlServerOptions()), NullLogger<SqlServerFeatureDataAccess>.Instance);

    private static Task InvokeOperationAsync(
        SqlServerFeatureDataAccess dataAccess,
        SqlServerLayerMapping mapping,
        string operation)
    {
        var query = new ParameterizedQuery("SELECT 1", []);
        return operation switch
        {
            "select" => dataAccess.ExecuteSelectAsync(mapping, query, ["name"], dataConnection: null, CancellationToken.None),
            "count" => dataAccess.ExecuteCountAsync(mapping, query, dataConnection: null, CancellationToken.None),
            "extent" => dataAccess.ExecuteExtentAsync(mapping, query, dataConnection: null, CancellationToken.None),
            "objectids" => dataAccess.ExecuteObjectIdsAsync(mapping, query, dataConnection: null, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null)
        };
    }

    private static SqlServerLayerMapping CreateMapping(int srid)
        => SqlServerLayerMapping.FromStorage(
            TestLayerId,
            new FeatureStorageMapping(
                TableName: "parcels",
                SchemaName: "dbo",
                PrimaryKeyColumn: "objectid",
                GeometryColumn: "shape",
                StorageSrid: srid));

    private static MetadataV2Object CreateResource(int srid)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-sql-parcels", Name = "Parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                PrimaryGeometryField = "shape",
                GeometryType = MetadataV2GeometryType.Point,
                SpatialReference = new MetadataV2SpatialReference { Srid = srid, Crs = $"EPSG:{srid}" }
            },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "code", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, SemanticRoles = ["geometry.primary"] }
            ]
        };

    private static byte[] CreatePointWkb(double x, double y)
    {
        var wkb = new byte[21];
        wkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1, 4), 1u);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(5, 8), x);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(13, 8), y);
        return wkb;
    }

    private static SqlException CreateSqlException(params int[] errorNumbers)
    {
        var errorCollection = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), nonPublic: true)!;
        var addMethod = typeof(SqlErrorCollection).GetMethod("Add", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var number in errorNumbers)
        {
            addMethod.Invoke(errorCollection, [CreateSqlError(number)]);
        }

        var createMethod = typeof(SqlException)
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .First(m => m.Name == "CreateException" && m.GetParameters().Length == 2);
        return (SqlException)createMethod.Invoke(null, [errorCollection, "16.0.0"])!;
    }

    private static SqlError CreateSqlError(int errorNumber)
    {
        var ctor = typeof(SqlError)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .OrderBy(c => c.GetParameters().Length)
            .First(c => c.GetParameters().Length >= 7 && c.GetParameters()[0].ParameterType == typeof(int));
        var parameters = ctor.GetParameters();
        var args = new object?[parameters.Length];
        args[0] = errorNumber;
        for (var i = 1; i < parameters.Length; i++)
        {
            args[i] = DefaultSqlErrorArg(parameters[i].ParameterType);
        }

        return (SqlError)ctor.Invoke(args);
    }

    private static object? DefaultSqlErrorArg(Type parameterType)
        => parameterType == typeof(string)
            ? string.Empty
            : parameterType.IsValueType
                ? Activator.CreateInstance(parameterType)
                : null;

    private sealed class ThrowingConnectionFactory(Exception exception) : ISqlServerConnectionFactory
    {
        public Task<SqlConnection> OpenForEditingAsync(DataConnection connection, CancellationToken cancellationToken)
            => Task.FromException<SqlConnection>(exception);

        public Task<SqlConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
            => Task.FromException<SqlConnection>(exception);
    }

    private sealed class SyntheticDbException(string message, Exception inner) : DbException(message, inner);
}
