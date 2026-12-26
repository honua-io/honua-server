// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Import;

public sealed partial class ImportReportEndpointTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/reports")]
    public async Task ListReports_ForADataset_ListsItsImportsNewestFirstAndNoOther()
    {
        var withIssues = await RunImportAsync(Source("csv"));
        var table = withIssues.GetProperty("dataset").GetProperty("table").GetString()!;
        var clean = await RunImportAsync(
            new ImportReportUpload("clean.csv", $"name,wkt\nfoxtrot,\"{ImportReportTestFiles.Square(60)}\"\n", table) { LoadMode = "Append" });
        var otherDataset = await RunImportAsync(Source("csv"));

        var listed = (await GetJsonAsync($"/api/v1/admin/import/reports?table={table}")).GetProperty("reports").EnumerateArray()
            .Select(static report => (report.GetProperty("reportId").GetString(), report.GetProperty("outcome").GetString()))
            .ToArray();

        listed.Should().Equal(
            (clean.GetProperty("reportId").GetString(), "succeeded"),
            (withIssues.GetProperty("reportId").GetString(), "succeeded-with-issues"));
        listed.Select(static entry => entry.Item1).Should().NotContain(otherDataset.GetProperty("reportId").GetString());
        var cleanId = clean.GetProperty("reportId").GetString();
        (await GetJsonAsync($"/api/v1/admin/import/reports/{cleanId}")).GetProperty("rowsStored").GetInt32().Should().Be(1);
        (await GetJsonAsync($"/api/v1/admin/import/reports/{cleanId}/rows")).GetProperty("rows").GetArrayLength().Should().Be(0);
        var issuesId = withIssues.GetProperty("reportId").GetString();
        using var rejectedRows = await _admin.GetAsync($"/api/v1/admin/import/reports/{issuesId}/rejected-rows");
        rejectedRows.StatusCode.Should().Be(HttpStatusCode.OK);
        using var acknowledged = await _admin.PostAsync($"/api/v1/admin/import/reports/{issuesId}/acknowledge", null);
        acknowledged.StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var withoutTable = await _admin.GetAsync("/api/v1/admin/import/reports");
        withoutTable.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var outsider = await PermissionClientAsync(AdminApiKeyPermission.OpsRead);
        using var refused = await outsider.GetAsync($"/api/v1/admin/import/reports?table={table}");
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/attention")]
    [Endpoint("POST /api/v1/admin/import/reports/{reportId}/acknowledge")]
    public async Task Attention_AbandonedRunningReports_AppearAndCanBeAcknowledged()
    {
        var ids = new AbandonedFixtureIds
        {
            StaleId = $"stale-{Guid.NewGuid():N}",
            DeadJobId = $"dead-{Guid.NewGuid():N}",
            ActiveId = $"active-{Guid.NewGuid():N}",
            Table = NewTable(),
        };
        await SeedAbandonedReportFixturesAsync(ids);

        var attention = await AttentionReportIdsAsync();
        attention.Should().Contain(ids.StaleId);
        attention.Should().Contain(ids.DeadJobId);
        attention.Should().NotContain(ids.ActiveId);

        foreach (var id in new[] { ids.StaleId, ids.DeadJobId })
        {
            using var ack = await _admin.PostAsync($"{ReportsRoute}/{id}/acknowledge", null);
            ack.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        var afterAck = await AttentionReportIdsAsync();
        afterAck.Should().NotContain(ids.StaleId);
        afterAck.Should().NotContain(ids.DeadJobId);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}")]
    public async Task Report_WhoseWorkerIsGone_TakesTheOutcomeOfItsJob()
    {
        var ids = new AbandonedFixtureIds
        {
            StaleId = $"stale-{Guid.NewGuid():N}",
            DeadJobId = $"dead-{Guid.NewGuid():N}",
            ActiveId = $"active-{Guid.NewGuid():N}",
            Table = NewTable(),
        };
        await SeedAbandonedReportFixturesAsync(ids);

        var dead = await ReadReportAsync(ids.DeadJobId);
        dead.GetProperty("outcome").GetString().Should().Be("failed");
        dead.GetProperty("errorMessage").GetString().Should().Be("Worker heartbeat expired after 1 attempt(s).");
        (await ReadReportAsync(ids.StaleId)).GetProperty("outcome").GetString().Should().Be("failed");
        (await ReadReportAsync(ids.ActiveId)).GetProperty("outcome").GetString().Should().Be("running");
    }

    private async Task<JsonElement> ReadReportAsync(string reportId)
    {
        using var response = await _admin.GetAsync($"{ReportsRoute}/{reportId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.TryGetProperty("data", out var data) ? data.Clone() : document.RootElement.Clone();
    }

    private sealed class AbandonedFixtureIds
    {
        public required string StaleId { get; init; }

        public required string DeadJobId { get; init; }

        public required string ActiveId { get; init; }

        public required string Table { get; init; }
    }

    private async Task SeedAbandonedReportFixturesAsync(AbandonedFixtureIds ids)
    {
        var dataSource = _fixture.Services.GetRequiredService<Npgsql.NpgsqlDataSource>();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            """
            INSERT INTO honua.import_reports (report_id, dataset_table, source_name, source_kind, load_mode, outcome, started_at)
            VALUES
                (@staleId, @table, 'stale.csv', 'upload', 'CreateOnly', 'running', now() - interval '25 hours'),
                (@deadJobId, @table, 'dead.csv', 'upload', 'CreateOnly', 'running', now() - interval '5 minutes'),
                (@activeId, @table, 'active.csv', 'upload', 'CreateOnly', 'running', now() - interval '1 minute');
            INSERT INTO honua.execution_jobs (
                operation_id, version, status, attempt_count, updated_at, expires_at, record,
                kind, runtime_profile, backend, priority, created_at, cancellation_requested,
                heartbeat_timeout, max_duration, lookup_keys)
            VALUES (
                @deadJobId, 1, 'Failed', 1, now() - interval '1 minute', now() + interval '1 day',
                '{"errorMessage":"Worker heartbeat expired after 1 attempt(s)."}'::json,
                'FileImport', 'default', 'local', 0, now() - interval '5 minutes', false,
                interval '5 minutes', interval '1 hour', '{}'::text[]);
            """,
            connection);
        command.Parameters.AddWithValue("staleId", ids.StaleId);
        command.Parameters.AddWithValue("deadJobId", ids.DeadJobId);
        command.Parameters.AddWithValue("activeId", ids.ActiveId);
        command.Parameters.AddWithValue("table", ids.Table);
        await command.ExecuteNonQueryAsync();
    }
}
