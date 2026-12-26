// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Import;

public sealed partial class ImportReportEndpointTests
{
    private static readonly string[] InspectionValues = ["not a date", "eighty", "-999", "rows 3 and 4"];

    [IntegrationTheory]
    [InlineData("admin:read")]
    [InlineData("admin:approve")]
    [Endpoint("GET /api/v1/admin/import/reports")]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}")]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}/rows")]
    [Endpoint("GET /api/v1/admin/import/attention")]
    [Endpoint("GET /api/v1/admin/import/jobs/{jobId}")]
    public async Task ImportOutcome_SourceValues_AreQuotedToAFullAdministratorOnly(string adminGrant)
    {
        var upload = new ImportReportUpload("inspections.csv", Inspections, NewTable()) { Background = true };
        var report = await RunImportAsync(upload);
        var reportUrl = report.GetProperty("url").GetString();
        var jobUrl = $"/api/v1/admin/import/jobs/{report.GetProperty("reportId").GetString()}";
        using var key = await PermissionClientAsync(adminGrant);

        foreach (var url in new[] { reportUrl, $"{reportUrl}/rows", $"{ReportsRoute}?table={upload.Table}", "/api/v1/admin/import/attention", jobUrl })
        {
            (await ReadBodyAsync(key, url)).Should().NotContainAny(InspectionValues);
        }

        var quoted = string.Concat(await ReadBodyAsync(_admin, reportUrl), await ReadBodyAsync(_admin, $"{reportUrl}/rows"));
        quoted.Should().ContainAll(InspectionValues);
        (await ReadBodyAsync(_admin, jobUrl)).Should().Contain("rows 3 and 4");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}/rows")]
    public async Task ImportReportRows_AdminReadKey_NamesTheRowCategoryAndField()
    {
        var csv = await RunImportAsync(new ImportReportUpload("inspections.csv", Inspections, NewTable()));
        var geoJson = await RunImportAsync(Source("geojson"));
        using var key = await PermissionClientAsync("admin:read");

        var inspected = await ReadRowsAsync(key, csv);
        var located = await ReadRowsAsync(key, geoJson);

        inspected.Select(static row => (row.GetProperty("sourceRow").GetInt32(), row.GetProperty("category").GetString(), FieldOf(row)))
            .Should().Equal((2, "type-mismatch", "inspected_on"), (5, "type-mismatch", "score"), (6, "coordinate-out-of-range", null));
        inspected[0].GetProperty("reason").GetString().Should().NotBeNullOrWhiteSpace()
            .And.Be(inspected[1].GetProperty("reason").GetString());
        located.Should().HaveCount(3).And.OnlyContain(static row => FeatureIdOf(row) == null);
    }

    private static async Task<JsonElement[]> ReadRowsAsync(HttpClient client, JsonElement report)
    {
        using var rows = JsonDocument.Parse(await ReadBodyAsync(client, $"{report.GetProperty("url").GetString()}/rows"));
        return [.. rows.RootElement.GetProperty("rows").EnumerateArray().Select(static row => row.Clone())];
    }

    private static string? FeatureIdOf(JsonElement row)
        => row.TryGetProperty("featureId", out var featureId) ? featureId.GetString() : null;

    private static async Task<string> ReadBodyAsync(HttpClient client, string? url)
    {
        using var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }
}
