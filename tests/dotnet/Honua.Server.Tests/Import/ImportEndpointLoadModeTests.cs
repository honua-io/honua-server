// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using static Honua.Server.Tests.Import.UploadRequestTestHost;

namespace Honua.Server.Tests.Import;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class ImportEndpointLoadModeTests : IAsyncLifetime
{
    private WebAppFixture _fixture = null!;

    public async Task InitializeAsync() => _fixture = await StartAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_SameFileTwiceWithNoLoadMode_RefusesTheSecondAndKeepsTheRows()
    {
        var table = NewTable();
        var first = await UploadAsync(table, GeoJson(3));

        using var repeated = Form("data.geojson", GeoJson(3), ("TableName", table));
        using var second = await _fixture.Client.PostAsync(Upload, repeated);

        var body = await second.Content.ReadAsStringAsync();
        second.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("code").GetString().Should().Be("import.target_exists");
        (await DurableImportTestData.CountImportedRowsAsync(_fixture, table)).Should().Be(3);
        AssertTargetChange(first, ("CreateOnly", false, 0, 3));
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}")]
    public async Task Upload_SameFileTwiceWithAppendStated_DoublesTheRowsAndReportsTheAppend()
    {
        var table = NewTable();
        await UploadAsync(table, GeoJson(3));

        var appended = await UploadAsync(table, GeoJson(3), ("LoadMode", "Append"));

        AssertTargetChange(appended, ("Append", true, 3, 6));
        (await DurableImportTestData.CountImportedRowsAsync(_fixture, table)).Should().Be(6);
        (await ReportedLoadModeAsync(appended)).Should().Be("Append");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}")]
    public async Task Upload_SmallerFileWithReplaceStated_LeavesOnlyTheFileRowsAndReportsTheReplace()
    {
        var table = NewTable();
        await UploadAsync(table, GeoJson(3));

        var replaced = await UploadAsync(table, GeoJson(2), ("LoadMode", "replace"));

        AssertTargetChange(replaced, ("Replace", true, 3, 2));
        (await DurableImportTestData.CountImportedRowsAsync(_fixture, table)).Should().Be(2);
        (await ReportedLoadModeAsync(replaced)).Should().Be("Replace");
    }

    private static string NewTable() => $"load_mode_{Guid.NewGuid():N}"[..24];

    private async Task<JsonElement> UploadAsync(string table, string geoJson, params (string Name, string Value)[] fields)
    {
        using var form = Form("data.geojson", geoJson, [("TableName", table), .. fields]);
        using var response = await _fixture.Client.PostAsync(Upload, form);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonElement.Parse(body);
    }

    private static void AssertTargetChange(JsonElement result, (string Mode, bool Existed, long Before, long After) expected)
    {
        var change = result.GetProperty("targetChange");
        (change.GetProperty("loadMode").GetString(),
                change.GetProperty("targetExisted").GetBoolean(),
                change.GetProperty("rowsBefore").GetInt64(),
                change.GetProperty("rowsAfter").GetInt64())
            .Should().Be(expected, result.ToString());
    }

    private async Task<string?> ReportedLoadModeAsync(JsonElement result)
    {
        var body = await _fixture.Client.GetStringAsync(result.GetProperty("reportUrl").GetString());
        using var report = JsonDocument.Parse(body);
        return report.RootElement.GetProperty("loadMode").GetString();
    }
}
