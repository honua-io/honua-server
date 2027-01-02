// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Geoprocessing;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Geoprocessing;

[Collection("Database")]
[Protocol(ProtocolNames.Infrastructure)]
[Operation(Operations.TestInfrastructure)]
public sealed partial class PostgresHonuaLayerSinkUpsertTests(PostgresFixture fixture) : IAsyncLifetime
{
    private string _schema = "";
    private NpgsqlConnection _connection = null!;

    public async Task InitializeAsync()
    {
        _schema = await fixture.CreateIsolatedSchemaAsync("sink_upsert");
        _connection = await fixture.DataSource.OpenConnectionAsync();
    }

    public async Task DisposeAsync()
    {
        await _connection.DisposeAsync();
        await fixture.DropSchemaAsync(_schema);
    }

    [Fact]
    public async Task LoadAsync_UpsertWithPartialFields_KeepsTheRowIdAndTheColumnsTheFeatureOmits()
    {
        await CreateParcelsAsync();

        var outcome = await UpsertAsync("parcel_id", Feature("""{"parcel_id":"P1"}"""));

        Assert.Equal(1, outcome.FeaturesWritten);
        Assert.Equal("1|P1|Ana|100|POINT(7 8)", await ReadParcelsAsync("parcel_id = 'P1'"));
        Assert.Equal("2|P2|Ben|200|POINT(0 0)", await ReadParcelsAsync("parcel_id = 'P2'"));
    }

    [Fact]
    public async Task LoadAsync_UpsertWithDifferentFieldsPerFeature_WritesOnlyWhatEachFeatureCarries()
    {
        await CreateParcelsAsync();

        var outcome = await UpsertAsync("parcel_id",
            Feature("""{"parcel_id":"P1","owner":null}"""),
            Feature("""{"parcel_id":"P2","value":250}"""),
            Feature("""{"parcel_id":"P3","owner":"Cy"}"""));

        Assert.Equal(3, outcome.FeaturesWritten);
        Assert.Equal(
            "1|P1|-|100|POINT(7 8),2|P2|Ben|250|POINT(7 8),3|P3|Cy|-|POINT(7 8)",
            await ReadParcelsAsync("true"));
    }

    [Fact]
    public async Task LoadAsync_UpsertOmittingARequiredColumn_UpdatesTheMatchedRow()
    {
        await CreateParcelsAsync();
        await ExecuteAsync("ALTER TABLE \"{0}\".target ALTER COLUMN owner SET NOT NULL");

        await UpsertAsync("parcel_id", Feature("""{"parcel_id":"P1","value":101}"""));

        Assert.Equal("1|P1|Ana|101|POINT(7 8)", await ReadParcelsAsync("parcel_id = 'P1'"));
    }

    [Fact]
    public async Task LoadAsync_UpsertKeyMatchingSeveralRows_UpdatesEachRowAndCountsTheFeatureOnce()
    {
        await CreateParcelsAsync();
        await ExecuteAsync("INSERT INTO \"{0}\".target (parcel_id, owner, value, geom) VALUES ('P1', 'Dee', 300, ST_SetSRID(ST_Point(0, 0), 4326))");

        var outcome = await UpsertAsync("parcel_id", Feature("""{"parcel_id":"P1","value":5}"""));

        Assert.Equal(1, outcome.FeaturesWritten);
        Assert.Equal("1|P1|Ana|5|POINT(7 8),3|P1|Dee|5|POINT(7 8)", await ReadParcelsAsync("parcel_id = 'P1'"));
    }

    [Fact]
    public async Task LoadAsync_UpsertWithNullKey_UpdatesTheRowWhoseKeyIsNull()
    {
        await CreateParcelsAsync();
        await ExecuteAsync("INSERT INTO \"{0}\".target (parcel_id, owner, value, geom) VALUES (NULL, 'Eve', 400, ST_SetSRID(ST_Point(0, 0), 4326))");

        await UpsertAsync("parcel_id", Feature("""{"parcel_id":null,"value":401}"""));

        Assert.Equal("3|-|Eve|401|POINT(7 8)", await ReadParcelsAsync("parcel_id IS NULL"));
    }

    [Theory]
    [InlineData("""{"parcel_id":"P1","value":1}""", """{"parcel_id":"P1","value":2}""")]
    [InlineData("""{"parcel_id":null,"value":1}""", """{"value":2}""")]
    public async Task LoadAsync_UpsertInputRepeatingAKey_IsRejectedWithoutChangingRows(
        string first, string second)
    {
        await CreateParcelsAsync();
        var before = await ReadParcelsAsync("true");

        var rejection = await Assert.ThrowsAsync<HonuaLayerSinkRejectedException>(
            () => UpsertAsync("parcel_id", Feature(first), Feature(second)));

        Assert.Contains("'parcel_id'", rejection.Message, StringComparison.Ordinal);
        Assert.Equal(before, await ReadParcelsAsync("true"));
    }

