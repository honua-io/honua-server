// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Text.Json;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.SqlServer.Features.FeatureStore;
using Honua.Db.SqlServer.Features.FeatureStore.Services;
using Microsoft.Data.SqlClient;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Db.SqlServer.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SqlServerRowEditorTests
{
    private static readonly GeometryFactory _factory =
        NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(srid: 4326);

    [Fact]
    public void BuildValues_ColumnInBothPreservedAndExplicitRemovals_DoesNotNullColumn()
    {
        var layer = BuildLayer(["name", "secret_tag"]);
        var feature = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "Updated")) with
        {
            PreserveOmittedMaskedAttributes = true,
            PreservedAttributeNames = ["secret_tag"],
            ExplicitAttributeRemovals = ["secret_tag"]
        };
        using var command = new SqlCommand();

        var columns = SqlServerRowEditor.BuildValues(command, layer, FeatureEditOperation.Update(feature));

        Assert.NotNull(columns);
        Assert.Contains("[name]", columns!.Keys);
        Assert.DoesNotContain("[secret_tag]", columns.Keys);
    }

    [Fact]
    public void BuildValues_OmittedMaskedColumnExplicitlyRemovedAndNotPreserved_EmitsLiteralNull()
    {
        var layer = BuildLayer(["name", "notes"]);
        var feature = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "Updated")) with
        {
            PreserveOmittedMaskedAttributes = true,
            PreservedAttributeNames = [],
            ExplicitAttributeRemovals = ["notes"]
        };
        using var command = new SqlCommand();

        var columns = SqlServerRowEditor.BuildValues(command, layer, FeatureEditOperation.Update(feature));

        Assert.NotNull(columns);
        Assert.Equal("NULL", columns!["[notes]"]);
        Assert.DoesNotContain(command.Parameters.Cast<SqlParameter>(), p => p.Value == DBNull.Value);
    }

    [Fact]
    public void BuildValues_NullAndJsonNullValues_EmitLiteralNullWithoutParameters()
    {
        var layer = BuildLayer(["binary_col", "xml_col"]);
        using var jsonDoc = JsonDocument.Parse("null");
        var attrs = ImmutableDictionary<string, object?>.Empty
            .Add("binary_col", null)
            .Add("xml_col", jsonDoc.RootElement.Clone());
        var feature = Feature.Create(1, null, attrs) with { PreserveOmittedGeometry = true };
        using var command = new SqlCommand();

        var columns = SqlServerRowEditor.BuildValues(command, layer, FeatureEditOperation.Update(feature));

        Assert.NotNull(columns);
        Assert.Equal("NULL", columns!["[binary_col]"]);
        Assert.Equal("NULL", columns["[xml_col]"]);
        Assert.Empty(command.Parameters);
    }

    [Fact]
    public void ReadFeatureRow_MixedCaseReaderColumnName_MatchesReadSnapshotStateToken()
    {
        var reader = Substitute.For<IDataRecord>();
        reader.FieldCount.Returns(3);
        reader.IsDBNull(0).Returns(true);
        reader.GetName(1).Returns("Name");
        reader.IsDBNull(1).Returns(false);
        reader.GetValue(1).Returns("Alpha");
        reader.GetName(2).Returns("StatusCode");
        reader.IsDBNull(2).Returns(true);

        var locked = SqlServerRowEditor.ReadFeatureRow(7, reader);
        var fromSelect = Feature.Create(
            7,
            null,
            ImmutableDictionary<string, object?>.Empty
                .Add("Name", "Alpha")
                .Add("StatusCode", null));

        Assert.True(locked.Attributes.ContainsKey("Name"));
        Assert.True(locked.Attributes.ContainsKey("StatusCode"));
        Assert.Equal(FeatureStateToken.Compute(fromSelect), FeatureStateToken.Compute(locked));
    }

    [Fact]
    public void BindGeometry_EwkbPointZmWithSrid_Emits2dOgcWkb()
    {
        var input = CreatePointWkb(new PointWkbSpec
        {
            RawType = 0xE0000001u,
            Srid = 4326u,
            Ordinates = 4,
            X = -157.85,
            Y = 21.31
        });
        AssertBound2dPoint(input);
    }

    [Theory]
    [InlineData(1001u, 3)] // ISO PointZ
    [InlineData(2001u, 3)] // ISO PointM
    [InlineData(3001u, 4)] // ISO PointZM
    public void BindGeometry_Iso3dOrMeasuredPointWkb_Emits2dOgcWkb(uint rawType, int ordinates)
    {
        var input = CreatePointWkb(new PointWkbSpec
        {
            RawType = rawType,
            Ordinates = ordinates,
            X = -157.85,
            Y = 21.31
        });
        AssertBound2dPoint(input);
    }

    private static void AssertBound2dPoint(byte[] input)
    {
        var mapping = BuildMapping(SqlServerGeometryColumnType.Geometry);
        using var command = new SqlCommand();

        var sql = SqlServerRowEditor.BindGeometry(command, mapping, input);

        Assert.Equal("geometry::STGeomFromWKB(@shape,@srid)", sql);
        var bound = Assert.IsType<byte[]>(command.Parameters["@shape"].Value);
        Assert.Equal(1 + sizeof(uint) + (2 * sizeof(double)), bound.Length);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(bound.AsSpan(1, sizeof(uint))));
        var parsed = (Point)new WKBReader().Read(bound);
        Assert.Equal(-157.85, parsed.X, precision: 6);
        Assert.Equal(21.31, parsed.Y, precision: 6);
        Assert.True(double.IsNaN(parsed.Z));
        Assert.Equal(4326, command.Parameters["@srid"].Value);
    }

    [Fact]
    public void BindGeometry_Geography3dClockwisePolygon_Emits2dCcwOgcWkb()
    {
        var polygon = _factory.CreatePolygon(
        [
            new CoordinateZ(0, 0, 10),
            new CoordinateZ(0, 1, 20),
            new CoordinateZ(1, 1, 30),
            new CoordinateZ(1, 0, 40),
            new CoordinateZ(0, 0, 10)
        ]);
        var wkb3d = new WKBWriter(ByteOrder.LittleEndian, handleSRID: true, emitZ: true).Write(polygon);
        var mapping = BuildMapping(SqlServerGeometryColumnType.Geography);
        using var command = new SqlCommand();

        var sql = SqlServerRowEditor.BindGeometry(command, mapping, wkb3d);

        Assert.Equal("geography::STGeomFromWKB(@shape,@srid)", sql);
        var bound = Assert.IsType<byte[]>(command.Parameters["@shape"].Value);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(bound.AsSpan(1, sizeof(uint))));
        var parsed = (Polygon)new WKBReader().Read(bound);
        Assert.True(Orientation.IsCCW(parsed.ExteriorRing.CoordinateSequence));
        Assert.All(parsed.Coordinates, c => Assert.True(double.IsNaN(c.Z)));
    }

    [Fact]
    public void TryToDbValue_ScientificNotationAndLargeNumbers_ReturnsDoubleWithoutOverflow()
    {
        using var huge = JsonDocument.Parse("1e30");
        using var negHuge = JsonDocument.Parse("-2.5e40");
        using var tiny = JsonDocument.Parse("1e-35");
        using var exactDec = JsonDocument.Parse("123.45");
        using var integer = JsonDocument.Parse("42");

        Assert.Equal(1e30d, Assert.IsType<double>(SqlServerRowEditor.TryToDbValue(huge.RootElement)));
        Assert.Equal(-2.5e40d, Assert.IsType<double>(SqlServerRowEditor.TryToDbValue(negHuge.RootElement)));
        Assert.Equal(1e-35d, Assert.IsType<double>(SqlServerRowEditor.TryToDbValue(tiny.RootElement)));
        Assert.Equal(123.45m, Assert.IsType<decimal>(SqlServerRowEditor.TryToDbValue(exactDec.RootElement)));
        Assert.Equal(42L, Assert.IsType<long>(SqlServerRowEditor.TryToDbValue(integer.RootElement)));
    }

    [Theory]
    [InlineData("{\"nested\":1}")]
    [InlineData("[1,2,3]")]
    public void BuildValues_NonScalarJsonElement_ReturnsNullValidationFailure(string json)
    {
        var layer = BuildLayer(["name"]);
        using var doc = JsonDocument.Parse(json);
        var feature = Feature.Create(
            1,
            null,
            ImmutableDictionary<string, object?>.Empty.Add("name", doc.RootElement.Clone()));
        using var command = new SqlCommand();

        var columns = SqlServerRowEditor.BuildValues(command, layer, FeatureEditOperation.Create(feature));

        Assert.Null(columns);
    }

    public static TheoryData<int> PerRowErrorCodes =>
        [241, 242, 245, 257, 515, 544, 547, 2601, 2627, 2628, 6522, 8114, 8115, 8152];

    public static TheoryData<int> TransientOrConnectionErrorCodes => [1205, 4060, 18456, -2];

    [Theory]
    [MemberData(nameof(PerRowErrorCodes))]
    public void IsPerRowSqlError_ConstraintGeometryIdentityAndConversionCodes_ReturnsTrue(int errorNumber)
        => Assert.True(SqlServerFeatureStore.IsPerRowSqlError(errorNumber));

    [Theory]
    [MemberData(nameof(TransientOrConnectionErrorCodes))]
    public void IsPerRowSqlError_TransientOrConnectionCodes_ReturnsFalse(int errorNumber)
        => Assert.False(SqlServerFeatureStore.IsPerRowSqlError(errorNumber));

    [Theory]
    [InlineData(6522)]
    [InlineData(544)]
    [InlineData(245)]
    [InlineData(241)]
    [InlineData(242)]
    [InlineData(8114)]
    [InlineData(8115)]
    [InlineData(257)]
    public async Task ExecuteBatchAsync_PerRowSqlErrorWithHealthyTransaction_RollsBackSavepointAndContinuesPartialBatch(int sqlError)
    {
        var session = new FakeEditSession(
            execute: op => op.Feature!.Value.Id == 2
                ? throw new FakeSqlErrorException(sqlError)
                : Task.FromResult(EditOperationResult.Success(op.Feature!.Value.Id)));
        var batch = FeatureEditBatch.Create(
            creates: [FeatureWithId(1), FeatureWithId(2), FeatureWithId(3)],
            rollbackOnFailure: false);

        var result = await SqlServerFeatureStore.ExecuteBatchAsync(session, batch, CancellationToken.None);

        Assert.False(result.WasRolledBack);
        Assert.Equal([true, false, true], result.CreateResults.Select(r => r.IsSuccess).ToArray());
        Assert.Equal(1, session.SavepointRollbackCount);
        Assert.Equal(0, session.FullRollbackCount);
    }

    [Theory]
    [InlineData(3930)]
    [InlineData(3903)]
    public Task ExecuteBatchAsync_UncommittableTransactionInPartialBatch_FallsBackToFullRollbackWithout500(int rollbackError)
        => AssertUncommittableRollbackAsync(rollbackError, FeatureEditBatch.Create(
            creates: [FeatureWithId(1), FeatureWithId(2), FeatureWithId(3)],
            rollbackOnFailure: false));

    [Theory]
    [InlineData(3930)]
    [InlineData(3903)]
    public Task ExecuteBatchAsync_UncommittableTransactionWithRollbackOnFailure_FallsBackToFullRollbackWithout500(int rollbackError)
        => AssertUncommittableRollbackAsync(rollbackError, FeatureEditBatch.Create(
            creates: [FeatureWithId(1), FeatureWithId(2), FeatureWithId(3)],
            rollbackOnFailure: true));

    private static async Task AssertUncommittableRollbackAsync(int rollbackError, FeatureEditBatch batch)
    {
        var executedIds = new List<long>();
        var session = new FakeEditSession(
            execute: op =>
            {
                executedIds.Add(op.Feature!.Value.Id);
                return op.Feature!.Value.Id == 2
                    ? throw new FakeSqlErrorException(6522)
                    : Task.FromResult(EditOperationResult.Success(op.Feature!.Value.Id));
            },
            rollbackSavepoint: _ => throw new FakeSqlErrorException(rollbackError));

        var result = await SqlServerFeatureStore.ExecuteBatchAsync(session, batch, CancellationToken.None);

        Assert.True(result.WasRolledBack);
        Assert.Equal([1L, 2L], executedIds);
        Assert.True(session.IsTransactionAborted);
        Assert.Equal(1, session.FullRollbackCount);
        Assert.All(result.CreateResults, r => Assert.False(r.IsSuccess));
    }

    [Fact]
    public void BuildMutationBatchSql_WrapsStatementWithOutputTable()
    {
        var sql = SqlServerRowEditor.BuildMutationBatchSql("DELETE FROM [dbo].[parcels] OUTPUT DELETED.[objectid] INTO @edited WHERE [objectid] = @id");

        Assert.Equal(
            "DECLARE @edited TABLE (id bigint); DELETE FROM [dbo].[parcels] OUTPUT DELETED.[objectid] INTO @edited WHERE [objectid] = @id; SELECT id FROM @edited;",
            sql);
    }

    [Fact]
    public void BuildVisibilityCheckSql_WithPolicy_UsesQuotedTableLockHintsAndParameters()
    {
        var layer = new SqlServerEditLayer(
            BuildMapping(SqlServerGeometryColumnType.Geometry),
            ["name"],
            new Honua.Core.Queries.Filters.SqlFragment("[scope] = @p0", ["visible"]));

        var sql = SqlServerRowEditor.BuildVisibilityCheckSql(layer);

        Assert.Equal(
            "SELECT 1 FROM [dbo].[parcels] WITH (UPDLOCK,HOLDLOCK) WHERE [objectid] = @id AND ([scope] = @p0)",
            sql);
    }

    [Fact]
    public void BuildReadLockedSql_WithGeometryAndAttributes_QuotesIdentifiersAndAppendsPolicy()
    {
        var layer = new SqlServerEditLayer(
            BuildMapping(SqlServerGeometryColumnType.Geometry),
            ["name", "status"],
            new Honua.Core.Queries.Filters.SqlFragment("[scope] = @p0", ["visible"]));

        var sql = SqlServerRowEditor.BuildReadLockedSql(layer);

        Assert.Equal(
            "SELECT [shape].STAsBinary(), [name], [status] FROM [dbo].[parcels] WITH (UPDLOCK,HOLDLOCK) WHERE [objectid] = @id AND ([scope] = @p0)",
            sql);
    }

    private static Feature FeatureWithId(long id)
        => Feature.Create(id, null, ImmutableDictionary<string, object?>.Empty);

    private static SqlServerEditLayer BuildLayer(IReadOnlyList<string> attributes)
        => new(BuildMapping(SqlServerGeometryColumnType.Geometry), attributes, Policy: null);

    private static SqlServerLayerMapping BuildMapping(SqlServerGeometryColumnType columnType)
    {
        var providerOptions = new Dictionary<string, string>
        {
            [SqlServerProviderOptions.GeometryType] = columnType == SqlServerGeometryColumnType.Geography ? "geography" : "geometry"
        };
        var storage = new LayerStorageMapping(
            TableName: "parcels",
            SchemaName: "dbo",
            CatalogName: null,
            DatabaseName: null,
            PrimaryKeyColumn: "objectid",
            GeometryColumn: "shape",
            StorageSrid: 4326,
            ProviderOptions: providerOptions);
        return SqlServerLayerMapping.FromStorage(1, storage);
    }

    private sealed record PointWkbSpec
    {
        public required uint RawType { get; init; }
        public uint? Srid { get; init; }
        public required int Ordinates { get; init; }
        public required double X { get; init; }
        public required double Y { get; init; }
    }

    private static byte[] CreatePointWkb(PointWkbSpec spec)
    {
        var headerSize = 1 + sizeof(uint) + (spec.Srid.HasValue ? sizeof(uint) : 0);
        var wkb = new byte[headerSize + (spec.Ordinates * sizeof(double))];
        wkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1), spec.RawType);
        var offset = 5;
        if (spec.Srid is { } srid)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(offset), srid);
            offset += sizeof(uint);
        }
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(offset), spec.X);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(offset + 8), spec.Y);
        for (var i = 2; i < spec.Ordinates; i++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(offset + (i * 8)), 10.5 + i);
        }
        return wkb;
    }

    private sealed class FakeSqlErrorException(int number) : DbException($"SQL error {number}")
    {
        public int Number { get; } = number;
    }

    private sealed class FakeEditSession(
        Func<FeatureEditOperation, Task<EditOperationResult>> execute,
        Func<string, Task>? rollbackSavepoint = null) : SqlServerFeatureStore.ISqlServerEditSession
    {
        public bool IsTransactionAborted { get; private set; }
        public int SavepointRollbackCount { get; private set; }
        public int FullRollbackCount { get; private set; }

        public Task SaveAsync(string name, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<EditOperationResult> ExecuteRowAsync(FeatureEditOperation operation, CancellationToken cancellationToken)
            => execute(operation);

        public Task RollbackSavepointAsync(string name, CancellationToken cancellationToken)
        {
            SavepointRollbackCount++;
            return rollbackSavepoint is not null ? rollbackSavepoint(name) : Task.CompletedTask;
        }

        public Task RollbackTransactionAsync(CancellationToken cancellationToken)
        {
            if (!IsTransactionAborted)
            {
                IsTransactionAborted = true;
                FullRollbackCount++;
            }
            return Task.CompletedTask;
        }

        public int? ExtractSqlErrorNumber(Exception ex) => ex is FakeSqlErrorException fake ? fake.Number : null;
    }
}
