// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Infrastructure.MultiTenancy;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class LayerSinkExecutionProofTests
{
    [IntegrationTheory]
    [InlineData("""
        {"type":"FeatureCollection","features":[
        {"type":"Feature","geometry":null,"properties":{"key":"B","value":1}},
        {"type":"Feature","geometry":null,"properties":{"key":"C","value":2}}]}
        """, "left unchanged", "all 2 input feature(s) had no geometry")]
    [InlineData("""{"type":"FeatureCollection","features":[]}""", "rows were kept", "no features")]
    public async Task HonuaLayerSink_ReplaceWithNoFeatureToLoad_KeepsTheEarlierRows(
        string input, string expectedOutcome, string reason)
    {
        await LetTheSinkReplaceTheTableAsync();

        var replaced = await Run("replace", "replace-nothing", input);

        AssertRow(await Read(), "A", 5, -5, 6, null);
        replaced.Result.Status.Should().Be(ExecutionJobStatus.Failed);
        replaced.Result.ErrorMessage.Should().Contain(expectedOutcome).And.Contain(reason);
        replaced.Artifacts.Should().BeEmpty();
    }

    [IntegrationTest]
    public async Task HonuaLayerSink_ReplaceWithSomeFeaturesRejected_LoadsTheRestAndReportsTheRejectedCount()
    {
        await LetTheSinkReplaceTheTableAsync();

        var replaced = await Run("replace", "replace-some", """
            {"type":"FeatureCollection","features":[
            {"type":"Feature","geometry":{"type":"Point","coordinates":[10,20]},"properties":{"key":"B","value":12}},
            {"type":"Feature","geometry":null,"properties":{"key":"C","value":2}}]}
            """);

        AssertReceipt(replaced, 1, 1, "Replace", "replace-some");
        var rows = await Read();
        rows.Should().ContainSingle();
        AssertRow(rows, "B", 12, 10, 20, "replace-some");
    }

    [IntegrationTest]
    public async Task HonuaLayerSink_AppendToATenantsLayer_LoadsAndRefreshesItForThatTenant()
    {
        const string tenant = "public";
        var layerId = await PublishTenantLayerAsync(tenant);
        _submitterTenant = tenant;

        var (result, _) = await RunStep(new Dictionary<string, string>
        {
            ["schema"] = _schema,
            ["layer"] = "tenantproof",
            ["targetSrid"] = "4326",
            ["batchId"] = "tenant-batch",
            ["input"] = "data:application/geo+json;base64," + Convert.ToBase64String("""
                {"type":"FeatureCollection","features":[
                {"type":"Feature","geometry":{"type":"Point","coordinates":[10,20]},"properties":{"key":"B","value":12}}]}
                """u8),
        });

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        result.Warnings.Should().BeEmpty();
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_schema);
        await using var served = new NpgsqlCommand("SELECT count(*) FROM features WHERE layer_id = @layerId", connection);
        served.Parameters.AddWithValue("layerId", layerId);
        (await served.ExecuteScalarAsync()).Should().Be(1L);
    }

    private async Task<int> PublishTenantLayerAsync(string tenant)
    {
        await using (var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync())
        {
            await using var command = new NpgsqlCommand(
                $"""CREATE TABLE "{_schema}".tenantproof (id bigserial PRIMARY KEY, geom geometry(Point,4326), attributes jsonb NOT NULL);""",
                connection);
            await command.ExecuteNonQueryAsync();
        }

        using var scope = _fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<RequestTenantContext>().Set(tenant, TenantContextSource.Claim);
        var layer = await scope.ServiceProvider.GetRequiredService<ILayerPublishingService>().PublishLayerAsync(
            new NpgsqlConnectionStringBuilder(_fixture.Postgres.ConnectionString) { SearchPath = _schema + ",public" }.ConnectionString,
            new LayerPublishRequest
            {
                Schema = _schema,
                Table = "tenantproof",
                LayerName = "Tenant proof",
                GeometryColumn = "geom",
                PrimaryKey = "id",
                Srid = 4326,
                Fields = ["id", "attributes"],
                AllowEmptyTable = true,
                ServiceName = "tenantproof_" + Guid.NewGuid().ToString("N"),
                Namespace = "maps",
                Enabled = true
            });
        return layer.StorageLayerId;
    }

    private async Task LetTheSinkReplaceTheTableAsync()
    {
        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(ImportTableOwnership.MarkSql(_schema, "sinkproof"), connection);
        await command.ExecuteNonQueryAsync();
    }
}
