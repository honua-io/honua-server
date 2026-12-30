// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Import;

// What an agent can tell a person about an import, with the two import tools alone.
public sealed partial class ImportReportEndpointTests
{
    private const string OpenRingFeature =
        """{"type":"Feature","properties":{"name":"open"},"geometry":{"type":"Polygon","coordinates":[[[10,10],[11,10],[11,11],[10,11]]]}}""";
    private const string ClosedRingFeature =
        """{"type":"Feature","properties":{"name":"closed"},"geometry":{"type":"Polygon","coordinates":[[[10,10],[11,10],[11,11],[10,11],[10,10]]]}}""";

    [IntegrationTheory]
    [InlineData("inline")]
    [InlineData("background")]
    [Protocol(TestProtocols.Mcp)]
    [Endpoint("POST /mcp")]
    public async Task ImportTools_RowsThatCouldNotBeRead_AreFoundByDatasetAndExplained(string run)
    {
        var table = NewTable();
        var body = $$"""{"type":"FeatureCollection","features":[{{ClosedRingFeature}},{{OpenRingFeature}},{{OpenRingFeature}}]}""";
        var finished = await RunImportAsync(new ImportReportUpload("marks.geojson", body, table) { Background = run == "background" });

        var imports = (await CallImportToolAsync("honua_list_imports", new { })).GetProperty("imports").EnumerateArray().ToArray();
        var import = imports.Single(item =>
            item.GetProperty("dataset") is { ValueKind: JsonValueKind.Object } dataset && dataset.GetProperty("table").GetString() == table);

        import.GetProperty("sourceName").GetString().Should().Be("marks.geojson");
        import.GetProperty("status").GetString().Should().Be("Succeeded");
        import.GetProperty("outcome").GetString().Should().Be("succeeded-with-issues");
        import.GetProperty("rowsStored").GetInt32().Should().Be(1);
        import.GetProperty("rowsRejected").GetInt32().Should().Be(2);

        var report = await CallImportToolAsync("honua_get_import_report", new { reportId = import.GetProperty("reportId").GetString() });

        report.GetProperty("categories").GetProperty("unreadable-row").GetInt32().Should().Be(2);
        report.GetProperty("warnings").EnumerateArray().Select(static warning => warning.GetString())
            .Should().Contain(static warning => warning!.Contains("could not be read", StringComparison.Ordinal));
        report.GetProperty("rowListTruncated").GetBoolean().Should().BeFalse();
        var rows = report.GetProperty("rows").EnumerateArray().ToArray();
        rows.Select(static row => row.GetProperty("sourceRow").GetInt32()).Should().Equal(2, 3);
        rows.Should().OnlyContain(static row => row.GetProperty("reason").GetString()!.Contains("geometry", StringComparison.Ordinal));
        using var rejectedRows = await _admin.GetAsync(finished.GetProperty("rejectedRowsUrl").GetString());
        using var download = JsonDocument.Parse(await rejectedRows.Content.ReadAsStringAsync());
        download.RootElement.GetProperty("features").GetArrayLength().Should().Be(0, "nothing of these rows was kept to correct");
    }

