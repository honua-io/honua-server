// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Import;

public sealed partial class ImportReportEndpointTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}")]
    public async Task ImportFile_UpsertFailsAfterEarlierBatchesWereWritten_ReportsTheRowsKeptAndWarns()
    {
        var table = NewTable();
        var seed = await ImportThroughServiceAsync(
            new ImportReportUpload("seed.csv", "name,n,wkt\nseed,9007199254740993,\"POINT (1 2)\"\n", table), ImportLoadMode.Replace);
        seed.Success.Should().BeTrue(seed.ErrorMessage);
        var rows = new StringBuilder("name,n,wkt\n");
        for (var row = 1; row <= 6_000; row++)
        {
            rows.Append(FormattableString.Invariant($"p{row},{row},\"POINT (1 2)\"\n"));
        }
        rows.Append("late,1.5,\"POINT (1 2)\"\n");

        var upsert = await ImportThroughServiceAsync(
            new ImportReportUpload("rows.csv", rows.ToString(), table), ImportLoadMode.Upsert);

        upsert.Success.Should().BeFalse("widening column 'n' to double precision would round existing whole number 9007199254740993");
        var kept = (await ImportReportTestFiles.StoredNamesAsync(_fixture, seed.PhysicalTableName!)).Count - 1;
        kept.Should().BePositive("the upsert writes each batch straight to the table");
        var report = await GetJsonAsync(upsert.ReportUrl!);
        report.GetProperty("outcome").GetString().Should().Be(ImportReportOutcomes.Failed);
        report.GetProperty("rowsStored").GetInt32().Should().Be(kept, report.ToString());
        report.GetProperty("warnings").EnumerateArray().Select(static warning => warning.GetString())
            .Should().Contain(warning => warning!.Contains("were kept", StringComparison.Ordinal));
    }
}
