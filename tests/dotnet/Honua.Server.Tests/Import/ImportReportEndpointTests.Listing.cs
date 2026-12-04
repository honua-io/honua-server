// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;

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
            new ImportReportUpload("clean.csv", $"name,wkt\nfoxtrot,\"{ImportReportTestFiles.Square(60)}\"\n", table));
        var otherDataset = await RunImportAsync(Source("csv"));

        var listed = (await GetJsonAsync($"/api/v1/admin/import/reports?table={table}")).GetProperty("reports").EnumerateArray()
            .Select(static report => (report.GetProperty("reportId").GetString(), report.GetProperty("outcome").GetString()))
            .ToArray();

        listed.Should().Equal(
            (clean.GetProperty("reportId").GetString(), "succeeded"),
            (withIssues.GetProperty("reportId").GetString(), "succeeded-with-issues"));
        listed.Select(static entry => entry.Item1).Should().NotContain(otherDataset.GetProperty("reportId").GetString());
        using var withoutTable = await _admin.GetAsync("/api/v1/admin/import/reports");
        withoutTable.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var outsider = await PermissionClientAsync(AdminApiKeyPermission.OpsRead);
        using var refused = await outsider.GetAsync($"/api/v1/admin/import/reports?table={table}");
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
