// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Npgsql;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class LayerSinkExecutionProofTests
{
    private const double EarthRadiusMeters = 6378137.0;

    [IntegrationTest]
    public async Task HonuaLayerSink_WebMercatorStreamIntoGeographicLayer_StoresTransformedCoordinates()
    {
        var mercator = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(3857);
        var x = EarthRadiusMeters * 10.0 * Math.PI / 180.0;
        var y = EarthRadiusMeters * Math.Log(Math.Tan(Math.PI / 4.0 + 45.0 * Math.PI / 360.0));
        var options = new GeoprocessingExecutorOptions();
        var streamReference = await FeatureStreamArtifact.WriteStreamAsync(
            FeatureStreamArtifact.AllocateSpillPath(options.OutputRootDirectory, "mercator-op", "sink.honua-layer"),
            ToAsync([new NetTopologySuite.Features.Feature(mercator.CreatePoint(new Coordinate(x, y)), Attrs(("key", "M"), ("value", 1)))]),
            CancellationToken.None);

        var result = await RunWithInputUri("append", "mercator-batch", streamReference, options);

        AssertReceipt(result, 1, 0, "Append", "mercator-batch");
        var row = (await Read()).Single(f => Attributes(f).GetProperty("key").GetString() == "M");
        var point = new WKBReader().Read(row.Geometry!);
        point.Coordinate.X.Should().BeApproximately(10.0, 1e-9);
        point.Coordinate.Y.Should().BeApproximately(45.0, 1e-9);
    }

    [IntegrationTest]
    public async Task HonuaLayerSink_AppendToImportedLayer_WritesTypedFieldsReadBackThroughTheLayer()
    {
        var (table, layerId) = await ImportAndPublishParcelsAsync();

        var result = await RunStep(ParcelStep(table, "append-imported", """
            {"type":"Feature","geometry":{"type":"Point","coordinates":[3,4]},"properties":{"name":"b","pop":7}}
            """));

        result.Result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.Result.ErrorMessage);
        var appended = (await ReadLayer(layerId)).Single(f => Equals(f.Attributes["name"]?.ToString(), "b"));
        Convert.ToInt64(appended.Attributes["pop"], CultureInfo.InvariantCulture).Should().Be(7);
        var point = new WKBReader().Read(appended.Geometry!);
        point.Coordinate.X.Should().Be(3);
        point.Coordinate.Y.Should().Be(4);
    }

    [IntegrationTest]
    public async Task HonuaLayerSink_AppendToPublishedLayer_RebuildsTheSnapshotTilesRead()
    {
        var (table, layerId) = await ImportAndPublishParcelsAsync();

        var result = await RunStep(ParcelStep(table, "append-snapshot", """
            {"type":"Feature","geometry":{"type":"Point","coordinates":[30,40]},"properties":{"name":"far","pop":1}}
            """));

        result.Result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.Result.ErrorMessage);
        result.Result.Warnings.Should().BeEmpty();
        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT count(*) FROM \"{_schema}\".features WHERE layer_id = {layerId}", connection);
        (await command.ExecuteScalarAsync()).Should().Be(2L);
    }

    [IntegrationTest]
    public async Task HonuaLayerSink_AppendWithMismatchedOrUnknownField_FailsNamingTheField()
    {
        var (table, _) = await ImportAndPublishParcelsAsync();

        var mismatched = await RunStep(ParcelStep(table, "mismatched-field", """
            {"type":"Feature","geometry":{"type":"Point","coordinates":[5,6]},"properties":{"name":"c","pop":"many"}}
            """));
        var unknown = await RunStep(ParcelStep(table, "unknown-field", """
            {"type":"Feature","geometry":{"type":"Point","coordinates":[5,6]},"properties":{"name":"d","zoning":"R1"}}
            """));

        mismatched.Result.Status.Should().Be(ExecutionJobStatus.Failed);
        mismatched.Result.ErrorMessage.Should().Contain("'pop'");
        unknown.Result.Status.Should().Be(ExecutionJobStatus.Failed);
        unknown.Result.ErrorMessage.Should().Contain("'zoning'");
    }

    [IntegrationTest]
    public async Task HonuaLayerSink_UpsertOnTypedKey_MatchesTheKeyByValueInItsColumnType()
    {
        var (table, layerId) = await ImportAndPublishParcelsAsync();
        var step = ParcelStep(table, "upsert-typed-key", """
            {"type":"Feature","geometry":{"type":"Point","coordinates":[7,8]},"properties":{"name":"a2","pop":"05"}}
            """);
        step["loadMode"] = "upsert";
        step["keyFields"] = "pop";

        var result = await RunStep(step);

        result.Result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.Result.ErrorMessage);
        var parcels = await ReadLayer(layerId);
        parcels.Should().ContainSingle().Which.Attributes["name"].Should().Be("a2");
    }

    [IntegrationTest]
    public async Task HonuaLayerSink_NewDestination_CreatesTypedColumnsFromFeatureFields()
    {
        var result = await RunStep(new Dictionary<string, string>
        {
            ["schema"] = _schema,
            ["layer"] = "sink_created",
            ["targetSrid"] = "4326",
            ["batchId"] = "created",
            ["input"] = InlineFeatures("""
                {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"x","pop":3,"area":1.5}}
                """),
        });

        result.Result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.Result.ErrorMessage);
        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT string_agg(column_name || ':' || data_type, ',' ORDER BY column_name)
            FROM information_schema.columns
            WHERE table_schema = '{_schema}' AND table_name = 'sink_created' AND udt_name <> 'geometry'
            """, connection);
        (await command.ExecuteScalarAsync()).Should().Be("area:double precision,id:bigint,name:text,pop:bigint");
    }

    [IntegrationTest]
    public async Task HonuaLayerSink_UpsertWithNullKey_ReplacesTheRowWhoseKeyIsNull()
    {
        var first = await Run("upsert", "null-key-first", """
            {"type":"FeatureCollection","features":[
            {"type":"Feature","geometry":{"type":"Point","coordinates":[1,1]},"properties":{"key":null,"value":1}}]}
            """);
        var second = await Run("upsert", "null-key-second", """
            {"type":"FeatureCollection","features":[
            {"type":"Feature","geometry":{"type":"Point","coordinates":[2,2]},"properties":{"key":null,"value":2}}]}
            """);

        first.Result.Status.Should().Be(ExecutionJobStatus.Succeeded, first.Result.ErrorMessage);
        second.Result.Status.Should().Be(ExecutionJobStatus.Succeeded, second.Result.ErrorMessage);
        var nullKeyed = (await Read())
            .Where(f => Attributes(f).GetProperty("key").ValueKind == JsonValueKind.Null)
            .ToList();
        nullKeyed.Count.Should().Be(1, "the second null-keyed feature replaces the first");
        Attributes(nullKeyed[0]).GetProperty("value").GetInt32().Should().Be(2);
    }

    [IntegrationTest]
    public async Task HonuaLayerSink_NewDestinationWithIdField_KeepsTheSourceIds()
    {
        var result = await RunStep(new Dictionary<string, string>
        {
            ["schema"] = _schema,
            ["layer"] = "sink_source_ids",
            ["targetSrid"] = "4326",
            ["batchId"] = "source-ids",
            ["input"] = InlineFeatures("""
                {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"id":42,"name":"x"}}
                """),
        });

        result.Result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.Result.ErrorMessage);
        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""SELECT id FROM "{_schema}".sink_source_ids""", connection);
        (await command.ExecuteScalarAsync()).Should().Be(42L);
    }

    private Dictionary<string, string> ParcelStep(string table, string batch, string feature) => new()
    {
        ["schema"] = _schema,
        ["layer"] = table,
        ["loadMode"] = "append",
        ["batchId"] = batch,
        ["input"] = InlineFeatures(feature),
    };

    private static string InlineFeatures(string feature)
        => "data:application/geo+json;base64," + Convert.ToBase64String(
            Encoding.UTF8.GetBytes($$"""{"type":"FeatureCollection","features":[{{feature}}]}"""));

    private async Task<(string Table, int LayerId)> ImportAndPublishParcelsAsync()
    {
        await using var file = new MemoryStream(Encoding.UTF8.GetBytes("""
            {"type":"FeatureCollection","features":[
            {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"a","pop":5}}]}
            """));
        var imported = await _fixture.GetService<IFileImportService>().ImportFileAsync(new ImportRequest
        {
            FileStream = file,
            FileName = "parcels.geojson",
            TableName = "parcels",
            TargetSchema = _schema,
            SourceSrid = 4326,
            TargetSrid = 4326,
        });
        imported.Success.Should().BeTrue(imported.ErrorMessage);
        var table = imported.PhysicalTableName ?? imported.TableName;
        var layerId = await PublishAsync(new LayerPublishRequest
        {
            Schema = _schema,
            Table = table,
            LayerName = "Parcels",
            GeometryColumn = "geometry",
            PrimaryKey = "id",
            Srid = 4326,
            Fields = ["id", "name", "pop"],
            ServiceName = "parcels_" + Guid.NewGuid().ToString("N"),
            Enabled = true
        });
        return (table, layerId);
    }
}
