// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Honua.Core.Features.AnomalyDetection.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.AnomalyDetection;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.GeometryService;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.Scene;
using Honua.Db.Postgres.Features.Share;
using Honua.Db.Postgres.Features.Styling;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using NSubstitute;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class AuditFix_Postgres_Tests
{
    // --- PG-01: PostgresSceneFeatureSource pagination counts raw DB rows and tracks last objectid ---

    [Fact]
    public async Task PostgresSceneFeatureSource_ReadBatchRowsAsync_CountsRawRowsAndAdvancesLastKeyAcrossNullGeometries()
    {
        const int pageSize = 1_000;
        var pointWkb = CreatePointWkb(10.0, 20.0);

        // Page 1: 1 valid row, 1 empty/unparseable WKB row, 998 NULL-geometry rows (total raw rows == pageSize)
        var mixedRows = new List<(long Id, byte[]? Wkb)>(pageSize)
        {
            (1L, pointWkb),
            (2L, Array.Empty<byte>())
        };
        for (var id = 3L; id <= pageSize; id++)
        {
            mixedRows.Add((id, null));
        }

        await using var mixedReader = new SceneBatchDbDataReader(mixedRows);
        var mixedBatch = await PostgresSceneFeatureSource.ReadBatchRowsAsync(
            mixedReader,
            initialLastKey: 0,
            attributeFields: [],
            documentStoreKeyField: null,
            CancellationToken.None);

        mixedBatch.Features.Should().HaveCount(1);
        mixedBatch.RawRowCount.Should().Be(pageSize);
        mixedBatch.LastObjectId.Should().Be(pageSize);
        PostgresSceneFeatureSource.AdvancePagination(mixedBatch, pageSize)
            .Should().Be((pageSize, true));

        // Page 2: all 1,000 rows have NULL geometry — must still advance cursor and keep paginating
        var allNullRows = new List<(long Id, byte[]? Wkb)>(pageSize);
        for (var id = 1_001L; id <= 2_000L; id++)
        {
            allNullRows.Add((id, null));
        }

        await using var allNullReader = new SceneBatchDbDataReader(allNullRows);
        var allNullBatch = await PostgresSceneFeatureSource.ReadBatchRowsAsync(
            allNullReader,
            initialLastKey: pageSize,
            attributeFields: [],
            documentStoreKeyField: null,
            CancellationToken.None);

        allNullBatch.Features.Should().BeEmpty();
        allNullBatch.RawRowCount.Should().Be(pageSize);
        allNullBatch.LastObjectId.Should().Be(2_000L);
        PostgresSceneFeatureSource.AdvancePagination(allNullBatch, pageSize)
            .Should().Be((2_000L, true));

        // Page 3: short final page stops pagination
        var shortRows = new List<(long Id, byte[]? Wkb)>
        {
            (2_001L, pointWkb),
            (2_002L, null)
        };

        await using var shortReader = new SceneBatchDbDataReader(shortRows);
        var shortBatch = await PostgresSceneFeatureSource.ReadBatchRowsAsync(
            shortReader,
            initialLastKey: 2_000L,
            attributeFields: [],
            documentStoreKeyField: null,
            CancellationToken.None);

        shortBatch.Features.Should().HaveCount(1);
        shortBatch.RawRowCount.Should().Be(2);
        shortBatch.LastObjectId.Should().Be(2_002L);
        PostgresSceneFeatureSource.AdvancePagination(shortBatch, pageSize)
            .Should().Be((2_002L, false));
    }

    // --- PG-02: WKT UNIT[...] fallback regex (production constant + SQL) ---

    [Theory]
    [InlineData("""PROJCS["NAD83 / Texas Central (ftUS)",UNIT["US survey foot",0.3048006096012192]]""", "0.3048006096012192")]
    [InlineData("""PROJCS["NAD83 / Texas Central (ftUS)",GEOGCS["NAD83",UNIT["degree",0.0174532925199433]],UNIT["US survey foot",0.3048006096012192,AUTHORITY["EPSG","9003"]],AXIS["X",EAST],AXIS["Y",NORTH],AUTHORITY["EPSG","2277"]]""", "0.3048006096012192")]
    [InlineData("""PROJCS["WGS 84 / Pseudo-Mercator",UNIT["metre",1,AUTHORITY["EPSG","9001"]],AUTHORITY["EPSG","3857"]]""", "1")]
    public void PostgresGeometryOperationService_WktUnitFallbackRegex_ExtractsLinearUnitFactor(string srtext, string expectedFactor)
    {
        PostgresGeometryOperationService.WktUnitFallbackRegex.Should().NotContain(@"\\[");
        PostgresGeometryOperationService.CrsMetricsSql.Should().Contain(PostgresGeometryOperationService.WktUnitFallbackRegex);

        var match = Regex.Match(srtext, PostgresGeometryOperationService.WktUnitFallbackRegex);
        match.Success.Should().BeTrue();
        match.Groups[1].Value.Should().Be(expectedFactor);
    }

    // --- PG-03: BuildProjectedPointQuery excludes NULL and empty geometries ---

    [Fact]
    public void BuildProjectedPointQuery_PlainAndRasterGrid_ExcludesNullAndEmptyGeometries()
    {
        var builder = CreateQueryBuilder();

        var plain = builder.BuildProjectedPointQuery(1, new FeatureQuery());
        plain.Sql.Should().Contain("geometry IS NOT NULL AND NOT ST_IsEmpty(geometry)");

        var gridded = builder.BuildProjectedPointQuery(1, new FeatureQuery
        {
            RasterPointGrid = new RasterPointGrid { OriginX = 0, OriginY = 0, CellWidth = 1, CellHeight = 1 }
        });
        gridded.Sql.Should().Contain("geometry IS NOT NULL AND NOT ST_IsEmpty(geometry)");
    }

    // --- PG-09: Encoded binary attribute fields deduplication & ExcludeAttributes / empty OutFields ---

    [Fact]
    public void BuildSelectGeobufQuery_DeduplicatesCaseVariantOutFields()
    {
        var builder = CreateQueryBuilder();
        var resource = CreateResource();

        var query = builder.BuildSelectGeobufQuery(
            resource,
            1,
            new FeatureQuery { OutFields = ["name", "NAME", "population", "Population"] });

        Regex.Count(query.Sql, "AS \"name\"").Should().Be(1);
        Regex.Count(query.Sql, "AS \"population\"").Should().Be(1);
    }

    [Fact]
    public void GetEncodedBinaryAttributeFields_HonorsExcludeAttributesAndExplicitEmptyOutFields()
    {
        var resource = CreateResource();

        FeatureQueryBuilder.GetEncodedBinaryAttributeFields(resource, new FeatureQuery { ExcludeAttributes = true })
            .Should().BeEmpty();

        FeatureQueryBuilder.GetEncodedBinaryAttributeFields(resource, new FeatureQuery { OutFields = ImmutableArray<string>.Empty })
            .Should().BeEmpty();
    }

    // --- PG-04, PG-05, PG-06: PostgresVersionManager convergent geometry rebase, DeleteUpdate rebase, and optimistic guards ---

    [Fact]
    public void PostgresVersionManager_ClassifyOverlap_ConvergentGeometryEdit_EmitsRebaseMergeAndGuardedSql()
    {
        var row = new PostgresVersionManager.OverlapRow
        {
            LayerId = 7,
            ObjectId = 42,
            BranchOp = 2,
            DefaultOp = 2,
            DefaultMatchesBase = false,
            BaseAttrs = """{"a":1}""",
            DefaultAttrs = """{"a":1}""",
            VersionAttrs = """{"a":1}""",
            BaseGeom = "POINT(0 0)",
            DefaultGeom = "POINT(1 1)",
            VersionGeom = "POINT(1 1)"
        };

        var (conflict, merge) = PostgresVersionManager.ClassifyOverlap(row, VersionConflictDetection.ByAttribute);

        conflict.Should().BeNull();
        merge.Should().NotBeNull();
        merge!.DefaultChangedFields.Should().BeEmpty();
        merge.MergeDefaultGeometry.Should().BeFalse();
        merge.DefaultAttributesJson.Should().Be("""{"a":1}""");
        merge.DefaultGeometryWkt.Should().Be("POINT(1 1)");

        var mergeSql = PostgresVersionManager.BuildFieldMergeUpdateSql(
            "honua.features",
            hasAttrPatch: false,
            mergeDefaultGeometry: false);

        mergeSql.Should().Contain("base_attributes = f.attributes, base_geometry = f.geometry");
        mergeSql.Should().NotContain("@patch");
        mergeSql.Should().NotContain(", geometry = f.geometry");
        mergeSql.Should().Contain("f.attributes IS NOT DISTINCT FROM @expected_default_attrs::jsonb");
        mergeSql.Should().Contain("ST_AsText(f.geometry) IS NOT DISTINCT FROM @expected_default_geom");
    }

    [Fact]
    public void PostgresVersionManager_BuildTakeVersionRebaseSql_IncludesDeleteOpAndOptimisticDefaultGuards()
    {
        var sql = PostgresVersionManager.BuildTakeVersionRebaseSql("honua.features");

        sql.Should().Contain("ve.operation IN (1, 2, 3)");
        sql.Should().Contain("f.attributes IS NOT DISTINCT FROM @expected_default_attrs::jsonb");
        sql.Should().Contain("ST_AsText(f.geometry) IS NOT DISTINCT FROM @expected_default_geom");
    }

    // --- PG-07: PostgresOgcApiFeaturesCollectionSink DDL quoting & 63-byte index naming ---

    [Fact]
    public void PostgresOgcApiFeaturesCollectionSink_BuildEnsureTargetSql_QuotesIdentifiersAndCapsIndexNameAt63Bytes()
    {
        var sql = PostgresOgcApiFeaturesCollectionSink.BuildEnsureTargetSql("public", "Buildings");
        sql.Should().Contain("""CREATE TABLE IF NOT EXISTS "public"."Buildings" (""");
        sql.Should().Contain("""CREATE INDEX IF NOT EXISTS "buildings_geometry_gix" ON "public"."Buildings" USING GIST (geometry);""");
        sql.Should().NotContain("lower(");

        var longTable = "a" + new string('b', 54);
        var longSql = PostgresOgcApiFeaturesCollectionSink.BuildEnsureTargetSql("public", longTable);
        var indexMatch = Regex.Match(longSql, """CREATE INDEX IF NOT EXISTS "([^"]+)" ON """);
        indexMatch.Success.Should().BeTrue();
        indexMatch.Groups[1].Value.Length.Should().BeLessOrEqualTo(63);
    }

    [Fact]
    public void PostgresOgcApiFeaturesCollectionSink_BuildGeometryIndexName_CapsAt63BytesAndStaysDeterministic()
    {
        var shortName = PostgresOgcApiFeaturesCollectionSink.BuildGeometryIndexName("Buildings");
        shortName.Should().Be("buildings_geometry_gix");
        shortName.Length.Should().BeLessOrEqualTo(63);

        var longTableA = "a" + new string('b', 54);
        var longTableB = "a" + new string('b', 53) + "c";
        var idxA1 = PostgresOgcApiFeaturesCollectionSink.BuildGeometryIndexName(longTableA);
        var idxA2 = PostgresOgcApiFeaturesCollectionSink.BuildGeometryIndexName(longTableA);
        var idxB = PostgresOgcApiFeaturesCollectionSink.BuildGeometryIndexName(longTableB);

        idxA1.Length.Should().BeLessOrEqualTo(63);
        idxA1.Should().Be(idxA2);
        idxA1.Should().NotBe(idxB);
    }

    // --- PG-10: PostgresTemporalHistoryStore scopes all DEFAULT history queries to version_id IS NULL ---

    [Fact]
    public void PostgresTemporalHistoryStore_AllDefaultQueries_FilterVersionIdIsNull()
    {
        PostgresTemporalHistoryStore.GetFeatureRevisionsSql.Should().Contain("version_id IS NULL");
        Regex.Count(PostgresTemporalHistoryStore.GetChangesInWindowSql, "version_id IS NULL").Should().Be(2);
        PostgresTemporalHistoryStore.CountChangedFeaturesSql.Should().Contain("version_id IS NULL");
        PostgresTemporalHistoryStore.ResolveTimestampCheckpointSql.Should().Contain("version_id IS NULL");
        PostgresTemporalHistoryStore.ResolveAttributionCheckpointSql.Should().Contain("version_id IS NULL");
    }

    // --- PG-11: PostgresFieldProfilingService uses ::double precision and guards non-finite values ---

    [Fact]
    public void PostgresFieldProfilingService_NumericQueries_UseDoublePrecisionAndExcludeNonFinite()
    {
        var valuesSql = PostgresFieldProfilingService.BuildNumericValuesSql("honua.features", "metric");
        var statsSql = PostgresFieldProfilingService.BuildProfileStatsSql("honua.features", "metric", isNumeric: true);

        foreach (var sql in new[] { valuesSql, statsSql })
        {
            sql.Should().Contain("::double precision");
            sql.Should().NotContain("::numeric");
            sql.Should().Contain("'NaN'::double precision");
            sql.Should().Contain("'Infinity'::double precision");
            sql.Should().Contain("'-Infinity'::double precision");
        }
    }

    // --- PG-14: ILIKE escaping ---

    [Fact]
    public void PostgresGeoServicesMigrationEvidenceStore_EscapeLikePattern_EscapesWildcardsAndBackslash()
    {
        var escaped = PostgresGeoServicesMigrationEvidenceStore.EscapeLikePattern(@"https://example.com/foo_bar%baz\qux");
        escaped.Should().Be(@"https://example.com/foo\_bar\%baz\\qux");
    }

    // --- PG-15: Sub-microsecond PeriodStart truncation & UTC normalization ---

    [Fact]
    public void PostgresShareTrafficStore_TruncateToPostgresMicrosecondUtc_RemovesSubMicrosecondTicksAndNormalizesOffset()
    {
        var withSubMicro = new DateTimeOffset(2026, 6, 1, 2, 0, 0, TimeSpan.FromHours(2)).AddTicks(7);
        var truncated = PostgresShareTrafficStore.TruncateToPostgresMicrosecondUtc(withSubMicro);

        truncated.Offset.Should().Be(TimeSpan.Zero);
        (truncated.Ticks % TimeSpan.TicksPerMicrosecond).Should().Be(0);
        truncated.Should().Be(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
    }

    // --- GADV-02: PostgresVersionManager.DeleteAsync acquires _versionLock before touching DB ---

    [Fact]
    public async Task PostgresVersionManager_DeleteAsync_WhenVersionLockHeld_ThrowsVersionLockedExceptionBeforeOpeningDb()
    {
        var versionId = Guid.NewGuid();
        var versionLock = new InProcessVersionLock();
        var connectionProvider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        connectionProvider
            .OpenConnectionAsync(Arg.Any<CancellationToken>())
            .Returns<Task<DbConnection>>(_ => throw new InvalidOperationException("DB_OPENED_WITHOUT_VERSION_LOCK"));

        var manager = new PostgresVersionManager(connectionProvider, schemaName: null, versionLock: versionLock);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = versionLock.RunExclusiveAsync(
            new VersionLockRequest("honua.versioning", versionId, TimeSpan.FromMinutes(1)),
            async _ =>
            {
                entered.SetResult();
                await release.Task;
                return true;
            },
            CancellationToken.None);

        await entered.Task;
        try
        {
            Func<Task> act = () => manager.DeleteAsync(versionId, CancellationToken.None);
            await act.Should().ThrowAsync<VersionLockedException>();
        }
        finally
        {
            release.SetResult();
            await holder;
        }
    }

    // --- PG-12 & PG-13: PostgresAnomalyAnalyzer filters NaN/Infinity and skips ST_Transform when declaredSrid == 0 ---

    [Fact]
    public async Task PostgresAnomalyAnalyzer_DeclaredSridZeroAndNumericField_SkipsStTransformAndFiltersNonFinite()
    {
        var executedSql = new List<string>();
        var connectionProvider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        connectionProvider
            .OpenConnectionAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<DbConnection>(new RecordingDbConnection(executedSql)));

        var analyzer = new PostgresAnomalyAnalyzer(connectionProvider, NullLogger<PostgresAnomalyAnalyzer>.Instance);
        var request = new AnomalyAnalysisRequest(
            TableName: "parcels",
            LayerName: "parcels",
            GeometryColumn: "geom",
            DeclaredSrid: 0,
            AttributeColumns: [new AnomalyFieldDescriptor("metric", AnomalyFieldDataType.Numeric)],
            ObjectIdColumn: "objectid",
            MaxSampleFeatures: 5,
            ScanLimit: 100);

        var report = await analyzer.AnalyzeAsync(request, CancellationToken.None);

        report.Should().NotBeNull();
        executedSql.Should().NotContain(sql => sql.Contains("ST_Transform(", StringComparison.OrdinalIgnoreCase));
        executedSql.Should().Contain(sql =>
            sql.Contains("STDDEV_POP(", StringComparison.OrdinalIgnoreCase) &&
            sql.Contains("'NaN'::double precision", StringComparison.Ordinal));
    }

    private static FeatureQueryBuilder CreateQueryBuilder()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        return new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);
    }

    private static MetadataV2Object CreateResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "resource:parcels", Name = "parcels" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry, SemanticRoles = ["geometry.primary"] }
            ],
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "geom"
            }
        };

    private sealed class RecordingDbConnection(List<string> executedSql) : DbConnection
    {
        private string _connectionString = string.Empty;
        [AllowNull]
        public override string ConnectionString { get => _connectionString; set => _connectionString = value ?? string.Empty; }
        public override string Database => "test";
        public override string DataSource => "test";
        public override string ServerVersion => "16";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new RecordingDbCommand(executedSql);
    }

    private sealed class RecordingDbCommand(List<string> executedSql) : DbCommand
    {
        private readonly RecordingDbParameterCollection _parameters = new();
        private string _commandText = string.Empty;
        [AllowNull]
        public override string CommandText { get => _commandText; set => _commandText = value ?? string.Empty; }
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() { executedSql.Add(CommandText); return 0; }
        public override object? ExecuteScalar()
        {
            executedSql.Add(CommandText);
            return CommandText.StartsWith("SELECT COUNT(*) FROM (SELECT 1 FROM", StringComparison.Ordinal) ? 20L : 0L;
        }
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new RecordingDbParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            executedSql.Add(CommandText);
            return new EmptyDbDataReader();
        }
    }

    private sealed class RecordingDbParameter : DbParameter
    {
        private string _parameterName = string.Empty;
        private string _sourceColumn = string.Empty;
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        [AllowNull]
        public override string ParameterName { get => _parameterName; set => _parameterName = value ?? string.Empty; }
        public override int Size { get; set; }
        [AllowNull]
        public override string SourceColumn { get => _sourceColumn; set => _sourceColumn = value ?? string.Empty; }
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }
        public override void ResetDbType() { }
    }

    private sealed class RecordingDbParameterCollection : DbParameterCollection
    {
        private readonly List<object> _items = [];
        public override int Count => _items.Count;
        public override object SyncRoot => _items;
        public override int Add(object value) { _items.Add(value); return _items.Count - 1; }
        public override void AddRange(Array values) { foreach (var v in values) _items.Add(v); }
        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains(value);
        public override bool Contains(string value) => false;
        public override void CopyTo(Array array, int index) { }
        public override System.Collections.IEnumerator GetEnumerator() => _items.GetEnumerator();
        public override int IndexOf(object value) => _items.IndexOf(value);
        public override int IndexOf(string parameterName) => -1;
        public override void Insert(int index, object value) => _items.Insert(index, value);
        public override void Remove(object value) => _items.Remove(value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName) { }
        protected override DbParameter GetParameter(int index) => (DbParameter)_items[index];
        protected override DbParameter GetParameter(string parameterName) => throw new NotSupportedException();
        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value) { }
    }

    private static byte[] CreatePointWkb(double x, double y)
    {
        var bytes = new byte[21];
        bytes[0] = 1; // Little-endian
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(1, 4), 1u); // Point
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(5, 8), x);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(13, 8), y);
        return bytes;
    }

    private sealed class SceneBatchDbDataReader(IReadOnlyList<(long Id, byte[]? Wkb)> rows) : DbDataReader
    {
        private int _index = -1;

        public override int Depth => 0;
        public override int FieldCount => 2;
        public override bool HasRows => rows.Count > 0;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => throw new NotSupportedException();
        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override byte GetByte(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override string GetDataTypeName(int ordinal) => ordinal == 0 ? "bigint" : "bytea";
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => throw new NotSupportedException();
        public override System.Collections.IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();
        public override Type GetFieldType(int ordinal) => ordinal == 0 ? typeof(long) : typeof(byte[]);
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override int GetInt32(int ordinal) => throw new NotSupportedException();
        public override long GetInt64(int ordinal) => rows[_index].Id;
        public override string GetName(int ordinal) => ordinal == 0 ? "objectid" : "wkb";
        public override int GetOrdinal(string name) => name == "objectid" ? 0 : 1;
        public override string GetString(int ordinal) => throw new NotSupportedException();
        public override object GetValue(int ordinal)
            => ordinal == 0 ? rows[_index].Id : (object?)rows[_index].Wkb ?? DBNull.Value;
        public override int GetValues(object[] values) => throw new NotSupportedException();
        public override bool IsDBNull(int ordinal) => ordinal == 1 && rows[_index].Wkb is null;
        public override bool NextResult() => false;
        public override bool Read() => ++_index < rows.Count;
    }

    private sealed class EmptyDbDataReader : DbDataReader
    {
        public override int Depth => 0;
        public override int FieldCount => 0;
        public override bool HasRows => false;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override object this[int ordinal] => throw new NotSupportedException();
        public override object this[string name] => throw new NotSupportedException();
        public override bool GetBoolean(int ordinal) => false;
        public override byte GetByte(int ordinal) => 0;
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => 0;
        public override char GetChar(int ordinal) => '\0';
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;
        public override string GetDataTypeName(int ordinal) => string.Empty;
        public override DateTime GetDateTime(int ordinal) => default;
        public override decimal GetDecimal(int ordinal) => 0;
        public override double GetDouble(int ordinal) => 0;
        public override System.Collections.IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();
        public override Type GetFieldType(int ordinal) => typeof(object);
        public override float GetFloat(int ordinal) => 0;
        public override Guid GetGuid(int ordinal) => Guid.Empty;
        public override short GetInt16(int ordinal) => 0;
        public override int GetInt32(int ordinal) => 0;
        public override long GetInt64(int ordinal) => 0;
        public override string GetName(int ordinal) => string.Empty;
        public override int GetOrdinal(string name) => -1;
        public override string GetString(int ordinal) => string.Empty;
        public override object GetValue(int ordinal) => DBNull.Value;
        public override int GetValues(object[] values) => 0;
        public override bool IsDBNull(int ordinal) => true;
        public override bool NextResult() => false;
        public override bool Read() => false;
    }
}