    [IntegrationTheory]
    [InlineData("cancelled", "Failed", "failed")]
    [InlineData("cancelled", "Queued", "running")]
    [InlineData("cancelled", "Cancelled", "cancelled")]
    [InlineData("failed", "Running", "running")]
    [Protocol(TestProtocols.Mcp)]
    [Endpoint("POST /mcp")]
    public async Task ListImports_ReportOfAStoppedRun_ShowsWhatBecameOfItsJob(string savedOutcome, string jobStatus, string shownOutcome)
    {
        var importId = $"stopped-{Guid.NewGuid():N}";
        await SeedStoppedRunAsync(importId, savedOutcome, jobStatus);

        var listed = await CallImportToolAsync("honua_list_imports", new { status = new[] { jobStatus }, limit = 100 });

        var import = listed.GetProperty("imports").EnumerateArray().Single(item => item.GetProperty("reportId").GetString() == importId);
        import.GetProperty("status").GetString().Should().Be(jobStatus);
        import.GetProperty("outcome").GetString().Should().Be(shownOutcome);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Mcp)]
    [Endpoint("POST /mcp")]
    public async Task ListImports_PagedWithTheCursor_GivesEveryImportOnceNewestFirst()
    {
        var ids = new AbandonedFixtureIds
        {
            StaleId = $"stale-{Guid.NewGuid():N}",
            DeadJobId = $"dead-{Guid.NewGuid():N}",
            ActiveId = $"active-{Guid.NewGuid():N}",
            Table = NewTable(),
        };
        await SeedAbandonedReportFixturesAsync(ids);
        await RunImportAsync(Source("csv"));

        var listed = new List<JsonElement>();
        string? cursor = null;
        do
        {
            object arguments = cursor is null ? new { limit = 2 } : new { limit = 2, cursor };
            var page = await CallImportToolAsync("honua_list_imports", arguments);
            listed.AddRange(page.GetProperty("imports").EnumerateArray());
            cursor = page.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
        }
        while (cursor is not null);

        listed.Select(static item => item.GetProperty("reportId").GetString()).Should().OnlyHaveUniqueItems();
        listed.Select(static item => item.GetProperty("createdAt").GetDateTimeOffset()).Should().BeInDescendingOrder();
        StatusOf(listed, ids.ActiveId).Should().Be("Running");
        StatusOf(listed, ids.StaleId).Should().Be("Failed", "no import runs this long");
        StatusOf(listed, ids.DeadJobId).Should().Be("Failed", "its job failed");
        var failed = await CallImportToolAsync("honua_list_imports", new { status = new[] { "Failed" }, limit = 100 });
        failed.GetProperty("imports").EnumerateArray().Select(static item => item.GetProperty("reportId").GetString())
            .Should().Contain([ids.StaleId, ids.DeadJobId]).And.NotContain(ids.ActiveId);
    }

    private async Task SeedStoppedRunAsync(string importId, string savedOutcome, string jobStatus)
    {
        var dataSource = _fixture.Services.GetRequiredService<Npgsql.NpgsqlDataSource>();
        await using var command = dataSource.CreateCommand(
            """
            INSERT INTO honua.import_reports (report_id, dataset_table, source_name, source_kind, load_mode, outcome, started_at, finished_at)
            VALUES (@importId, @table, 'stopped.csv', 'upload', 'CreateOnly', @outcome, now() - interval '5 minutes', now());
            INSERT INTO honua.execution_jobs (
                operation_id, version, status, attempt_count, updated_at, expires_at, record,
                kind, runtime_profile, backend, priority, created_at, cancellation_requested,
                heartbeat_timeout, max_duration, lookup_keys)
            VALUES (
                @importId, 1, @status, 1, now(), now() + interval '1 day', '{}'::json,
                'FileImport', 'default', 'local', 0, now() - interval '5 minutes', false,
                interval '5 minutes', interval '1 hour', '{}'::text[]);
            """);
        command.Parameters.AddWithValue("importId", importId);
        command.Parameters.AddWithValue("table", NewTable());
        command.Parameters.AddWithValue("outcome", savedOutcome);
        command.Parameters.AddWithValue("status", jobStatus);
        await command.ExecuteNonQueryAsync();
    }

    private static string? StatusOf(IEnumerable<JsonElement> imports, string reportId)
        => imports.Single(item => item.GetProperty("reportId").GetString() == reportId).GetProperty("status").GetString();

    private async Task<JsonElement> CallImportToolAsync(string name, object arguments)
    {
        using var response = await _admin.PostAsJsonAsync(
            "/mcp?view=operate",
            new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments } });
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        document.RootElement.TryGetProperty("result", out var result).Should().BeTrue(payload);
        (result.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True).Should().BeFalse(payload);
        return result.GetProperty("structuredContent").Clone();
    }
}