    [Fact]
    public async Task LoadAsync_UpsertOnSeveralKeys_MatchesOnlyTheRowEqualInEveryKey()
    {
        await CreateParcelsAsync();
        await ExecuteAsync("INSERT INTO \"{0}\".target (parcel_id, owner, value, geom) VALUES ('P1', 'Ben', 500, ST_SetSRID(ST_Point(0, 0), 4326))");

        await UpsertAsync("parcel_id,owner", Feature("""{"parcel_id":"P1","owner":"Ben","value":501}"""));

        Assert.Equal("1|P1|Ana|100|POINT(0 0),3|P1|Ben|501|POINT(7 8)", await ReadParcelsAsync("parcel_id = 'P1'"));
    }

    [Fact]
    public async Task LoadAsync_UpsertIntoDocumentColumns_MergesTheContainerAndItsMirror()
    {
        await ExecuteAsync("""
            CREATE TABLE "{0}".target (
                id bigserial PRIMARY KEY, geom geometry(Geometry, 4326), attributes jsonb NOT NULL, properties jsonb);
            COMMENT ON COLUMN "{0}".target.properties IS 'honua:import-bookkeeping:v1';
            INSERT INTO "{0}".target (geom, attributes, properties) VALUES
                (ST_SetSRID(ST_Point(0, 0), 4326), '{"key":"A","owner":"Ana","value":1}', '{"key":"A","owner":"Ana","value":1}'),
                (ST_SetSRID(ST_Point(0, 0), 4326), '{"key":"B"}', NULL);
            """);

        await UpsertAsync("key",
            Feature("""{"key":"A","value":2,"__pipeline_batch_id":"b1"}"""),
            Feature("""{"key":"B","value":3,"__pipeline_batch_id":"b1"}"""));

        Assert.Equal(
            """1|{"key": "A", "owner": "Ana", "value": 2, "__pipeline_batch_id": "b1"}|{"key": "A", "owner": "Ana", "value": 2}""",
            await ReadDocumentsAsync("A"));
        Assert.Equal(
            """2|{"key": "B", "value": 3, "__pipeline_batch_id": "b1"}|{"key": "B", "value": 3}""",
            await ReadDocumentsAsync("B"));
    }

    [Fact]
    public async Task LoadAsync_UpsertOfAMatchedRow_FiresUpdateTriggersAndRecomputesGeneratedColumns()
    {
        await CreateParcelsAsync();
        await ExecuteAsync("""
            ALTER TABLE "{0}".target ADD COLUMN doubled integer GENERATED ALWAYS AS (value * 2) STORED;
            CREATE TABLE "{0}".changes (operation text);
            CREATE FUNCTION "{0}".record_change() RETURNS trigger LANGUAGE plpgsql AS
                $$ BEGIN INSERT INTO "{0}".changes VALUES (TG_OP); RETURN NULL; END $$;
            CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON "{0}".target
                FOR EACH ROW EXECUTE FUNCTION "{0}".record_change();
            """);

        await UpsertAsync("parcel_id",
            Feature("""{"parcel_id":"P1","value":21}"""), Feature("""{"parcel_id":"P9","value":1}"""));

        Assert.Equal("INSERT,UPDATE", await ScalarAsync("SELECT string_agg(operation, ',' ORDER BY operation) FROM \"{0}\".changes"));
        Assert.Equal("42", await ScalarAsync("SELECT doubled::text FROM \"{0}\".target WHERE parcel_id = 'P1'"));
    }

    [Fact]
    public async Task LoadAsync_UpsertRetriedWithANewBatch_LeavesTheSameRows()
    {
        await CreateParcelsAsync();
        HonuaLayerSinkRow[] features =
            [Feature("""{"parcel_id":"P1","value":9}"""), Feature("""{"parcel_id":"P3","value":10}""")];
        await UpsertAsync("parcel_id", features);
        var afterFirst = await ReadParcelsAsync("true");

        var repeated = await UpsertAsync("parcel_id", features);

        Assert.Equal(2, repeated.FeaturesWritten);
        Assert.Equal(afterFirst, await ReadParcelsAsync("true"));
    }

    [Theory]
    [InlineData(HonuaLayerLoadMode.Upsert, 1)]
    [InlineData(HonuaLayerLoadMode.Append, 0)]
    public async Task LoadAsync_WhileAnotherLoadOfTheSameRowsIsUncommitted_WritesEachRowOnce(
        HonuaLayerLoadMode loadMode, int distinctBatches)
    {
        await CreateParcelsAsync();
        var feature = Feature("""{"parcel_id":"P9","value":9}""");

        await Task.WhenAll(Enumerable.Range(0, 8).Select(attempt =>
            LoadAsync(Request(loadMode, $"batch-{attempt * distinctBatches}", "parcel_id"), feature)));

        Assert.Equal("1", await ScalarAsync("SELECT count(*)::text FROM \"{0}\".target WHERE parcel_id = 'P9'"));
    }

