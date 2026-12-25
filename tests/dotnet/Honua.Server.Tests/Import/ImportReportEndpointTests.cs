// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Import;

// Imports against real PostGIS through the HTTP endpoints: the saved report's counts match the stored
// table, its rows name the right source rows, and it is reachable from the job status of a background import.
[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed partial class ImportReportEndpointTests : IAsyncLifetime
{
    private const string ReportsRoute = "/api/v1/admin/import/reports";
    private readonly WebAppFixture _fixture = new WebAppFixture()
        .ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        });
    private readonly List<string> _tables = [];
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _admin = ApiKeyClient(WebAppFixture.SharedAdminPassword);
    }

    public async Task DisposeAsync()
    {
        foreach (var table in _tables)
        {
            await ImportReportTestFiles.DropAsync(_fixture, $"imported_{table}");
        }

        _admin.Dispose();
        await _fixture.DisposeAsync();
    }

    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("GET /api/v1/admin/import/jobs/{jobId}")]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}")]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}/rows")]
    [Endpoint("GET /api/v1/admin/import/reports")]
    [InlineData("csv", "inline")]
    [InlineData("csv", "background")]
    [InlineData("geojson", "inline")]
    [InlineData("geojson", "background")]
    public async Task ImportFile_RowsRejectedAndRepaired_ReportMatchesStoredTable(string format, string run)
    {
        var report = await RunImportAsync(Source(format) with { Background = run == "background" });

        report.GetProperty("outcome").GetString().Should().Be("succeeded-with-issues", report.ToString());
        report.GetProperty("rowsRead").GetInt32().Should().Be(5);
        report.GetProperty("rowsStored").GetInt32().Should().Be(3);
        report.GetProperty("rowsRejected").GetInt32().Should().Be(2, report.ToString());
        report.GetProperty("rowsRepaired").GetInt32().Should().Be(1);
        report.GetProperty("categories").GetProperty("invalid-geometry").GetInt32().Should().Be(2);
        report.GetProperty("categories").GetProperty("repaired-geometry").GetInt32().Should().Be(1);
        report.GetProperty("runBy").GetString().Should().NotBeNullOrWhiteSpace();
        var physical = report.GetProperty("dataset").GetProperty("physicalTable").GetString()!;
        (await ImportReportTestFiles.StoredNamesAsync(_fixture, physical)).Should().Equal("alpha", "bravo", "delta");

        var rows = (await GetJsonAsync($"{report.GetProperty("url").GetString()}/rows")).GetProperty("rows").EnumerateArray().ToArray();
        rows.Select(static row => row.GetProperty("sourceRow").GetInt32()).Should().Equal(2, 3, 5);
        rows.Select(static row => row.GetProperty("action").GetString()).Should().Equal("repaired", "rejected", "rejected");
        if (format == "geojson")
        {
            rows.Select(static row => row.GetProperty("featureId").GetString()).Should().Equal("b", "c", "e");
        }

        var table = report.GetProperty("dataset").GetProperty("table").GetString();
        var listed = await GetJsonAsync($"{ReportsRoute}?table={table}");
        listed.GetProperty("reports").EnumerateArray().Select(static item => item.GetProperty("reportId").GetString())
            .Should().ContainSingle().Which.Should().Be(report.GetProperty("reportId").GetString());
    }

    [IntegrationTheory]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}/rejected-rows")]
    [Endpoint("GET /api/v1/admin/import/attention")]
    [InlineData("csv")]
    [InlineData("geojson")]
    public async Task DownloadRejectedRows_CorrectedAndAppended_DatasetHoldsEveryRowOnce(string format)
    {
        var report = await RunImportAsync(Source(format));
        var reportId = report.GetProperty("reportId").GetString();
        (await AttentionReportIdsAsync()).Should().Contain(reportId);

        using var download = await _admin.GetAsync(report.GetProperty("rejectedRowsUrl").GetString());
        var downloaded = await download.Content.ReadAsStringAsync();
        download.StatusCode.Should().Be(HttpStatusCode.OK, downloaded);
        var rejected = format == "csv" ? ImportReportRoundTrip.ReadCsv(downloaded) : ImportReportRoundTrip.ReadGeoJson(downloaded);
        rejected.Select(static row => (row.Name, row.SourceRow)).Should().Equal(("charlie", 3), ("echo", 5));
        rejected.Should().OnlyContain(static row => row.Reason.Length > 0);
        var corrected = format == "csv"
            ? ImportReportRoundTrip.CorrectCsv(rejected)
            : ImportReportRoundTrip.CorrectGeoJson(downloaded);

        var table = report.GetProperty("dataset").GetProperty("table").GetString()!;
        var append = await RunImportAsync(new ImportReportUpload($"corrected.{format}", corrected, table) { LoadMode = "Append" });

        append.GetProperty("outcome").GetString().Should().Be("succeeded");
        var physical = append.GetProperty("dataset").GetProperty("physicalTable").GetString()!;
        (await ImportReportTestFiles.StoredNamesAsync(_fixture, physical))
            .Should().Equal("alpha", "bravo", "charlie", "delta", "echo");
        (await AttentionReportIdsAsync()).Should().NotContain(reportId);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/reports/{reportId}/acknowledge")]
    [Endpoint("GET /api/v1/admin/import/attention")]
    public async Task Attention_RefusedImport_ListedForTheRunnerUntilAcknowledged()
    {
        const string projectedCsv = "name,wkt\nalpha,\"POINT (500000 4000000)\"\n";
        var withoutCrs = new ImportReportUpload("projected-no-crs.csv", projectedCsv, NewTable()) { SourceSrid = null };
        var report = await RunImportAsync(withoutCrs);

        report.GetProperty("outcome").GetString().Should().Be("failed", report.ToString());
        report.GetProperty("errorCode").GetString().Should().Be("import.source_srid_required");
        report.GetProperty("errorMessage").GetString().Should().NotBeNullOrWhiteSpace();
        var attention = await GetJsonAsync("/api/v1/admin/import/attention");
        var item = attention.GetProperty("items").EnumerateArray()
            .Single(entry => entry.GetProperty("reportId").GetString() == report.GetProperty("reportId").GetString());
        item.GetProperty("runByCaller").GetBoolean().Should().BeTrue();
        item.GetProperty("reportUrl").GetString().Should().Be(report.GetProperty("url").GetString());

        using var acknowledged = await _admin.PostAsync(report.GetProperty("acknowledgeUrl").GetString(), null);
        acknowledged.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await AttentionReportIdsAsync()).Should().NotContain(report.GetProperty("reportId").GetString());
    }

    [IntegrationTest]
    [SecurityTest]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}")]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}/rejected-rows")]
    public async Task Reports_RejectedSourceRows_AreForAFullAdministratorOnly()
    {
        var report = await RunImportAsync(Source("csv"));
        using var anonymous = _fixture.CreateClient();
        using var outsiderClient = await PermissionClientAsync(AdminApiKeyPermission.OpsRead);
        using var readerClient = await PermissionClientAsync("admin:read");

        foreach (var url in new[] { report.GetProperty("url").GetString(), report.GetProperty("rejectedRowsUrl").GetString() })
        {
            using var anonymousResponse = await anonymous.GetAsync(url);
            anonymousResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            using var outsiderResponse = await outsiderClient.GetAsync(url);
            outsiderResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        using var readerReport = await readerClient.GetAsync(report.GetProperty("url").GetString());
        readerReport.StatusCode.Should().Be(HttpStatusCode.OK);
        using var readerDownload = await readerClient.GetAsync(report.GetProperty("rejectedRowsUrl").GetString());
        (await readerDownload.Content.ReadAsStringAsync()).Should().NotContain("charlie");
        readerDownload.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var readerAcknowledge = await readerClient.PostAsync(report.GetProperty("acknowledgeUrl").GetString(), null);
        readerAcknowledge.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}/rejected-rows")]
    public async Task DownloadRejectedRows_ProjectedSource_KeepsTheSourceSrid()
    {
        var projected = new ImportReportUpload("projected.csv", ImportReportTestFiles.Csv(), NewTable()) { SourceSrid = 3857 };
        var report = await RunImportAsync(projected);

        using var download = await _admin.GetAsync(report.GetProperty("rejectedRowsUrl").GetString());
        var downloaded = await download.Content.ReadAsStringAsync();
        download.StatusCode.Should().Be(HttpStatusCode.OK, downloaded);
        ImportReportRoundTrip.ReadCsvColumn(downloaded, "wkt").Should().OnlyContain(static wkt => wkt.StartsWith("SRID=3857;", StringComparison.Ordinal));
    }

    private ImportReportUpload Source(string format) => format == "csv"
        ? new ImportReportUpload("mixed.csv", ImportReportTestFiles.Csv(), NewTable())
        : new ImportReportUpload("mixed.geojson", ImportReportTestFiles.GeoJson(), NewTable());

    private string NewTable()
    {
        var table = $"report_{Guid.NewGuid():N}"[..24];
        _tables.Add(table);
        return table;
    }

    private async Task<HttpClient> PermissionClientAsync(string permission)
    {
        var keys = _fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var key = await keys.CreateAsync($"report-{permission.Replace(':', '-')}-{Guid.NewGuid():N}", [permission],
            DateTimeOffset.UtcNow.AddMinutes(15), "import-report-test", CancellationToken.None);
        return ApiKeyClient(key.Key);
    }

    private HttpClient ApiKeyClient(string key)
        => _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", key));

    private async Task<JsonElement> GetJsonAsync(string url)
    {
        using var response = await _admin.GetAsync(url);
        return await ImportReportTestFiles.ReadJsonAsync(response, HttpStatusCode.OK);
    }

    private async Task<IReadOnlyList<string?>> AttentionReportIdsAsync()
        => [.. (await GetJsonAsync("/api/v1/admin/import/attention")).GetProperty("items").EnumerateArray()
            .Select(static item => item.GetProperty("reportId").GetString())];
}
