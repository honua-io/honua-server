// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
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
        var staleId = $"stale-{Guid.NewGuid():N}";
        var deadJobId = $"dead-{Guid.NewGuid():N}";
        var activeId = $"active-{Guid.NewGuid():N}";
        var table = NewTable();
        var dataSource = _fixture.Services.GetRequiredService<Npgsql.NpgsqlDataSource>();
        await using (var connection = await dataSource.OpenConnectionAsync())
        {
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
                    @deadJobId, 1, 'Failed', 1, now() - interval '1 minute', now() + interval '1 day', '{}'::json,
                    'FileImport', 'default', 'local', 0, now() - interval '5 minutes', false,
                    interval '5 minutes', interval '1 hour', '{}'::text[]);
                """,
                connection);
            command.Parameters.AddWithValue("staleId", staleId);
            command.Parameters.AddWithValue("deadJobId", deadJobId);
            command.Parameters.AddWithValue("activeId", activeId);
            command.Parameters.AddWithValue("table", table);
            await command.ExecuteNonQueryAsync();
        }

        var attention = await AttentionReportIdsAsync();
        attention.Should().Contain(staleId);
        attention.Should().Contain(deadJobId);
        attention.Should().NotContain(activeId);

        foreach (var id in new[] { staleId, deadJobId })
        {
            using var ack = await _admin.PostAsync($"{ReportsRoute}/{id}/acknowledge", null);
            ack.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        var afterAck = await AttentionReportIdsAsync();
        afterAck.Should().NotContain(staleId);
        afterAck.Should().NotContain(deadJobId);
    }
}