    [Fact]
    public async Task LoadAsync_OneBatchSentAsAppendAndUpsertAtOnce_WritesItOnce()
    {
        await CreateParcelsAsync();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(attempt => LoadAsync(
            Request(attempt % 2 == 0 ? HonuaLayerLoadMode.Append : HonuaLayerLoadMode.Upsert, "shared-batch", "parcel_id"),
            Feature("""{"parcel_id":"P9"}"""))));

        Assert.Equal("1", await ScalarAsync("SELECT count(*)::text FROM \"{0}\".target WHERE parcel_id = 'P9'"));
    }

    [Fact]
    public async Task LoadAsync_UpsertWithAnEmptyArrayKey_DoesNotMatchANullKey()
    {
        await ExecuteAsync("""
            CREATE TABLE "{0}".target (id bigserial PRIMARY KEY, codes integer[], owner text, geom geometry(Geometry, 4326));
            INSERT INTO "{0}".target (codes, owner) VALUES (NULL, 'Ana'), (ARRAY[1, 2], 'Ben');
            """);

        await UpsertAsync("codes", Feature("""{"codes":[],"owner":"Cy"}"""), Feature("""{"codes":[1,2],"owner":"Dee"}"""));

        Assert.Equal("1:Ana,2:Dee,3:Cy", await ScalarAsync("SELECT string_agg(id || ':' || owner, ',' ORDER BY id) FROM \"{0}\".target"));
    }

    [Fact]
    public async Task LoadAsync_UpsertWaitingOnAnEditorWhoDeletesTheRow_InsertsTheFeature()
    {
        await CreateParcelsAsync();
        await using var editor = await _connection.BeginTransactionAsync();
        await ExecuteAsync("DELETE FROM \"{0}\".target WHERE parcel_id = 'P1'");
        var upsert = UpsertAsync("parcel_id", Feature("""{"parcel_id":"P1","value":9}"""));
        await WaitForBlockedLoadAsync();

        await editor.CommitAsync();

        Assert.Equal(1, (await upsert).FeaturesWritten);
        Assert.Equal("3|P1|-|9|POINT(7 8)", await ReadParcelsAsync("parcel_id = 'P1'"));
    }

    [IntegrationTheory]
    [InlineData(HonuaLayerLoadMode.Append, "Geometry", "POINT(7 8)")]
    [InlineData(HonuaLayerLoadMode.Append, "GeometryZ", "POINT Z (7 8 9)")]
    [InlineData(HonuaLayerLoadMode.Append, "GeometryM", "POINT M (7 8 0)")]
    [InlineData(HonuaLayerLoadMode.Append, "GeometryZM", "POINT ZM (7 8 9 0)")]
    [InlineData(HonuaLayerLoadMode.Upsert, "Geometry", "POINT(7 8)")]
    [InlineData(HonuaLayerLoadMode.Upsert, "GeometryZM", "POINT ZM (7 8 9 0)")]
    public async Task LoadAsync_ElevatedFeatureIntoAColumnOfAnotherDimension_StoresTheColumnsDimension(
        HonuaLayerLoadMode loadMode, string columnType, string expected)
    {
        await ExecuteAsync($$"""
            CREATE TABLE "{0}".target (id bigserial PRIMARY KEY, parcel_id text, geom geometry({{columnType}}, 4326));
            INSERT INTO "{0}".target (parcel_id) VALUES ('P1');
            """);

        await LoadAsync(Request(loadMode, "elevated", "parcel_id"), ElevatedFeature("""{"parcel_id":"P1"}"""));

        Assert.Equal(expected, await ScalarAsync("SELECT ST_AsText(geom) FROM \"{0}\".target WHERE geom IS NOT NULL"));
    }

    [IntegrationTest]
    public async Task LoadAsync_BatchIdReusedForDifferentFeatures_ReportsAReplayAndWritesNothing()
    {
        await ExecuteAsync("""CREATE TABLE "{0}".target (id bigserial PRIMARY KEY, geom geometry(Point, 4326))""");

        var first = await LoadAsync(Request(HonuaLayerLoadMode.Append, "nightly", "id"), Feature("{}"));
        var second = await LoadAsync(Request(HonuaLayerLoadMode.Append, "nightly", "id"), Feature("{}"), Feature("{}"));

        Assert.False(first.Replayed);
        Assert.True(second.Replayed);
        Assert.Equal(1, second.FeaturesWritten);
        Assert.Equal("1", await ScalarAsync("SELECT count(*)::text FROM \"{0}\".target"));
    }

    [IntegrationTheory]
    [InlineData("GeometryZ", "POINT Z (7 8 0)")]
    [InlineData("GeometryZM", "POINT ZM (7 8 0 0)")]
    public async Task LoadAsync_FlatFeatureIntoAnElevatedColumn_StoresZeroElevation(string columnType, string expected)
    {
        await ExecuteAsync($$"""CREATE TABLE "{0}".target (id bigserial PRIMARY KEY, geom geometry({{columnType}}, 4326))""");

        await LoadAsync(Request(HonuaLayerLoadMode.Append, "flat", "id"), Feature("{}"));

        Assert.Equal(expected, await ScalarAsync("SELECT ST_AsText(geom) FROM \"{0}\".target"));
    }

    [IntegrationTest]
    public async Task LoadAsync_ElevatedFeatureIntoAnUntypedColumn_KeepsItsElevation()
    {
        await ExecuteAsync("""CREATE TABLE "{0}".target (id bigserial PRIMARY KEY, geom geometry, CHECK (ST_SRID(geom) = 4326))""");

        await LoadAsync(Request(HonuaLayerLoadMode.Append, "untyped", "id"), ElevatedFeature("{}"));

        Assert.Equal("POINT Z (7 8 9)", await ScalarAsync("SELECT ST_AsText(geom) FROM \"{0}\".target"));
    }

    private static HonuaLayerSinkRow ElevatedFeature(string attributesJson)
        => new(
            new NetTopologySuite.IO.WKBWriter(NetTopologySuite.IO.ByteOrder.LittleEndian, handleSRID: false, emitZ: true)
                .Write(new NetTopologySuite.Geometries.Point(7, 8, 9)),
            4326,
            attributesJson);

    private async Task WaitForBlockedLoadAsync()
    {
        await using var observer = await fixture.DataSource.OpenConnectionAsync();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            await using var command = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE @editor = ANY (pg_blocking_pids(pid)))", observer);
            command.Parameters.AddWithValue("editor", _connection.ProcessID);
            if ((bool)(await command.ExecuteScalarAsync())!)
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("The upsert never waited for the editor's transaction.");
    }

    private Task CreateParcelsAsync() => ExecuteAsync("""
        CREATE TABLE "{0}".target (
            id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY, parcel_id text, owner text, value integer,
            geom geometry(Geometry, 4326));
        INSERT INTO "{0}".target (parcel_id, owner, value, geom) VALUES
            ('P1', 'Ana', 100, ST_SetSRID(ST_Point(0, 0), 4326)), ('P2', 'Ben', 200, ST_SetSRID(ST_Point(0, 0), 4326));
        """);

    private static HonuaLayerSinkRow Feature(string attributesJson)
        => new(new NetTopologySuite.Geometries.Point(7, 8).AsBinary(), 4326, attributesJson);

    private Task<HonuaLayerSinkOutcome> UpsertAsync(string keyFields, params HonuaLayerSinkRow[] features)
        => LoadAsync(Request(HonuaLayerLoadMode.Upsert, Guid.NewGuid().ToString("N"), keyFields), features);

    private HonuaLayerSinkRequest Request(HonuaLayerLoadMode loadMode, string batchId, string keyFields)
        => new(_schema, "target", "geom", 4326, loadMode, batchId, keyFields.Split(','));

    private Task<HonuaLayerSinkOutcome> LoadAsync(HonuaLayerSinkRequest request, params HonuaLayerSinkRow[] features)
    {
        var customerTablesOnly = new ServiceCollection()
            .AddSingleton(Substitute.For<IServerOwnedTableCheck>())
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
        var sink = new PostgresHonuaLayerSink(
            fixture.DataSource, customerTablesOnly, new PostgresSchemaConfiguration("honua", _schema, [_schema]));
        return sink.LoadAsync(request, features, CancellationToken.None);
    }

    private Task<string?> ReadParcelsAsync(string filter) => ScalarAsync($"""
        SELECT string_agg(concat_ws('|', id, coalesce(parcel_id, '-'), coalesce(owner, '-'), coalesce(value::text, '-'), ST_AsText(geom)), ',' ORDER BY id)
        FROM "{_schema}".target WHERE {filter}
        """);

    private Task<string?> ReadDocumentsAsync(string key) => ScalarAsync(
        $"SELECT concat_ws('|', id, attributes::text, properties::text) FROM \"{_schema}\".target WHERE attributes->>'key' = '{key}'");

    private async Task<string?> ScalarAsync(string sql)
    {
        await using var command = new NpgsqlCommand(InSchema(sql), _connection);
        return await command.ExecuteScalarAsync() as string;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var command = new NpgsqlCommand(InSchema(sql), _connection);
        await command.ExecuteNonQueryAsync();
    }

    private string InSchema(string sql) => sql.Replace("{0}", _schema, StringComparison.Ordinal);
}
