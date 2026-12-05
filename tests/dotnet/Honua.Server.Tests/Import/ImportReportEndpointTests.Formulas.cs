// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Import;

public sealed partial class ImportReportEndpointTests
{
    private static readonly string[] FormulaLike = ["=1+1", "+SUM(A1:A2)", "-2+3", "@cmd", "\t=1+1", "\r=1+1", "-5"];

    // The CSV reader reads a carriage return inside a quoted field as a line feed.
    private static readonly string[] StoredFormulaLike = ["=1+1", "+SUM(A1:A2)", "-2+3", "@cmd", "\t=1+1", "\n=1+1", "-5"];

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}/rejected-rows")]
    public async Task DownloadRejectedRows_FormulaLikeValues_NeutralisedAndRestoredOnAppend()
    {
        var names = FormulaLike.Select(static (_, index) => $"row{index + 1}").ToArray();
        var source = "name,note,wkt\n" + string.Concat(FormulaLike.Select((note, index) =>
            $"{names[index]},{ImportReportRoundTrip.Quote(note)},\"{ImportReportTestFiles.Collapsed((index + 1) * 10)}\"\n"));
        var report = await RunImportAsync(new ImportReportUpload("notes.csv", source, NewTable()));
        report.GetProperty("rowsRejected").GetInt32().Should().Be(FormulaLike.Length, report.ToString());

        using var download = await _admin.GetAsync(report.GetProperty("rejectedRowsUrl").GetString());
        var downloaded = await download.Content.ReadAsStringAsync();
        download.StatusCode.Should().Be(HttpStatusCode.OK, downloaded);
        ImportReportRoundTrip.ReadCsvColumn(downloaded, "note").Should().Equal(
            "'=1+1", "'+SUM(A1:A2)", "'-2+3", "'@cmd", "'\t=1+1", "'\n=1+1", "-5");

        var table = report.GetProperty("dataset").GetProperty("table").GetString()!;
        var append = await RunImportAsync(new ImportReportUpload("corrected.csv", ImportReportRoundTrip.CorrectCsvKeepingValues(downloaded), table));
        append.GetProperty("outcome").GetString().Should().Be("succeeded", append.ToString());
        var physical = append.GetProperty("dataset").GetProperty("physicalTable").GetString()!;
        (await ImportReportTestFiles.StoredValuesAsync(_fixture, physical, "note")).Should().Equal(StoredFormulaLike);
    }
}
