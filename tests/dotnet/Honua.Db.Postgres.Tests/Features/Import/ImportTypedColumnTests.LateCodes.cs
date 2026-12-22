// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    private const int RowsPastTheSample = 1_005;

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_CsvNumberWithMoreDigitsAfterTheSampledRows_KeepsTheRowAndTheColumnAsText()
    {
        const string precise = "0.12345678901234567";
        var rows = string.Concat(Enumerable.Range(1, RowsPastTheSample).Select(static row =>
            string.Create(CultureInfo.InvariantCulture, $"r{row},{row}.5,-157.1,21.3\n")));

        var target = await CreateAppendTargetAsync(
            "late_precision", "readings.csv", $"name,reading,longitude,latitude\n{rows}precise,{precise},-157.1,21.3\n");

        (await ScalarAsync(target, "SELECT count(*)::text FROM {0}")).Should().Be("1006");
        (await ScalarAsync(target, "SELECT reading FROM {0} WHERE name = 'precise'")).Should().Be(precise);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_AppendsLateCodeToANumberColumn_RejectsTheRowInsteadOfChangingTheCode()
    {
        var target = await CreateAppendTargetAsync(
            "late_code_append", "readings.csv", "name,reading,longitude,latitude\nbase,1,-157.1,21.3\n");
        var rows = string.Concat(Enumerable.Range(1, RowsPastTheSample).Select(static row =>
            string.Create(CultureInfo.InvariantCulture, $"r{row},{row},-157.1,21.3\n")));

        var appended = await target.AppendAsync("next.csv", $"name,reading,longitude,latitude\n{rows}code,00501,-157.1,21.3\n");

        appended.Success.Should().BeTrue(appended.ErrorMessage);
        appended.FeatureCount.Should().Be(RowsPastTheSample);
        (await ScalarAsync(target, "SELECT count(*)::text FROM {0} WHERE name = 'code'")).Should().Be("0");
    }
}
