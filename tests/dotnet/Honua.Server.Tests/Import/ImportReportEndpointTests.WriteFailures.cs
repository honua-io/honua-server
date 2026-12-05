// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Import;

public sealed partial class ImportReportEndpointTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}")]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}/rows")]
    public async Task ImportFile_RepairedRowFailsItsWrite_ReportedOnlyAsRejected()
    {
        var table = NewTable();
        var seed = await ImportThroughServiceAsync(
            new ImportReportUpload("seed.csv", $"name,wkt\nzulu,\"{ImportReportTestFiles.Square(80)}\"\n", table), ImportLoadMode.Replace);
        seed.Success.Should().BeTrue(seed.ErrorMessage);
        await RefuseNameAsync(seed, "bravo");

        var upsert = await ImportThroughServiceAsync(
            new ImportReportUpload("mixed.csv", ImportReportTestFiles.Csv(), table), ImportLoadMode.Upsert);
        var report = await GetJsonAsync(upsert.ReportUrl!);

        var read = report.GetProperty("rowsRead").GetInt32();
        var stored = report.GetProperty("rowsStored").GetInt32();
        var rejected = report.GetProperty("rowsRejected").GetInt32();
        var repaired = report.GetProperty("rowsRepaired").GetInt32();
        (read, stored, rejected, repaired).Should().Be((5, 2, 3, 0), report.ToString());
        read.Should().Be(stored + rejected);
        repaired.Should().BeLessThanOrEqualTo(stored);
        report.GetProperty("categories").GetProperty("write-failed").GetInt32().Should().Be(1);
        var rows = (await GetJsonAsync($"{report.GetProperty("url").GetString()}/rows")).GetProperty("rows").EnumerateArray().ToArray();
        rows.Select(static row => (row.GetProperty("sourceRow").GetInt32(), row.GetProperty("action").GetString()))
            .Should().Equal((2, "rejected"), (3, "rejected"), (5, "rejected"));
        (await ImportReportTestFiles.StoredNamesAsync(_fixture, seed.PhysicalTableName!)).Should().Equal("alpha", "delta", "zulu");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}")]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}/rows")]
    public async Task ImportFile_WktRejectedRowAfterMalformedRecord_ReportsItsTrueSourceRow()
    {
        var imported = await ImportThroughServiceAsync(
            new ImportReportUpload("points.wkt", "POINT(1 2)\nNOT A GEOMETRY\nPOINT(3 4)\nPOINT(500 10)\n", NewTable()), ImportLoadMode.Replace);
        imported.Success.Should().BeTrue(imported.ErrorMessage);
        var report = await GetJsonAsync(imported.ReportUrl!);

        var rows = (await GetJsonAsync($"{report.GetProperty("url").GetString()}/rows")).GetProperty("rows").EnumerateArray().ToArray();

        rows.Select(static row => (row.GetProperty("sourceRow").GetInt32(), row.GetProperty("action").GetString()))
            .Should().Contain((4, "rejected")).And.NotContain((3, "rejected"));
    }

    private async Task<ImportResult> ImportThroughServiceAsync(ImportReportUpload upload, ImportLoadMode mode)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(upload.Body));
        await using var scope = _fixture.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IFileImportService>().ImportFileAsync(new ImportRequest
        {
            FileStream = stream,
            FileName = upload.FileName,
            TableName = upload.Table,
            LoadMode = mode,
            KeyColumns = mode == ImportLoadMode.Upsert ? ["name"] : [],
            SourceSrid = upload.SourceSrid,
        });
    }

    private async Task RefuseNameAsync(ImportResult target, string name)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"ALTER TABLE \"{target.Schema}\".\"{target.PhysicalTableName}\" ADD CONSTRAINT refuse_name CHECK (properties->>'name' IS DISTINCT FROM '{name}')",
            connection);
        await command.ExecuteNonQueryAsync();
    }
}
